namespace A2B.Relay;

/// <summary>
/// Zia: the zaaps standing on the maps. When the zone is far, the bot walks to the nearest zaap, uses it as a player does (walks beside
/// it, clicks it) and takes the known zaap nearest the zone, then walks the rest. Only to the zaaps the character has found
/// (KnownZaapListMessage); using one on the way makes it known too. The haven bag is not used there.
/// </summary>
internal sealed partial class FightBot
{
    private long _mapZaapSaid;

    // No zaap known yet: one zaap is opened once to read its list (the server's own say of what the character knows).
    private bool _zaapProbed;

    /// <summary>
    /// The zaap plan towards the goal: Done when the character was taken by a zaap; else Way, a step towards the nearest zaap when going
    /// through it is quicker (null: walk to the goal as usual).
    /// </summary>
    private async Task<(bool Done, (PartStep Step, int Hops)? Way)> MapZaapAsync(IReadOnlyCollection<long> goals, int walkHops)
    {
        if (!Zia || ZaapPaused || walkHops <= FastFrom || goals.Count == 0)
        {
            return (false, null);
        }

        var probe = KnownZaaps() is not { Count: > 0 };
        if (probe && (_zaapProbed || walkHops < 20))
        {
            return (false, null);
        }

        // Unknown: every zaap is taken as a possible destination, at a higher cost (the list may hold none near the goal).
        IEnumerable<long> known = probe ? Travel.ZaapMaps() : KnownZaaps()!;
        var unsure = probe ? ZaapUnsureSeconds : 0;

        var walk = walkHops == int.MaxValue ? double.MaxValue : walkHops * SecondsPerMap;
        var near = HopsToGoal(goals, Math.Min(walkHops == int.MaxValue ? 40 : walkHops - 3, 40));
        var dest = known.Where(z => z != _mapId && near.ContainsKey(z)).OrderBy(z => near[z]).FirstOrDefault();
        if (dest == 0)
        {
            return (false, null);
        }

        var after = near[dest];
        if (Travel.IsZaap(_mapId) && ZaapInReach())
        {
            if (ZaapSeconds + unsure + (after * SecondsPerMap) + 10 >= walk)
            {
                return (false, null);
            }

            _zaapProbed |= probe;
            return (await UseMapZaapAsync(dest, after, near), null);
        }

        if (RouteTo(m => m != _mapId && Travel.IsZaap(m) && _zaapCutOff.GetValueOrDefault(m) < DateTime.UtcNow, 25) is not { } toZaap || ((toZaap.Hops + after) * SecondsPerMap) + ZaapSeconds + unsure + 10 >= walk || (probe && toZaap.Hops > 4))
        {
            return (false, null);
        }

        if (_mapZaapSaid != dest)
        {
            _mapZaapSaid = dest;
            log($"TRAVEL by zaap: {toZaap.Hops} map(s) to the nearest zaap, zaap to {BotHub.MapName(dest)}, then {after} map(s) (~{((toZaap.Hops + after) * SecondsPerMap) + ZaapSeconds:0} s); on foot {(walk == double.MaxValue ? "no way" : $"~{walk:0} s")}");
        }

        Tell($"Va vers la zone {TravelWhat}", $"Va au zaap ({toZaap.Hops} map(s)), puis zaap vers {BotHub.MapName(dest)}");
        return (false, toZaap);
    }

    // The zaaps that stood on another part of their map than the one the bot came in by (seen: 185860609, on top of a cliff), until when.
    private readonly Dictionary<long, DateTime> _zaapCutOff = [];

    /// <summary>Whether this map's zaap can be walked to from here; one that cannot is left out of the trips for a while, the others stay.</summary>
    private bool ZaapInReach()
    {
        var zaap = _interactives.FirstOrDefault(i => i.Skill == ZaapSkill);
        if (zaap == default || !_stated.TryGetValue(zaap.Element, out var where) || BesideZaap(where.Cell).Count > 0)
        {
            return true;
        }

        if (_zaapCutOff.GetValueOrDefault(_mapId) < DateTime.UtcNow)
        {
            log($"TRAVEL the zaap of map {_mapId} (cell {where.Cell}) cannot be reached from cell {_myCell}: left out for 30 minutes");
            _zaapCutOff[_mapId] = DateTime.UtcNow.AddMinutes(30);
        }

        return false;
    }

    /// <summary>The cells beside the zaap that can be walked to, else the nearest ones that can (a zaap often stands against a wall or a fence).</summary>
    private List<int> BesideZaap(int zaap)
    {
        var (reach, _) = Pathfinder.Reach(RoamCosts(), _myCell, ClientPath.StepRule(maps.Info(_mapId)));
        var open = Enumerable.Range(0, 560).Where(c => reach[c] < int.MaxValue && (c == _myCell || !_groups.ContainsValue(c))).ToList();
        var closest = open.Count == 0 ? 0 : open.Min(c => Math.Max(1, MapParts.Beside(c, zaap)));
        return closest is > 0 and <= 3 ? open.Where(c => Math.Max(1, MapParts.Beside(c, zaap)) == closest).ToList() : [];
    }

    // The zaap maps clicked already this connection to save them (once each, even when that failed).
    private readonly HashSet<long> _zaapLearnTried = [];

    /// <summary>
    /// A map with a zaap the character has not saved: the bot goes beside it and clicks it, as a player does, so the server saves it among
    /// the known zaaps; the window is closed again. Returns whether it was clicked.
    /// </summary>
    private async Task<bool> LearnZaapAsync()
    {
        if (!Zia || _inFight || !Travel.IsZaap(_mapId) || KnownZaaps()?.Contains(_mapId) == true || !ZaapInReach() || !_zaapLearnTried.Add(_mapId))
        {
            return false;
        }

        log($"TRAVEL zaap of map {_mapId} ({BotHub.MapName(_mapId)}) not saved yet: clicking it");
        Tell("Enregistre le zaap", BotHub.MapName(_mapId));
        return await UseMapZaapAsync(0, 0, []);
    }

    /// <summary>
    /// Uses the zaap of this map: beside it, a click, then the destination (none: only saved, the window is closed). Returns whether the
    /// character was taken, or for a click only whether the zaap opened.
    /// </summary>
    private async Task<bool> UseMapZaapAsync(long dest, int after, Dictionary<long, int> near)
    {
        var zaap = _interactives.FirstOrDefault(i => i.Skill == ZaapSkill);
        if (zaap == default || !_stated.TryGetValue(zaap.Element, out var where))
        {
            ZaapFailed($"no zaap to use on map {_mapId}");
            return false;
        }

        await WaitClientQuietAsync();
        var map = _mapId;
        var ring = BesideZaap(where.Cell);
        if (!ring.Contains(_myCell) && (ring.Count == 0 || !await RoamAsync(() => ring)))
        {
            if (!_inFight && _mapId == map)
            {
                ZaapFailed($"no walk to the zaap (cell {where.Cell}) from cell {_myCell}");
            }

            return false;
        }

        await WaitClientQuietAsync();
        if (_inFight || _mapId != map)
        {
            return false;
        }

        log($"TRAVEL using the zaap of map {map} (element {zaap.Element}, cell {where.Cell})");
        Tell($"Va vers la zone {TravelWhat}", $"Prend le zaap vers {BotHub.MapName(dest)}");
        await SendAsync("InteractiveUseRequestMessage", new Dictionary<string, object?> { ["elemId"] = zaap.Element, ["skillInstanceUid"] = zaap.Instance });
        IReadOnlyDictionary<string, object?>? list = null;
        await WaitAsync((name, fields) =>
        {
            if (name is "ZaapDestinationsMessage" or "TeleportDestinationsMessage")
            {
                list = fields;
            }

            return list is not null || name == "InteractiveUseErrorMessage" || _inFight;
        }, 8);
        if (list?.GetValueOrDefault("destinations") is not List<object?> destinations)
        {
            ZaapFailed("the zaap did not open");
            return false;
        }

        var offered = destinations.OfType<IReadOnlyDictionary<string, object?>>().Select(d => (Fields: d, Map: ToLong(d["mapId"]))).ToList();
        RememberZaaps(offered.Select(d => d.Map).Append(map).Concat(KnownZaaps() ?? []));
        if (dest == 0)
        {
            await Task.Delay(800, _token);
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            log($"TRAVEL zaap of map {map} saved ({offered.Count} destination(s) known)");
            return true;
        }

        var best = offered.Where(d => d.Map == dest).Concat(offered.Where(d => near.ContainsKey(d.Map)).OrderBy(d => near[d.Map])).FirstOrDefault();
        if (best.Fields is null)
        {
            log("TRAVEL the zaap offers no destination near the goal: walking instead");
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            ZaapFailed("no destination near the goal");
            return false;
        }

        await Task.Delay(700, _token);
        log($"TRAVEL zaap to map {best.Map} ({BotHub.MapName(best.Map)}), then {near.GetValueOrDefault(best.Map, after)} map(s) on foot");
        await SendAsync("TeleportRequestMessage", new Dictionary<string, object?>
        {
            ["sourceType"] = ToLong(list.GetValueOrDefault("type") ?? 0L),
            ["destinationType"] = ToLong(best.Fields.GetValueOrDefault("type") ?? 0L),
            ["mapId"] = (double)best.Map,
        });
        if (await WaitAsync((name, _) => name == "CurrentMapMessage", 10))
        {
            _zaapFailures = 0;
            _mapZaapSaid = 0;
            return true;
        }

        await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        ZaapFailed("the zaap did not take the character");
        return false;
    }
}
