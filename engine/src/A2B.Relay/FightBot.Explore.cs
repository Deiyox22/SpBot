namespace A2B.Relay;

/// <summary>
/// Hunting across maps: the zone is the maps of the sub-area linked by an edge the character can leave by. The bot goes where it expects the
/// most fighting for the walk: a map not seen yet, or one left long enough ago for its groups to be back, the near ones first.
/// </summary>
internal sealed partial class FightBot
{
    private const double SecondsPerMap = 6;

    // A step costs about 10 and lasts 190 ms.
    private const double SecondsPerCost = 0.019;

    // When each map was last left, for all the characters of this relay (a reconnection starts a new bot).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, DateTime> LeftAt = new();

    // How often a map seen before had groups again, by the time away: up to 3 minutes, up to 10, then more. Starts from what was measured.
    private static readonly (double Full, double Seen)[] Returns = [(1, 2), (3, 5), (2, 5)];

    // On a map nobody was on, the server only shows the groups about a second after the arrival (0.86 to 1.08 s measured).
    private const double GroupsDelay = 1.6;

    private DateTime _arrivedAt = DateTime.MinValue;

    private readonly Dictionary<(long From, long To), DateTime> _closedLinks = [];
    private int _returning = -1;

    private static readonly string[] Sides = ["top", "bottom", "left", "right"];

    private static long NeighbourOn(MapInfo info, string side) => side switch
    {
        "top" => info.Top,
        "bottom" => info.Bottom,
        "left" => info.Left,
        _ => info.Right,
    };

    // Alea moved maps around: a neighbour the map file names may not exist, and the server takes the character to another map instead
    // (seen: from 108794630 the map below, 108794629, opens 108794627). What each such way led to, learned on the way (data/map-links.json).
    private static readonly Dictionary<string, long> Links = LoadLinks();

    private static string LinkKey(long from, long named) => $"{from}>{named}";

    private static Dictionary<string, long> LoadLinks()
    {
        try
        {
            var path = Path.Combine(BotHub.DataDir, "map-links.json");
            return File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(path)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            return [];
        }
    }

    private void LearnLink(long from, long named, long arrived)
    {
        lock (Links)
        {
            if (Links.TryGetValue(LinkKey(from, named), out var known) && known == arrived)
            {
                return;
            }

            Links[LinkKey(from, named)] = arrived;
            try
            {
                File.WriteAllText(Path.Combine(BotHub.DataDir, "map-links.json"), System.Text.Json.JsonSerializer.Serialize(Links));
            }
            catch (IOException)
            {
            }
        }

        log($"the way to map {named} from {from} leads to map {arrived}: noted");
    }

    /// <summary>The map a neighbour named in the map file really is, when a walk there showed it; the name itself otherwise.</summary>
    private long RealNeighbour(long from, long named, string side)
    {
        lock (Links)
        {
            if (Links.TryGetValue(LinkKey(from, named), out var real))
            {
                return real;
            }
        }

        // Never walked yet: what the client's own table says (122 of the 123 ways learned by walking agree with it).
        return Travel.Scroll(from, side) is var scroll && scroll > 0 && maps.Info(scroll) is not null ? scroll : named;
    }

    // How many times each way did not open: each time it is left alone longer.
    private readonly Dictionary<(long From, long To), int> _closedTimes = [];

    private DateTime _reopenedAt = DateTime.MinValue;

    private void CloseLink(long map, long next)
    {
        var times = _closedTimes[(map, next)] = _closedTimes.GetValueOrDefault((map, next)) + 1;
        var minutes = times switch { 1 => 10, 2 => 30, _ => 120 };
        log($"map {next} did not open from here: this way is set aside for {minutes} minutes");
        _closedLinks[(map, next)] = DateTime.UtcNow.AddMinutes(minutes);
    }

    // For each way out, the map id to ask the server for (the one in the map file).
    private readonly Dictionary<(long From, long To), long> _askFor = [];

    /// <summary>
    /// The maps next to a map in its own sub-area, with the side they lie on, when an edge leads there. A neighbour missing from the game files
    /// is tried once to see where it leads.
    /// </summary>
    private IEnumerable<(long Map, string Side)> ZoneNeighbours(long map)
    {
        var info = maps.Info(map);
        if (info is null)
        {
            yield break;
        }

        // In auto mode, the sub-areas where the key drops make one zone.
        var keyZone = KeyZoneSubs();
        foreach (var side in Sides)
        {
            var named = NeighbourOn(info, side);
            if (named <= 0)
            {
                continue;
            }

            var next = RealNeighbour(map, named, side);
            var other = maps.Info(next);
            var unknown = other is null && next == named;
            var sameZone = other?.SubArea == info.SubArea || (other is not null && keyZone.Contains(info.SubArea) && keyZone.Contains(other.SubArea));

            // Farm stays in its zone: it only steps onto a neighbour already known to be the same zone, never an unknown map
            // (which could belong to another zone). Auto and harvest still explore unknown maps to find their zone.
            var allowUnknown = _mode != "farm";
            if (((allowUnknown && unknown) || sameZone) && next != map && ExitCells(info, side).Count > 0
                && !(_closedLinks.TryGetValue((map, next), out var until) && until > DateTime.UtcNow))
            {
                _askFor[(map, next)] = named;
                yield return (next, side);
            }
        }
    }

    /// <summary>The cells that lead to the neighbour on a side: the map-change byte has one bit for each side and each corner.</summary>
    private static List<int> ExitCells(MapInfo info, string side)
    {
        var bits = side switch
        {
            "top" => 224,
            "bottom" => 14,
            "left" => 56,
            _ => 131,
        };
        return Enumerable.Range(0, 560).Where(cell => (info.Change[cell] & bits) != 0 && (info.Flags[cell] & (MapStore.WallBit | MapStore.MapBit)) == 0 && OnEdge(cell, side)).ToList();
    }

    private static bool OnEdge(int cell, string side) => side switch
    {
        "top" => cell / 14 <= 2,
        "bottom" => cell / 14 >= 37,
        "left" => cell % 14 <= 1,
        _ => cell % 14 >= 12,
    };

    /// <summary>How likely a map is to have monsters now.</summary>
    private static double Chance(long map)
    {
        if (!LeftAt.TryGetValue(map, out var left))
        {
            return 0.95;
        }

        var away = (DateTime.UtcNow - left).TotalSeconds;
        if (ReturnRange(away) is not (>= 0 and var range))
        {
            // Just cleared: only the order among such maps matters, the oldest first.
            return 0.02 + (away / 1800);
        }

        var (full, seen) = Returns[range];
        return Math.Max(0.02, full / seen);
    }

    private static int ReturnRange(double away) => away < 30 ? -1 : away < 180 ? 0 : away < 600 ? 1 : 2;

    /// <summary>Gives a map that looks empty the time to show its groups. Returns whether the character is still there and free to act.</summary>
    private async Task<bool> WaitForGroupsAsync()
    {
        var left = GroupsDelay - (DateTime.UtcNow - _arrivedAt).TotalSeconds;
        if (_groups.Count > 0 || left <= 0 || BotHub.IsDungeonMap(_mapId))
        {
            return true;
        }

        var map = _mapId;
        if (await WaitAsync((name, _) => _groups.Count > 0 || _inFight || name == "CurrentMapMessage", left) && _groups.Count > 0)
        {
            // They come one by one, in a burst: the way round the map is chosen once they are all there.
            await WaitAsync((name, _) => _inFight || name == "CurrentMapMessage", 0.15);
        }

        return !_inFight && _mapId == map && _mapReady && _myCell >= 0;
    }

    /// <summary>
    /// The ways out of this map, each with the seconds lost before the next fights that way: the maps to cross, counted more when the map
    /// aimed at may be empty.
    /// </summary>
    private List<(long Map, string Side, int Part, double Seconds)> Ways()
    {
        var start = Here();
        var first = new Dictionary<Place, PartStep>();
        var hops = new Dictionary<Place, int> { [start] = 0 };
        var queue = new Queue<Place>([start]);
        var ways = new Dictionary<PartStep, double>();
        while (queue.Count > 0 && hops.Count < 150)
        {
            var current = queue.Dequeue();
            foreach (var step in StepsFrom(current, ZoneNeighbours))
            {
                var next = new Place(step.Map, step.Part);
                if (!hops.TryAdd(next, hops[current] + 1))
                {
                    continue;
                }

                var way = first[next] = current == start ? step : first[current];
                queue.Enqueue(next);
                if (next.Map == _mapId)
                {
                    // The other side of this map: crossed, not aimed at.
                    continue;
                }

                var seconds = hops[next] * SecondsPerMap / (_mode == "harvest" ? HarvestChance(next.Map) : Chance(next.Map));
                ways[way] = Math.Min(seconds, ways.GetValueOrDefault(way, double.MaxValue));
            }
        }

        return ways.Select(w => (w.Key.Map, w.Key.Side, w.Key.Part, w.Value)).ToList();
    }

    /// <summary>The seconds lost from a cell until the next fights by one way out, the walk to the edge included.</summary>
    private static double SecondsBy(int[] distance, IEnumerable<int> exits, double seconds) =>
        seconds + (Math.Min(100_000, exits.Min(e => distance[e])) * SecondsPerCost);

    /// <summary>The neighbour map to go to now, and the side it lies on, or null when the zone is this map only.</summary>
    private PartStep? NextMap()
    {
        var ways = Ways();
        if (ways.Count == 0 || maps.Info(_mapId) is not { } info || _myCell < 0)
        {
            return null;
        }

        var (distance, _) = Pathfinder.Reach(RoamCosts(), _myCell, ClientPath.StepRule(info));
        var best = ways.MinBy(w => SecondsBy(distance, ExitCells(info, w.Side), w.Seconds));
        return new PartStep(best.Map, best.Side, best.Part);
    }

    /// <summary>Notes, once the actors of a map seen before are known, whether its groups were back.</summary>
    private void NoteReturn()
    {
        if (_returning >= 0)
        {
            lock (Returns)
            {
                var (full, seen) = Returns[_returning];
                Returns[_returning] = (full + (_groups.Count > 0 ? 1 : 0), seen + 1);
            }

            _returning = -1;
        }
    }

    /// <summary>Goes through the zone: one step to the next map to hunt in, or a wait for the groups when there is nowhere else.</summary>
    private async Task ExploreAsync()
    {
        if (BotHub.IsDungeonMap(_mapId) || _inFight || _mapId == 0)
        {
            return;
        }

        // The groups here now, if any, are out of reach; one that shows up meanwhile is worth staying for.
        var here = _mapId;
        var known = _groups.Keys.ToHashSet();
        for (var attempt = 0; attempt < 4 && !_inFight && _mapId == here; attempt++)
        {
            if (NextMap() is not { } next)
            {
                log(_mode == "harvest" ? "nowhere else to go in this zone: waiting for the resources to grow back" : "nowhere else to go in this zone: waiting for the monsters to come back");
                if (DateTime.UtcNow - _reopenedAt > TimeSpan.FromMinutes(5))
                {
                    // Locked in: every way is tried again, but not the same refused one every few seconds.
                    _reopenedAt = DateTime.UtcNow;
                    _closedLinks.Clear();
                    _closedWays.Clear();
                }

                await Task.Delay(8000, _token);
                _lastSent = DateTime.UtcNow.AddSeconds(-20);
                return;
            }

            if (await ChangeMapAsync(next.Map, next.Side, known, next.Part))
            {
                return;
            }

            if (!_inFight && _mapId == here && _mode != "harvest" && _groups.Keys.Any(g => !known.Contains(g)))
            {
                log("monsters showed up here: staying");
                _attacked = 0;
                await EnterRoomAsync();
                return;
            }
        }
    }

    /// <summary>Walks to the edge cell leading to a neighbour map, then asks for that map, unless new groups showed up on the way. Returns whether the character arrived.</summary>
    private async Task<bool> ChangeMapAsync(long next, string side, HashSet<long> known, int part = 0)
    {
        var map = _mapId;
        if (maps.Info(map) is not { } info)
        {
            return false;
        }

        var exits = ExitCells(info, side);
        if (part > 0 && Crossings(map, next, side).Where(c => c.To == part).SelectMany(c => c.Cells).ToList() is { Count: > 0 } leading)
        {
            // The neighbour is cut in two: only the cells that land on the side aimed at.
            exits = leading;
        }

        if (!exits.Contains(_myCell))
        {
            log($"going to the {side} edge towards map {next}");
        }

        // Not through a monster group standing on the edge, when another cell leads there too.
        IReadOnlyCollection<int> Free()
        {
            var free = exits.Where(c => !_groups.ContainsValue(c)).ToList();
            return free.Count > 0 && free.Count < exits.Count && (free.Contains(_myCell) || RoamPath(free) is not null) ? free : exits;
        }

        var from = Here();
        if (!await RoamAsync(Free))
        {
            if (!_inFight && _mapId == map)
            {
                // Only from this side of the map: the same edge may be open from the other one.
                var now = Here();
                log($"no way to the {side} edge of map {map} from cell {_myCell} (part {now.Part}): this way is set aside for a while");
                _closedWays[(from, next, part)] = _closedWays[(now, next, part)] = DateTime.UtcNow.AddMinutes(10);
            }

            return false;
        }

        await WaitAsync((_, _) => _inFight, 0.2);
        if (_inFight || _mapId != map || (_mode != "harvest" && _groups.Keys.Any(g => !known.Contains(g))))
        {
            return false;
        }

        log($"changing map: {BotHub.MapName(map)} to {BotHub.MapName(next)}");
        _returning = LeftAt.TryGetValue(next, out var left) ? ReturnRange((DateTime.UtcNow - left).TotalSeconds) : -1;
        LeftAt[map] = DateTime.UtcNow;
        var named = _askFor.GetValueOrDefault((map, next), next);
        _crossing = (map, _myCell, side, next);
        await SendAsync("ChangeMapMessage", new Dictionary<string, object?> { ["mapId"] = (double)named, ["autopilot"] = false });
        if (await WaitAsync((name, _) => name == "CurrentMapMessage", 6))
        {
            if (_mapId != named && _mapId != map && _mapId != 0)
            {
                LearnLink(map, named, _mapId);
            }

            if (_mapId == map)
            {
                // Sent back to the same map: this way leads nowhere, another one is taken.
                CloseLink(map, next);
                return true;
            }

            _closedTimes.Remove((map, next));
            return true;
        }

        _returning = -1;
        _crossing = null;
        if (_inFight)
        {
            // A fight began instead: this says nothing about the way.
            return false;
        }

        CloseLink(map, next);
        return false;
    }
}
