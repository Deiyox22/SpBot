namespace A2B.Relay;

/// <summary>
/// The Tourment dungeons (Alea): any dungeon of the finder, played at a harder tier (1 to 5: more life and damage for the monsters,
/// a stake in kamas, a reward bonus; at tier 5 a push level on top). The client launches one with TourmentLaunchRequestMessage
/// in place of DungeonLaunchRequestMessage; the server lists the tiers and, for each dungeon, whether it is open and the best tier
/// done in TourmentCatalogMessage, and says when a run is under way in TourmentRunStateMessage.
/// The "dungeon", "auto" and "route" modes enter their dungeons this way when Settings.Tourment is above 0.
/// </summary>
internal sealed partial class FightBot
{
    private sealed record TourmentTier(int Hp, int Damage, long Stake, int Bonus);

    private sealed record TourmentEntry(bool Open, int Best, int BestPush, int StakeFactor);

    /// <summary>The tiers 1 to 5 and the dungeons, as the server's catalogue last said; empty until it did.</summary>
    private readonly Dictionary<int, TourmentTier> _tourmentTiers = [];
    private readonly Dictionary<int, TourmentEntry> _tourmentDungeons = [];
    private int _tourmentMaxPush;

    /// <summary>The message id of <see cref="_lastEntry"/>: a normal or a Tourment launch.</summary>
    private string _lastEntryName = "DungeonLaunchRequestMessage";

    /// <summary>A Tourment run the server says is under way (dungeon, tier, push level), or null.</summary>
    private (int Dungeon, int Tier, int Push)? _tourmentRun;

    /// <summary>Tourment launches in a row the server did not take: the loop stops instead of paying for nothing.</summary>
    private int _tourmentRefused;

    private int TourmentTierWanted => Math.Clamp(slot.Settings.Tourment, 0, 5);

    private void TrackTourment(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name == "CurrentMapMessage")
        {
            // The character moved: the last launch was taken (or it walks), the refusals in a row start again.
            _tourmentRefused = 0;
            return;
        }

        if (name == "TourmentCatalogMessage")
        {
            _tourmentMaxPush = (int)ToLong(fields.GetValueOrDefault("maxPushLevel") ?? 0);
            if (fields.GetValueOrDefault("tiers") is List<object?> tiers)
            {
                _tourmentTiers.Clear();
                for (var i = 0; i < tiers.Count; i++)
                {
                    if (tiers[i] is IReadOnlyDictionary<string, object?> t)
                    {
                        _tourmentTiers[i + 1] = new TourmentTier((int)ToLong(t.GetValueOrDefault("hpPercent") ?? 0), (int)ToLong(t.GetValueOrDefault("damagePercent") ?? 0), ToLong(t.GetValueOrDefault("stakeKamas") ?? 0L), (int)ToLong(t.GetValueOrDefault("rewardBonusPercent") ?? 0));
                    }
                }
            }

            if (fields.GetValueOrDefault("entries") is List<object?> entries)
            {
                _tourmentDungeons.Clear();
                foreach (var e in entries.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    var factor = e.GetValueOrDefault("modes") is IReadOnlyDictionary<string, object?> modes ? (int)ToLong(modes.GetValueOrDefault("nativeStakeFactorPermille") ?? 1000) : 1000;
                    _tourmentDungeons[(int)ToLong(e["dungeonId"])] = new TourmentEntry(e.GetValueOrDefault("open") is true, (int)ToLong(e.GetValueOrDefault("bestTourment") ?? 0), (int)ToLong(e.GetValueOrDefault("bestPushLevel") ?? 0), factor);
                }
            }

            log($"TOURMENT catalogue: {_tourmentDungeons.Count(d => d.Value.Open)}/{_tourmentDungeons.Count} dungeons open, push up to {_tourmentMaxPush}; "
                + string.Join(", ", _tourmentTiers.Select(t => $"T{t.Key} life {t.Value.Hp}% damage {t.Value.Damage}% stake {t.Value.Stake} bonus {t.Value.Bonus}%")));
            ShowTourment();
            return;
        }

        if (name == "TourmentRunStateMessage")
        {
            var run = fields.GetValueOrDefault("active") is true
                ? ((int)ToLong(fields["dungeonId"]), (int)ToLong(fields["tourment"]), (int)ToLong(fields["pushLevel"]))
                : ((int, int, int)?)null;
            if (run != _tourmentRun)
            {
                log(run is { } r
                    ? $"TOURMENT run under way: {BotHub.DungeonName(r.Item1)} tier {r.Item2}{(r.Item3 > 0 ? $" push {r.Item3}" : string.Empty)}"
                    : "TOURMENT no run under way");
            }

            _tourmentRun = run;
            if (run is not null)
            {
                _tourmentRefused = 0;
            }

            ShowTourment();
        }
    }

    /// <summary>What the interface shows of the Tourment: the run under way, or the tier chosen for the dungeon followed.</summary>
    private void ShowTourment()
    {
        var tier = TourmentTierWanted;
        if (_tourmentRun is { } run)
        {
            slot.Tourment = $"En cours : {BotHub.DungeonName(run.Dungeon)}, Tourment {run.Tier}{(run.Push > 0 ? $" (poussée {run.Push})" : string.Empty)}.";
        }
        else if (tier == 0 || slot.Settings.Mode is not ("dungeon" or "auto" or "route"))
        {
            slot.Tourment = string.Empty;
        }
        else
        {
            var dungeon = slot.Settings.Mode == "route" && slot.Settings.RouteStep < Route.Count ? Route[slot.Settings.RouteStep] : _dungeonId;
            slot.Tourment = $"Tourment {tier}{(tier == 5 && slot.Settings.TourmentPush > 0 ? $" poussée {slot.Settings.TourmentPush}" : string.Empty)} : {TourmentInfo(dungeon, tier)}";
        }
    }

    /// <summary>The stake, the monsters' life and damage, and whether the server lets <paramref name="dungeon"/> be played at <paramref name="tier"/>.</summary>
    private string TourmentInfo(int dungeon, int tier)
    {
        var parts = new List<string>();
        if (_tourmentTiers.TryGetValue(tier, out var t))
        {
            var factor = _tourmentDungeons.TryGetValue(dungeon, out var d0) ? d0.StakeFactor : 1000;
            parts.Add($"mise ~{t.Stake * factor / 1000:N0} kamas, monstres {t.Hp} % PV et {t.Damage} % dégâts, +{t.Bonus} % de butin");
        }

        if (_tourmentDungeons.TryGetValue(dungeon, out var d))
        {
            parts.Add(!d.Open ? "pas ouvert en Tourment" : d.Best > 0 ? $"meilleur palier fait : {d.Best}" : "jamais fait en Tourment");
        }

        return parts.Count > 0 ? string.Join(", ", parts) + "." : "en attente du catalogue du serveur.";
    }

    /// <summary>Whether the server's catalogue says <paramref name="dungeon"/> cannot be played in Tourment (unknown: it is tried).</summary>
    private bool TourmentClosed(int dungeon) => TourmentTierWanted > 0 && _tourmentDungeons.TryGetValue(dungeon, out var d) && !d.Open;

    /// <summary>
    /// How the bot enters <paramref name="dungeon"/>: the finder's launch, or the Tourment's at the tier chosen (push level only at tier 5),
    /// remembered in <see cref="_lastEntry"/> to enter again after the boss.
    /// </summary>
    private (int Id, byte[] Body) EntryFor(int dungeon)
    {
        _entryByHand = false;
        var tier = TourmentTierWanted;
        if (tier == 0)
        {
            _lastEntryName = "DungeonLaunchRequestMessage";
            _lastEntry = schemas.EncodeBody(_lastEntryName, new Dictionary<string, object?> { ["dungeonId"] = dungeon });
        }
        else
        {
            var push = tier == 5 ? Math.Clamp(slot.Settings.TourmentPush, 0, _tourmentMaxPush > 0 ? _tourmentMaxPush : 100) : 0;
            _lastEntryName = "TourmentLaunchRequestMessage";
            _lastEntry = TourmentLaunch(dungeon, tier, 0, push);
        }

        return (schemas.IdOf(_lastEntryName), _lastEntry);
    }

    /// <summary>What the log says of an entry: the tier and the stake when it is a Tourment.</summary>
    private string EntryText(int dungeon)
    {
        if (_lastEntryName != "TourmentLaunchRequestMessage" || _lastEntry is null)
        {
            return string.Empty;
        }

        // The tier is the byte after the dungeon (a var short), as the bot or the player launched it.
        var at = 0;
        while (at < _lastEntry.Length && (_lastEntry[at] & 0x80) != 0)
        {
            at++;
        }

        var tier = at + 1 < _lastEntry.Length ? _lastEntry[at + 1] : TourmentTierWanted;
        return $" in Tourment {tier} ({TourmentInfo(dungeon, tier)})";
    }

    /// <summary>
    /// A Tourment launch the server did not take three times in a row: the bot stops rather than try forever
    /// (not enough kamas for the stake, no key, tier not unlocked yet, or a run still open).
    /// </summary>
    private bool TourmentGivesUp(int dungeon)
    {
        if (_lastEntryName != "TourmentLaunchRequestMessage" || ++_tourmentRefused < 3)
        {
            return false;
        }

        _tourmentRefused = 0;
        _looping = false;
        var reason = $"le Tourment de {BotHub.DungeonName(dungeon)} ne s'ouvre pas (kamas pour la mise, clé, palier pas encore débloqué ?)";
        log($"TOURMENT stop: {reason}");
        slot.SetPaused(true, reason);
        return true;
    }
}
