namespace A2B.Relay;

/// <summary>What differs on the Zia servers: what Alea alone has is never asked for, the life comes back slowly, and the first levels are weak.</summary>
internal sealed partial class FightBot
{
    /// <summary>The modes that work there: the others rest on Alea's own commands (dungeon entrances, Songes, bank).</summary>
    private static bool ZiaPlays(string mode) => mode is "farm" or "harvest" or "zdungeon" or "dungeon";

    private bool Zia => upstream.ClientConfirms;

    private DateTime _lifeAt = DateTime.UtcNow;
    private double _regenPerSecond;

    /// <summary>The strength of each group of monsters: the sum of their levels, and the highest.</summary>
    private readonly Dictionary<long, (long Sum, long Top)> _groupLevel = [];

    private void TrackZia(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (!Zia)
        {
            return;
        }

        switch (name)
        {
            case "LifePointsRegenBeginMessage":
                // One life point every so many tenths of a second.
                var rate = ToLong(fields["regenRate"]);
                (_regenPerSecond, _lifeAt) = (rate > 0 ? 10.0 / rate : 0, DateTime.UtcNow);
                break;
            case "LifePointsRegenEndMessage" or "GameFightStartingMessage":
                (_regenPerSecond, _lifeAt) = (0, DateTime.UtcNow);
                break;
            case "CharacterStatsListMessage" or "UpdateLifePointsMessage":
                _lifeAt = DateTime.UtcNow;
                if ((fields.GetValueOrDefault("stats") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault("characteristics") is List<object?> sheet)
                {
                    foreach (var one in sheet.OfType<IReadOnlyDictionary<string, object?>>().Where(c => c.ContainsKey("base")))
                    {
                        _ownStats[(int)ToLong(one["characteristicId"])] = ToLong(one["base"]);
                    }

                    // The whole sheet for the site: base, points added (scrolls), gear, and what the fight changes.
                    long Part(IReadOnlyDictionary<string, object?> c, string key) => c.GetValueOrDefault(key) is { } v ? ToLong(v) : 0;
                    var full = new Dictionary<int, long[]>();
                    foreach (var one in sheet.OfType<IReadOnlyDictionary<string, object?>>())
                    {
                        var parts = new[] { Part(one, "base"), Part(one, "additional"), Part(one, "objectsAndMountBonus") + Part(one, "alignGiftBonus"), Part(one, "contextModif") };
                        full[(int)ToLong(one["characteristicId"])] = [.. parts, one.ContainsKey("total") ? Part(one, "total") : parts.Sum()];
                    }

                    slot.Sheet = full;
                }

                break;
            case "CharacterLevelUpMessage":
                _raiseRefused = false;
                break;
            case "CurrentMapMessage":
                _groupLevel.Clear();
                break;
            case "GameRolePlayShowActorMessage" when fields.GetValueOrDefault("informations") is IReadOnlyDictionary<string, object?> one:
                NoteGroup(one);
                break;
            case "MapComplementaryInformationsDataMessage" when fields.GetValueOrDefault("actors") is List<object?> all:
                foreach (var actor in all.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    NoteGroup(actor);
                }

                break;
        }
    }

    private void NoteGroup(IReadOnlyDictionary<string, object?> actor)
    {
        if (actor.GetValueOrDefault("staticInfos") is not IReadOnlyDictionary<string, object?> info || info.GetValueOrDefault("mainCreatureLightInfos") is not IReadOnlyDictionary<string, object?> chief)
        {
            return;
        }

        var members = (info.GetValueOrDefault("underlings") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>().Append(chief).ToList();
        var levels = members.Select(m => ToLong(m["level"])).ToList();
        _groupLevel[ToLong(actor["contextualId"])] = (levels.Sum(), levels.Max());
        _groupMembers[ToLong(actor["contextualId"])] = [.. members.Select(m => (ToLong(m.GetValueOrDefault("genericId")), (int)ToLong(m.GetValueOrDefault("grade")), ToLong(m["level"])))];
    }

    /// <summary>The life there is now: what was last said, and what came back since.</summary>
    private long LifeNow => (long)Math.Min(_lifeMax, _life + (_regenPerSecond * (DateTime.UtcNow - _lifeAt).TotalSeconds));

    /// <summary>
    /// A group left alone: more levels than the team can take. A character beat three monsters alone at its first level, so the limit is
    /// wide: 12 levels, and three times the character's own for each member of the team. What beats it all the same is remembered (Dangerous).
    /// </summary>
    // In a dungeon's room every group is fought: the way on is through it.
    private bool TooStrong(long group) =>
        Zia && _level > 0 && !BotHub.IsDungeonMap(_mapId) && _groupLevel.TryGetValue(group, out var strength) && (strength.Sum > 12 + (3L * _level * (1 + Heroes)) || strength.Top > _level + 12 || !CanWin(group));

    /// <summary>
    /// The planner weighs walks, dangers and kills against damage counted in thousands, as on Alea. A character of 55 life points that hits
    /// for 25 would never find a blow worth its walk: its figures are brought to that scale.
    /// </summary>
    private double Scale => Zia && _lifeMax > 0 ? Math.Clamp(3000.0 / _lifeMax, 1, 100) : 1;

    /// <summary>A character that hits from close up: it goes to the monsters instead of shooting from afar.</summary>
    private bool Melee => Zia && ZiaRange() < 5;

    /// <summary>How close to a monster the planner may walk.</summary>
    private int Nearest => Zia || WantsClose ? 1 : 3;

    /// <summary>The distance to fight at: the farthest reach among the spells worth at least half the strongest one, AP for AP.</summary>
    private int ZiaRange()
    {
        var bonus = Math.Max(0, (int)Stat(19) - _rangePenalty);
        var attacks = _spells.Keys.Select(LevelOf).OfType<SpellLevel>().Where(l => l.HitsEnemies && l.Ap > 0)
            .Select(l => (Reach: l.Range + (l.RangeBoostable ? bonus : 0), Worth: l.Effects.Where(e => e.Element >= 0 && e.HitsEnemies).Select(e => (double)(e.Min + Math.Max(e.Min, e.Max))).Max() / l.Ap)).ToList();
        if (attacks.Count == 0)
        {
            return 1;
        }

        var best = attacks.Max(a => a.Worth);
        return Math.Clamp(attacks.Where(a => a.Worth * 2 >= best).Max(a => a.Reach), 1, 9);
    }

    /// <summary>The character's own characteristics, gear aside; number 3 is the points left to spend.</summary>
    private readonly Dictionary<int, long> _ownStats = [];
    private bool _raiseRefused;

    private static string StatName(int stat) => stat switch { 10 => "Force", 11 => "Vitalité", 12 => "Sagesse", 13 => "Chance", 14 => "Agilité", _ => "Intelligence" };

    /// <summary>Where the points go: the player's choice, or else the characteristic raised the most so far, or else that of the strongest spell.</summary>
    private int StatToRaise()
    {
        if (slot.Settings.RaiseStat != 0)
        {
            return slot.Settings.RaiseStat;
        }

        var most = Enumerable.Range(10, 6).MaxBy(s => _ownStats.GetValueOrDefault(s));
        if (_ownStats.GetValueOrDefault(most) > 0)
        {
            return most;
        }

        var best = _spells.Keys.Select(LevelOf).OfType<SpellLevel>().Where(l => l.HitsEnemies && l.Ap > 0)
            .SelectMany(l => l.Effects.Where(e => e.Element is >= 0 and <= 4 && e.HitsEnemies).Select(e => (e.Element, Worth: (e.Min + Math.Max(e.Min, e.Max)) / (double)l.Ap)))
            .OrderByDescending(e => e.Worth).Select(e => e.Element).FirstOrDefault();
        return best switch { 2 => 15, 3 => 13, 4 => 14, _ => 10 };
    }

    /// <summary>
    /// Spends the points the levels gave, between two fights. A point of wisdom costs 3; one of strength, intelligence, chance or agility costs
    /// 1 up to 100, then 2, 3 and 4 at each further hundred. Once the server refuses, nothing more is asked before the next level.
    /// </summary>
    private async Task RaiseStatsAsync()
    {
        for (var i = 0; i < 5 && !IsCompanion && !_raiseRefused && slot.Settings.RaiseStat != -1 && !_inFight && !Paused; i++)
        {
            var stat = StatToRaise();
            var (free, has) = (_ownStats.GetValueOrDefault(3), _ownStats.GetValueOrDefault(stat));
            var cost = stat switch { 11 => 1, 12 => 3, _ => Math.Min(4, 1 + (has / 100)) };
            var room = stat is 11 or 12 || cost == 4 ? long.MaxValue : (100 - (has % 100)) * cost;
            var spend = Math.Min(Math.Min(free, room), 10_000) / cost * cost;
            if (spend <= 0)
            {
                return;
            }

            log($"ZIA raising characteristic {stat} (at {has}) with {spend} of {free} points");
            Tell("Monte ses caractéristiques", $"{spend} points en {StatName(stat)}.");
            await SendAsync("StatsUpgradeRequestMessage", new Dictionary<string, object?> { ["useAdditionnal"] = false, ["statId"] = (long)stat, ["boostPoint"] = spend });
            var result = -1L;
            await WaitAsync((name, fields) =>
            {
                if (name == "StatsUpgradeResultMessage")
                {
                    result = ToLong(fields["result"]);
                }

                // The new characteristics come right after the answer.
                return result > 0 || (result == 0 && name == "CharacterStatsListMessage");
            }, 4);
            if (result != 0 || _ownStats.GetValueOrDefault(3) >= free)
            {
                _raiseRefused = true;
                log($"ZIA the points were not spent (answer {result}): not asked again before the next level");
                return;
            }
        }
    }

    /// <summary>How many companions play beside this character.</summary>
    internal int Heroes { get; set; }

    /// <summary>
    /// Before anything on a map of a Zia server. False when nothing is to be done here now: a mode that does not exist there (the bot stops and
    /// says why),.
    /// </summary>
    private async Task<bool> ReadyOnZiaAsync()
    {
        if (!Zia)
        {
            return true;
        }

        if (!ZiaPlays(_mode))
        {
            log($"ZIA the mode {_mode} does not exist here yet: stopping");
            slot.SetPaused(true, "Sur ce serveur, A2B joue seulement les modes Farm, Récolte et Donjon (PNJ) pour l'instant. Choisis-en un, puis relance.");
            return false;
        }

        await RaiseStatsAsync();
        if (Paused || _inFight || !_mapReady)
        {
            return false;
        }

        if (_mode != "farm")
        {
            return true;
        }

        // Rests until it has the share of its life the player chose (45 % by default; 0: never).
        var told = false;
        var rest = slot.Settings.RestLife;
        for (var end = DateTime.UtcNow.AddMinutes(5); rest > 0 && _lifeMax > 0 && LifeNow * 100 < _lifeMax * rest && _regenPerSecond > 0 && DateTime.UtcNow < end;)
        {
            if (!told)
            {
                told = true;
                log($"ZIA resting: {LifeNow}/{_lifeMax} life points, {_regenPerSecond:0.0} a second");
            }

            Tell("Se repose", $"{LifeNow} / {_lifeMax} points de vie : il attaque dès {rest} % (réglable dans Comportement).");
            Publish();
            var map = _mapId;
            await WaitAsync((_, _) => Paused || _mapId != map, 2);
            CheckRequests();
            if (Paused || _inFight || _mapId != map || !_mapReady)
            {
                return false;
            }
        }

        return true;
    }
}
