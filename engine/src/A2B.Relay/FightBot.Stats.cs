namespace A2B.Relay;

/// <summary>What the character earns and carries, for the interface, and the stops the player asked for.</summary>
internal sealed partial class FightBot
{
    private const int DofusDelaySeconds = 4;

    private long _life;
    private long _lifeMax;
    private long _kamas;
    private long _xp;
    private long _xpFloor;
    private long _xpNext;
    private long _pods;
    private long _podsMax;
    private bool _diedThisFight;

    /// <summary>Why the bot left the fight by itself; empty when it did not.</summary>
    private string _leftWhy = string.Empty;
    private bool _bagChanged = true;
    private long _floorMap = -1;
    private bool _floorFight;

    // The Dofus added to the bag one by one in the moments after a fight, and those its loot listed: what was added beyond the list was
    // dropped too. A whole inventory sent again (a change of character, a reconnection) or the bank adds nothing here.
    private readonly Dictionary<int, long> _dofusAdded = [];
    private readonly Dictionary<int, long> _dofusListed = [];
    private DateTime _dofusCheckAt = DateTime.MaxValue;
    private (long Map, bool Boss) _dofusWhere;

    /// <summary>The character is known: its own settings and history are read, and the bot starts if the player chose so.</summary>
    private void EnterGame()
    {
        slot.History.Load(SidePath("history.jsonl"));
        var first = slot.LoadSettings(SidePath("bot-settings.json"));
        if (Zia && !ZiaPlays(slot.Settings.Mode))
        {
            slot.Settings.Mode = "farm";
        }

        if (first && !IsCompanion && slot.Settings.AutoStart)
        {
            slot.SetPaused(false);
            log("started by itself, as chosen for this character");
        }
    }

    /// <summary>
    /// A companion is on when its leader is and paused when it is (19 Dec: switched on by hand apart from its leader, it was left paused
    /// after each relaunch of the app and stood still in every fight).
    /// </summary>
    private void FollowLeaderPause()
    {
        if (leader is null || slot.Yielding || slot.Settings.Paused == leader.Settings.Paused)
        {
            return;
        }

        slot.SetPaused(leader.Settings.Paused);
        log(leader.Settings.Paused ? "paused with its leader" : "started with its leader");
    }

    private void TrackProgress(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "CharacterStatsListMessage" when fields["stats"] is IReadOnlyDictionary<string, object?> stats:
                _xp = ToLong(stats["experience"]);
                _xpFloor = ToLong(stats["experienceLevelFloor"]);
                _xpNext = ToLong(stats["experienceNextLevelFloor"]);
                _kamas = ToLong(stats["kamas"]);
                ReadLife(stats);
                break;
            case "LifePointsRegenEndMessage" or "UpdateLifePointsMessage":
                _life = ToLong(fields["lifePoints"]);
                _lifeMax = ToLong(fields["maxLifePoints"]);
                break;
            case "KamasUpdateMessage":
                _kamas = ToLong(fields["kamasTotal"]);
                break;
            case "InventoryWeightMessage":
                _pods = ToLong(fields["inventoryWeight"]);
                _podsMax = ToLong(fields["weightMax"]);
                break;
            case "CharacterLevelUpMessage":
                _level = (int)ToLong(fields["newLevel"]);
                break;
            case "GameFightStartingMessage":
                CheckDofus(true);
                _diedThisFight = false;
                _leftWhy = string.Empty;
                _leftByPlayer = false;
                break;
            case "GameFightEndMessage":
                if (!IsCompanion)
                {
                    // Asked for the fight that ends here, never for the next one.
                    slot.LeaveFight = false;
                }

                NoteFight(fields);
                break;
            default:
                break;
        }

        _bagChanged |= name.StartsWith("Object", StringComparison.Ordinal) || name == "InventoryContentMessage";
        CheckDofus(false);
    }

    private void NoteFight(IReadOnlyDictionary<string, object?> fields)
    {
        if ((fields.GetValueOrDefault("results") as List<object?>)?.OfType<IReadOnlyDictionary<string, object?>>().FirstOrDefault(r => r.TryGetValue("id", out var id) && ToLong(id) == _me) is not { } mine)
        {
            return;
        }

        var won = ToLong(mine["outcome"]) == 2;
        long xp = 0;
        foreach (var gain in (mine.GetValueOrDefault("additional") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>().Where(a => a.ContainsKey("experienceFightDelta")))
        {
            xp += ToLong(gain["experienceFightDelta"]);
            if (gain.GetValueOrDefault("showExperience") is true)
            {
                _xp = ToLong(gain["experience"]);
            }

            if (gain.GetValueOrDefault("showExperienceLevelFloor") is true && gain.GetValueOrDefault("showExperienceNextLevelFloor") is true)
            {
                _xpFloor = ToLong(gain["experienceLevelFloor"]);
                _xpNext = ToLong(gain["experienceNextLevelFloor"]);
            }
        }

        if (mine.TryGetValue("level", out var level) && ToLong(level) > 0)
        {
            _level = (int)ToLong(level);
        }

        var drops = new Dictionary<int, long>();
        long kamas = 0;
        if (mine.GetValueOrDefault("rewards") is IReadOnlyDictionary<string, object?> rewards)
        {
            kamas = ToLong(rewards["kamas"]);
            foreach (var drop in (rewards["objects"] as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>())
            {
                var gid = (int)ToLong(drop["objectId"]);
                drops[gid] = drops.GetValueOrDefault(gid) + ToLong(drop["quantity"]);
            }
        }

        slot.History.Add(new FightRecord(DateTime.Now, won, _diedThisFight, _boss, _round, ToLong(fields["duration"]), xp, kamas, 0, _mapId, drops, NamesOf(_kindOf.Where(k => k.Key < 0).Select(k => k.Value)), !won && _leftWhy.Length > 0 ? _leftWhy : null));
        slot.FightsSinceStart++;
        slot.LossesInARow = won ? 0 : _leftByPlayer ? slot.LossesInARow : slot.LossesInARow + 1;

        _dofusWhere = (_mapId, _boss);
        foreach (var (gid, quantity) in drops.Where(d => ItemBook.IsDofus(d.Key)))
        {
            NoteDofus(gid, quantity);
            _dofusListed[gid] = _dofusListed.GetValueOrDefault(gid) + quantity;
        }

        _dofusCheckAt = DateTime.UtcNow.AddSeconds(DofusDelaySeconds);
    }

    /// <summary>A pile of the bag grew by <paramref name="delta"/>: counted when it is a Dofus arriving just after a fight.</summary>
    private void NoteGain(int gid, long delta)
    {
        if (delta > 0 && _dofusCheckAt != DateTime.MaxValue && !_bankOpen && ItemBook.IsDofus(gid))
        {
            _dofusAdded[gid] = _dofusAdded.GetValueOrDefault(gid) + delta;
        }
    }

    private void NoteDofus(int gid, long quantity)
    {
        DofusLog.Add(new DofusDrop(DateTime.Now, slot.Name, gid, quantity, _dofusWhere.Map, _dofusWhere.Boss));
        log($"DOFUS dropped: {ItemBook.Name(gid)} x{quantity}");
    }

    /// <summary>A moment after the fight, compares the bag with what it held before it.</summary>
    private void CheckDofus(bool now)
    {
        if (_dofusCheckAt == DateTime.MaxValue || (!now && DateTime.UtcNow < _dofusCheckAt))
        {
            return;
        }

        _dofusCheckAt = DateTime.MaxValue;
        foreach (var (gid, quantity) in _dofusAdded.Where(d => d.Value > _dofusListed.GetValueOrDefault(d.Key)))
        {
            NoteDofus(gid, quantity - _dofusListed.GetValueOrDefault(gid));
        }

        _dofusAdded.Clear();
        _dofusListed.Clear();
    }

    /// <summary>"2 Orfélin, Kaniblou": the monsters, most numerous first.</summary>
    private string NamesOf(IEnumerable<long> kinds) =>
        string.Join(", ", kinds.GroupBy(k => k).OrderByDescending(g => g.Count()).Select(g => (g.Count() > 1 ? g.Count() + " " : string.Empty) + (TraitsOf(g.Key)?.Name is { Length: > 0 } known ? known : $"monstre {g.Key}")));

    private static IEnumerable<long> KindsIn(string signature) => signature.Split('-', StringSplitOptions.RemoveEmptyEntries).Select(k => long.TryParse(k, out var kind) ? kind : 0);

    private void PublishOutcomes() =>
        slot.LostGroups = _outcomes.Where(o => o.Value.Losses > 0).OrderByDescending(o => o.Value.Losses - o.Value.Wins).Take(60)
            .Select(o => new BotHub.GroupOutcome(NamesOf(KindsIn(o.Key)), o.Value.Wins, o.Value.Losses, o.Value.Losses >= 2 && o.Value.Losses > o.Value.Wins)).ToList();

    /// <summary>The bag, the gear and the map, as lists the interface can read while the bot goes on.</summary>
    private void PublishDetails()
    {
        if (_bagChanged)
        {
            _bagChanged = false;
            slot.Bag = _items.Select(i => new BotHub.BagItem(i.Key, i.Value.Gid, i.Value.Quantity, _gear.TryGetValue(i.Key, out var worn) ? worn.Position : GearPicker.Bag)).ToList();
            slot.Gear = new BotHub.GearSnapshot([.. _gear.Values], _level, _gearRefused.ToHashSet());
        }

        if ((_floorMap, _floorFight) != (_mapId, _inFight))
        {
            (_floorMap, _floorFight) = (_mapId, _inFight);
            var walkable = maps.Walkable(_mapId, _inFight);
            var blocked = maps.SightBlocked(_mapId);
            slot.Floor = walkable is null ? string.Empty : string.Concat(walkable.Select((w, cell) => w ? '1' : blocked is null || blocked[cell] ? '0' : '2'));
        }

        if (slot.Path.Count > 0 && _myCell == slot.Path[^1])
        {
            slot.Path = [];
        }

        var actors = new List<BotHub.Actor>();
        if (_inFight)
        {
            actors.AddRange(_monsters.Select(m => new BotHub.Actor("monster", _kindOf.TryGetValue(m.Key, out var kind) ? NamesOf([kind]) : "Monstre", m.Value, _hp.GetValueOrDefault(m.Key), LifeOf(m.Key), WebAssets.MonsterPic(_kindOf.GetValueOrDefault(m.Key)), Creatures.OfMonster(_kindOf.GetValueOrDefault(m.Key), _summoned.Contains(m.Key)))));
            actors.AddRange(_allies.Select(a => new BotHub.Actor("ally", _kindOf.TryGetValue(a.Key, out var kind) ? NamesOf([kind]) : "Allié", a.Value, _hp.GetValueOrDefault(a.Key), LifeOf(a.Key), LookPic(a.Key) is > 0 and var look ? look : WebAssets.MonsterPic(_kindOf.GetValueOrDefault(a.Key)),
                _kindOf.ContainsKey(a.Key) ? Creatures.OfMonster(0, true) : Creatures.OfPlayer(0, _looks.GetValueOrDefault(a.Key, string.Empty)))));
        }
        else
        {
            foreach (var (group, cell) in _groups)
            {
                var kinds = KindsIn(_groupSig.GetValueOrDefault(group, string.Empty)).ToList();
                actors.Add(new BotHub.Actor("group", NamesOf(kinds), cell, 0, 0, WebAssets.MonsterPic(kinds.FirstOrDefault()), Creatures.OfMonster(kinds.Find(Sprites.IsBoss), false)));
            }
        }

        if (_myCell >= 0)
        {
            actors.Add(new BotHub.Actor("me", slot.Name, _myCell, slot.Current.Life, slot.Current.LifeMax, LookPic(_me) is > 0 and var mine ? mine : WebAssets.HeadPic(slot.Breed, slot.Female), Creatures.OfPlayer(slot.Breed, _looks.GetValueOrDefault(_me, string.Empty))));
        }

        slot.Actors = actors;
    }

    private long LifeOf(long fighter) => _fighterStats.TryGetValue(fighter, out var stats) ? stats.GetValueOrDefault(0).Total + stats.GetValueOrDefault(11).Total : 0;

    /// <summary>Does what the player asked from the interface: forget the defeats, stop after the fight or at a limit.</summary>
    private void CheckRequests()
    {
        if (slot.ForgetLosses)
        {
            slot.ForgetLosses = false;
            foreach (var sig in _outcomes.Where(o => o.Value.Losses > 0).Select(o => o.Key).ToList())
            {
                _outcomes[sig] = (_outcomes[sig].Wins, 0);
            }

            SaveOutcomes();
            log("defeats forgotten: every group may be attacked again");
        }

        var wanted = slot.Settings;
        if (IsCompanion || _inFight || wanted.Paused)
        {
            return;
        }

        var reason = _unmanagedBoss.Length > 0 ? _unmanagedBoss
            : wanted.StopAfterFight ? "combat terminé"
            : wanted.StopFights > 0 && slot.FightsSinceStart >= wanted.StopFights ? $"{slot.FightsSinceStart} combats faits"
            : wanted.StopMinutes > 0 && DateTime.Now - slot.RunningSince >= TimeSpan.FromMinutes(wanted.StopMinutes) ? $"{wanted.StopMinutes} minutes écoulées"
            : wanted.StopLosses > 0 && slot.LossesInARow >= wanted.StopLosses ? $"{slot.LossesInARow} défaites de suite"
            : wanted.StopPods > 0 && _podsMax > 0 && _pods * 100 >= _podsMax * wanted.StopPods && !BankDue() ? $"sac rempli à {_pods * 100 / _podsMax} %"
            : string.Empty;
        _unmanagedBoss = string.Empty;
        if (reason.Length > 0)
        {
            slot.SetPaused(true, reason);
            log($"stopped by itself: {reason}");
        }
    }
}
