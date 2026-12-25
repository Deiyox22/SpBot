namespace A2B.Relay;

/// <summary>
/// Auto mode: farm where the key drops. Out of its sub-areas (data/alea-travel.json), the bot walks there map by map, the shortest way
/// over the map edges; when that is long, it is first taken to the dungeon entrance nearest the zone (as the dungeons' window does), else
/// through the haven bag's zaap. Its monsters are left alone on the way.
/// </summary>
internal sealed partial class FightBot
{
    // Beyond this many maps on foot, the haven bag's zaap is tried first (a map takes about 6 s).
    private const int WalkFar = 25;

    // The farthest walk planned; past it the player is asked to bring the character closer.
    private const int WalkLimit = 250;

    // Skill "Utiliser" of a zaap (Skills.d2o 114, interactive 16).
    private const long ZaapSkill = 114;

    private bool _travelling;
    // The haven bag's zaap: set aside a while after it failed (5, 15, then 45 minutes), not for the whole connection.
    private DateTime _zaapPausedUntil = DateTime.MinValue;
    private int _zaapFailures;
    private DateTime _travelPausedUntil = DateTime.MinValue;

    /// <summary>The ways out of a map to any sub-area, the real map behind a neighbour the map file names wrongly.</summary>
    private IEnumerable<(long Map, string Side)> AllNeighbours(long map)
    {
        if (maps.Info(map) is not { } info)
        {
            yield break;
        }

        foreach (var side in Sides)
        {
            var named = NeighbourOn(info, side);
            if (named <= 0 || ExitCells(info, side).Count == 0)
            {
                continue;
            }

            var next = RealNeighbour(map, named, side);
            if (next == named)
            {
                next = Travel.Guess(maps, map, side, named);
                if (next != named && maps.Info(next) is { } guessed && !Sides.Any(s => NeighbourOn(guessed, s) > 0 && ExitCells(guessed, s).Count > 0))
                {
                    // Known by its position only, and no way out of it: a cellar or a sewer under the map looked for, where the bot would be shut in.
                    continue;
                }
            }

            if (next == map || BotHub.IsDungeonMap(next) || (_closedLinks.TryGetValue((map, next), out var until) && until > DateTime.UtcNow))
            {
                continue;
            }

            _askFor[(map, next)] = named;
            yield return (next, side);
        }
    }

    /// <summary>The sub-areas of the key the auto mode farms for, or none in other modes.</summary>
    private HashSet<int> KeyZoneSubs() => _mode == "auto" ? Travel.ZonesOf(_keyGid).Select(z => z.Sub).ToHashSet() : _mode == "harvest" && _harvestZone.Sub > 0 ? [_harvestZone.Sub] : _mode == "farm" ? FarmSubs() : [];

    /// <summary>Where the mode farms: the key's sub-areas in auto mode, the jobs' best one in harvest mode.</summary>
    private Travel.Zone[] TravelZones() => _mode == "auto" ? Travel.ZonesOf(_keyGid) : _mode == "harvest" ? HarvestZones() : _mode == "farm" ? FarmZones() : [];

    private string TravelWhat => _mode == "harvest" ? "de récolte" : _mode == "farm" ? "à farmer" : "de la clé";

    /// <summary>
    /// Out of the key's zone in auto mode: one step towards it. Returns whether the bot is on its way (this map is not to be farmed).
    /// </summary>
    private async Task<bool> TravelAsync()
    {
        // On the Zia servers, only on foot and only to the zone chosen for the farm: the rest of this is Alea's own.
        if ((Zia && _mode != "farm") || _mode is not ("auto" or "harvest" or "farm") || _looping || IsCompanion || _inFight || BotHub.IsDungeonMap(_mapId) || DateTime.UtcNow < _travelPausedUntil)
        {
            return false;
        }

        var zones = TravelZones();
        if (zones.Length == 0)
        {
            return false;
        }

        // Zia: a zaap on this map not saved yet is clicked first, as a player would.
        await LearnZaapAsync();
        if (_inFight)
        {
            return true;
        }

        var subs = zones.Select(z => z.Sub).ToHashSet();
        if (subs.Contains(Travel.SubOf(maps, _mapId)))
        {
            if (_travelling)
            {
                _travelling = false;
                log(_mode != "auto" ? $"TRAVEL arrived in the {_mode} zone" : $"TRAVEL arrived where {KeyName(_keyGid)} drops: farming here");
            }

            return false;
        }

        var names = string.Join(", ", zones.Take(3).Select(z => z.Name)) + (zones.Length > 3 ? "…" : string.Empty);
        if (!_travelling)
        {
            _travelling = true;
            log(_mode != "auto" ? $"TRAVEL {_mode} zone {names}: going there" : $"TRAVEL {KeyName(_keyGid)} drops in {names}: going there");
        }

        bool Goal(long map) => subs.Contains(Travel.SubOf(maps, map));
        var walk = RouteTo(Goal, WalkLimit);

        // The fastest way there: on foot, a dungeon entrance near the zone (the dungeons' window), or a zaap near it (the haven bag's).
        if (await FastTravelAsync([.. zones.SelectMany(z => z.Maps)], Goal, walk?.Hops ?? int.MaxValue))
        {
            return true;
        }

        // Zia: through a zaap standing on a map, when that is quicker.
        var (zapped, toZaap) = await MapZaapAsync([.. zones.SelectMany(z => z.Maps)], walk?.Hops ?? int.MaxValue);
        if (zapped)
        {
            return true;
        }

        walk = toZaap ?? walk;

        if (walk is not { } way)
        {
            if (_mode == "harvest")
            {
                // Another zone will do: the next look chooses among the others.
                log($"TRAVEL no way found to {names} from map {_mapId}: this zone is set aside for 30 minutes, another one is looked for");
                foreach (var zone in zones)
                {
                    _zoneSkip[zone.Sub] = DateTime.UtcNow.AddMinutes(30);
                }

                _harvestZone = (-1, DateTime.MinValue);
                _travelling = false;
                if (HarvestZones().Length > 0)
                {
                    _lastSent = DateTime.UtcNow.AddSeconds(-20);
                    return true;
                }
            }

            if (_mode == "farm")
            {
                _travelling = false;
                if (DateTime.UtcNow - _reopenedAt > TimeSpan.FromMinutes(5) && _closedLinks.Count + _closedWays.Count > 0)
                {
                    // A way set aside may be the only one: all are tried once more.
                    _reopenedAt = DateTime.UtcNow;
                    _closedLinks.Clear();
                    _closedWays.Clear();
                    _lastSent = DateTime.UtcNow.AddSeconds(-20);
                    return true;
                }

                log($"TRAVEL no way found to {names} from map {_mapId}: stopping, the player chose to farm there only");
                slot.SetPaused(true, $"Pas de chemin {(Zia ? "à pied " : string.Empty)}jusqu'à {names} : emmène ton personnage plus près (zaap), puis relance.");
                return true;
            }

            log($"TRAVEL no way found to {names} from map {_mapId}: bring the character closer by hand; trying again in 10 minutes");
            Tell($"Zone {TravelWhat} introuvable", $"Emmène le personnage vers {names}");
            _travelling = false;
            _travelPausedUntil = DateTime.UtcNow.AddMinutes(10);
            return false;
        }

        Tell($"Va vers la zone {TravelWhat}", $"{names} : encore {way.Hops} map(s)");
        var here = _mapId;
        if (!await ChangeMapAsync(way.Step.Map, way.Step.Side, [.. _groups.Keys], way.Step.Part) && !_inFight && _mapId == here)
        {
            // A closed way is set aside: the next look takes another one.
            await Task.Delay(1500, _token);
        }

        return true;
    }

    // The dungeons whose entrance the server would not take the character to (not unlocked yet, or refused): not asked again.
    private readonly HashSet<int> _entranceRefused = [];

    /// <summary>
    /// Asks the server, as the dungeons' window does ("go to the entrance"), to take the character to a dungeon's entrance. Returns whether
    /// the character was taken somewhere; an entrance that does not open, or opens elsewhere than the files say, is not asked again.
    /// </summary>
    private async Task<bool> EntranceToAsync(int dungeon, long map, int hops)
    {
        log($"TRAVEL to the entrance of {BotHub.DungeonName(dungeon)} (dungeon {dungeon}), then {hops} map(s) on foot");
        Tell($"Va vers la zone {TravelWhat}", $"Entrée de {BotHub.DungeonName(dungeon)}, puis {hops} map(s) à pied");
        await WaitClientQuietAsync();
        var from = _mapId;
        await SendAsync("DungeonEntranceTeleportRequestMessage", new Dictionary<string, object?> { ["dungeonId"] = dungeon });
        if (await WaitAsync((name, _) => name == "CurrentMapMessage" || _inFight, 8) && _mapId != from)
        {
            if (_mapId != map)
            {
                // Not where the files say: not counted on again, so two such entrances can never send the character back and forth.
                log($"TRAVEL the entrance of dungeon {dungeon} is map {_mapId}, not {map}");
                _entranceRefused.Add(dungeon);
            }

            return true;
        }

        log($"TRAVEL the entrance of {BotHub.DungeonName(dungeon)} did not open: set aside");
        _entranceRefused.Add(dungeon);
        return false;
    }

    private bool ZaapPaused => DateTime.UtcNow < _zaapPausedUntil;

    /// <summary>The haven bag's zaap failed: set aside 5 minutes, then 15, then 45 (a slow server or a closed bag is often over by then).</summary>
    private void ZaapFailed(string why)
    {
        _zaapFailures++;
        var minutes = _zaapFailures switch { 1 => 5, 2 => 15, _ => 45 };
        _zaapPausedUntil = DateTime.UtcNow.AddMinutes(minutes);
        log($"TRAVEL {why}: zaap set aside for {minutes} minutes");
    }

    /// <summary>
    /// Through the haven bag's zaap to the known zaap from which the goal is the closest on foot (<paramref name="prefer"/> when it is
    /// known), when that beats walking from here. <paramref name="hopsToGoal"/> gives the maps from a zaap to the goal. The zaaps the
    /// character knows are kept, so the next trip is planned without opening the bag. Returns whether the character was taken somewhere.
    /// </summary>
    private async Task<bool> ZaapAsync(Func<long, bool> goal, int walkHops, Func<long, int> hopsToGoal, long prefer = 0)
    {
        var from = _mapId;
        log("TRAVEL through the haven bag's zaap");
        Tell($"Va vers la zone {TravelWhat}", "Passe par le zaap du havre-sac");
        await WaitClientQuietAsync();
        await SendAsync("EnterHavenBagRequestMessage", new Dictionary<string, object?> { ["havenBagOwner"] = _me });
        IReadOnlyDictionary<string, object?>? bag = null;
        await WaitAsync((name, fields) =>
        {
            if (name == "MapComplementaryInformationsDataInHavenBagMessage")
            {
                bag = fields;
            }

            return bag is not null || _inFight;
        }, 8);
        if (bag is null)
        {
            ZaapFailed("the haven bag did not open");
            return _mapId != from;
        }

        ReadInteractives(bag);
        var zaap = _interactives.FirstOrDefault(i => i.Skill == ZaapSkill);
        if (zaap == default)
        {
            ZaapFailed($"no zaap in the haven bag (elements: {string.Join(", ", _interactives.Select(i => $"{i.Element}/{i.Skill}"))})");
            return await LeaveBagAsync();
        }

        await Task.Delay(600, _token);
        await SendAsync("InteractiveUseRequestMessage", new Dictionary<string, object?> { ["elemId"] = zaap.Element, ["skillInstanceUid"] = zaap.Instance });
        IReadOnlyDictionary<string, object?>? list = null;
        await WaitAsync((name, fields) =>
        {
            if (name is "ZaapDestinationsMessage" or "TeleportDestinationsMessage")
            {
                list = fields;
            }

            return list is not null || name == "InteractiveUseErrorMessage";
        }, 6);
        if (list?.GetValueOrDefault("destinations") is not List<object?> destinations)
        {
            ZaapFailed("the haven bag's zaap did not open");
            return await LeaveBagAsync();
        }

        var known = destinations.OfType<IReadOnlyDictionary<string, object?>>().Select(d => (Fields: d, Map: ToLong(d["mapId"]))).ToList();
        RememberZaaps(known.Select(d => d.Map));

        // The zaap the goal is the closest to, on foot.
        var best = known
            .Select(d => (d.Fields, d.Map, Hops: goal(d.Map) ? 0 : hopsToGoal(d.Map)))
            .Where(d => d.Hops != int.MaxValue)
            .OrderBy(d => d.Map == prefer ? -1 : d.Hops)
            .FirstOrDefault();
        if (best.Fields is null || (best.Hops + 3 >= walkHops && walkHops != int.MaxValue))
        {
            log($"TRAVEL no known zaap ({known.Count}) near the goal: walking instead");
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            return await LeaveBagAsync();
        }

        log($"TRAVEL zaap to map {best.Map} ({BotHub.MapName(best.Map)}), then {best.Hops} map(s) on foot");
        await SendAsync("TeleportRequestMessage", new Dictionary<string, object?>
        {
            ["sourceType"] = ToLong(list.GetValueOrDefault("type") ?? 0L),
            ["destinationType"] = ToLong(best.Fields.GetValueOrDefault("type") ?? 0L),
            ["mapId"] = (double)best.Map,
        });
        if (await WaitAsync((name, _) => name == "CurrentMapMessage", 8))
        {
            _zaapFailures = 0;
            return true;
        }

        ZaapFailed("the zaap did not take the character");
        return await LeaveBagAsync();
    }

    /// <summary>Leaves the haven bag, back where the character was. Returns true: the map changed or will.</summary>
    private async Task<bool> LeaveBagAsync()
    {
        await SendAsync("ExitHavenBagRequestMessage", new Dictionary<string, object?>());
        if (!await WaitAsync((name, _) => name == "CurrentMapMessage", 6))
        {
            // The same request as to enter takes the character out too.
            await SendAsync("EnterHavenBagRequestMessage", new Dictionary<string, object?> { ["havenBagOwner"] = _me });
            await WaitAsync((name, _) => name == "CurrentMapMessage", 6);
        }

        return true;
    }
}
