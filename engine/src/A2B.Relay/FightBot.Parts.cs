using System.Collections.Concurrent;

namespace A2B.Relay;

/// <summary>
/// The parts of a map: the cells one can walk between, by the client's own rule (closed cells are never crossed, nor a step of more than 10
/// up or down on maps with movement zones). A river or a cliff cuts some maps in two (75 of the maps with resources): the other side is then
/// only reached by going round through other maps. Numbered from 1; 0 is a closed cell.
/// </summary>
internal static class MapParts
{
    private static readonly ConcurrentDictionary<long, int[]> Kept = new();

    public static int[]? Of(MapStore maps, long map)
    {
        if (Kept.TryGetValue(map, out var parts))
        {
            return parts;
        }

        if (maps.Walkable(map, false) is not { } floor)
        {
            return null;
        }

        return Kept[map] = Split(floor, ClientPath.StepRule(maps.Info(map)));
    }

    public static int[] Split(bool[] floor, Func<int, int, bool> step)
    {
        var parts = new int[floor.Length];
        var count = 0;
        var queue = new Queue<int>();
        for (var start = 0; start < floor.Length; start++)
        {
            if (!floor[start] || parts[start] != 0)
            {
                continue;
            }

            parts[start] = ++count;
            queue.Enqueue(start);
            while (queue.TryDequeue(out var cell))
            {
                var (x, y) = Pathfinder.Coords(cell);
                foreach (var (dx, dy) in Pathfinder.Steps)
                {
                    var next = Pathfinder.CellAt(x + dx, y + dy);
                    if (next >= 0 && floor[next] && parts[next] == 0 && step(cell, next))
                    {
                        parts[next] = count;
                        queue.Enqueue(next);
                    }
                }
            }
        }

        return parts;
    }

    /// <summary>
    /// The cell the character lands on when it leaves a map by a cell of one side, as the client foresees it (UW in its index-*.js): the
    /// cell facing it, else the arrow of that side, else the nearest cell that leads back. Checked on the relay's log.
    /// </summary>
    public static int Landing(MapInfo to, bool[] floor, int from, string side)
    {
        var (facing, arrow, back, corner) = side switch
        {
            "right" => (from - 27, 16, 16, 40),
            "left" => (from + 27, 8, 1, 130),
            "bottom" => (from - 532, 2, 64, 160),
            _ => (from + 532, 4, 4, 10),
        };
        if (facing is >= 0 and < 560 && floor[facing])
        {
            return facing;
        }

        var arrows = Enumerable.Range(0, 560).Where(c => floor[c] && to.Arrows is { } a && (a[c] & arrow) != 0).ToList();
        if (arrows.Count > 0)
        {
            return arrows.MinBy(c => Math.Abs((c % 14) - (from % 14)));
        }

        // Off the grid (a corner): the same distances, from the nearest cell of the side.
        var near = Math.Clamp(facing, side == "bottom" ? from % 14 : 0, 559);
        bool OnCorner(int c) => side switch
        {
            "right" => c % 28 == 0,
            "left" => (c + 1) % 28 == 0,
            "bottom" => c < 14,
            _ => c >= 546,
        } && (to.Change[c] & corner) != 0;
        int Nearest(Func<int, bool> ok) => Enumerable.Range(0, 560).Where(c => floor[c] && ok(c)).OrderBy(c => Apart(c, near)).ThenByDescending(c => c).DefaultIfEmpty(-1).First();
        var landing = Nearest(c => (to.Change[c] & back) != 0);
        return landing >= 0 ? landing : Nearest(OnCorner);
    }

    // The client's count between two cells: the steps along the two screen diagonals.
    private static int Apart(int a, int b)
    {
        var (ax, ay) = Axes(a);
        var (bx, by) = Axes(b);
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }

    /// <summary>The client's distance to a resource: 1 for the 8 cells around it.</summary>
    public static int Beside(int a, int b)
    {
        var (ax, ay) = Axes(a);
        var (bx, by) = Axes(b);
        return Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by));
    }

    private static (int X, int Y) Axes(int cell) => ((cell % 14) + (((cell / 14) + 1) / 2), (cell % 14) - ((cell / 14) / 2));
}

/// <summary>
/// Going from map to map with the parts in mind: a place is a map and the part of it the character stands in, so a way out on the other
/// side of a river is not a way out from here.
/// </summary>
internal sealed partial class FightBot
{
    internal readonly record struct Place(long Map, int Part);

    /// <summary>A step to a neighbour map: the side it lies on and the part of it to land in (0: any).</summary>
    internal readonly record struct PartStep(long Map, string Side, int Part);

    private sealed record Crossing(int From, int To, int[] Cells);

    private static readonly ConcurrentDictionary<(long Map, long Next, string Side), Crossing[]> CrossingsKept = new();

    // Where a map change really landed when it was in another part than foreseen.
    private static readonly ConcurrentDictionary<(long Map, int Cell, string Side), int> Landings = new();

    // How uses of a resource from further than the cells around it went, by job and distance: from a distance refused, and beyond, no more tries.
    private static readonly ConcurrentDictionary<(int Job, int Distance), (int Good, int Refused)> FarUses = new();

    // The parts of the maps where the server refused a cell the files say open: such a cell may be the only way between two sides.
    private readonly Dictionary<long, (int Bad, int[] Parts)> _partsRefused = [];

    // The ways out that could not be walked to, or did not open, from one part of a map to one of the next: left alone until then.
    private readonly Dictionary<(Place From, long Next, int To), DateTime> _closedWays = [];

    private (long Map, int Cell, string Side, long Next)? _crossing;

    // The cells the server opens or closes on this map (a door, a bridge).
    private readonly Dictionary<int, bool> _mapObstacles = [];

    private void TrackObstacles(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name is not ("MapObstacleUpdateMessage" or "CurrentMapMessage") && !name.StartsWith("MapComplementaryInformationsData", StringComparison.Ordinal))
        {
            return;
        }

        if (name != "MapObstacleUpdateMessage")
        {
            _mapObstacles.Clear();
        }

        foreach (var obstacle in (fields.GetValueOrDefault("obstacles") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>())
        {
            var cell = (int)ToLong(obstacle["obstacleCellId"]);
            if (cell is >= 0 and < 560)
            {
                _mapObstacles[cell] = ToLong(obstacle["state"]) == 1;
            }
        }
    }

    /// <summary>The cells one can walk on here out of fights, with what the server opened or closed, or null when the map is unknown.</summary>
    private bool[]? FloorHere()
    {
        if (maps.Walkable(_mapId, false) is not { } floor || _mapObstacles.Count == 0)
        {
            return maps.Walkable(_mapId, false);
        }

        floor = [.. floor];
        foreach (var (cell, open) in _mapObstacles)
        {
            floor[cell] = open;
        }

        return floor;
    }

    /// <summary>Whether a map's cells are not those of its file: the server opened, closed or refused some.</summary>
    private bool Altered(long map) => (map == _mapId && _mapObstacles.Count > 0) || (_ground.TryGetValue(map, out var ground) && ground.Bad.Count > 0);

    /// <summary>The parts of a map as the character can really walk them: without the cells the server closed or refused.</summary>
    private int[]? PartsOf(long map)
    {
        if (!Altered(map))
        {
            return MapParts.Of(maps, map);
        }

        var opened = map == _mapId && _mapObstacles.Count > 0;
        var bad = _ground.TryGetValue(map, out var ground) ? ground.Bad : [];
        if (!opened && _partsRefused.TryGetValue(map, out var kept) && kept.Bad == bad.Count)
        {
            return kept.Parts;
        }

        if ((opened ? FloorHere() : maps.Walkable(map, false)) is not { } file)
        {
            return null;
        }

        bool[] floor = [.. file];
        foreach (var cell in bad)
        {
            floor[cell] = false;
        }

        var parts = MapParts.Split(floor, ClientPath.StepRule(maps.Info(map)));
        if (!opened)
        {
            _partsRefused[map] = (bad.Count, parts);
        }

        return parts;
    }

    /// <summary>The part of the map the character stands in; 0 when it is not known.</summary>
    private Place Here()
    {
        if (_myCell < 0 || PartsOf(_mapId) is not { } parts)
        {
            return new Place(_mapId, 0);
        }

        if (parts[_myCell] != 0)
        {
            return new Place(_mapId, parts[_myCell]);
        }

        var (x, y) = Pathfinder.Coords(_myCell);
        return new Place(_mapId, Pathfinder.Steps.Select(s => Pathfinder.CellAt(x + s.Dx, y + s.Dy)).Where(c => c >= 0).Select(c => parts[c]).FirstOrDefault(p => p != 0));
    }

    /// <summary>The ways from the parts of a map to the parts of a neighbour, with the cells to leave by.</summary>
    private Crossing[] Crossings(long map, long next, string side)
    {
        var changed = Altered(map) || Altered(next);
        if (!changed && CrossingsKept.TryGetValue((map, next, side), out var kept))
        {
            return kept;
        }

        if (maps.Info(map) is not { } info || PartsOf(map) is not { } parts)
        {
            return [];
        }

        var other = maps.Info(next);
        var otherFloor = maps.Walkable(next, false);
        var otherParts = PartsOf(next);
        int PartAt(int cell)
        {
            if (other is null || otherFloor is null || otherParts is null)
            {
                return 0;
            }

            var landing = Landings.TryGetValue((map, cell, side), out var seen) ? seen : MapParts.Landing(other, otherFloor, cell, side);
            return landing < 0 ? 0 : otherParts[landing];
        }

        var found = ExitCells(info, side).Where(c => parts[c] != 0).GroupBy(c => (From: parts[c], To: PartAt(c))).Select(g => new Crossing(g.Key.From, g.Key.To, [.. g])).ToArray();
        if (!changed)
        {
            CrossingsKept[(map, next, side)] = found;
        }

        return found;
    }

    /// <summary>The places one step away from a place, over the ways out the given function lists for a map.</summary>
    private IEnumerable<PartStep> StepsFrom(Place from, Func<long, IEnumerable<(long Map, string Side)>> ways)
    {
        foreach (var (next, side) in ways(from.Map))
        {
            foreach (var to in Crossings(from.Map, next, side).Where(c => from.Part == 0 || c.From == from.Part).Select(c => c.To).Distinct())
            {
                if (!(_closedWays.TryGetValue((from, next, to), out var until) && until > DateTime.UtcNow))
                {
                    yield return new PartStep(next, side, to);
                }
            }
        }
    }

    /// <summary>The first step of the shortest walk (in maps) from here to a map the goal accepts, and the maps on the way, or null.</summary>
    private (PartStep Step, int Hops)? RouteTo(Func<long, bool> goal, int limit)
    {
        var (hops, first) = WalkFrom(limit, 20_000, goal);
        var reached = first.Keys.Where(p => goal(p.Map)).OrderBy(p => hops[p]).ToList();
        return reached.Count == 0 ? null : (first[reached[0]], hops[reached[0]]);
    }

    /// <summary>The maps walked from here to each place around (up to <paramref name="limit"/>), with the first step towards each.</summary>
    private (Dictionary<Place, int> Hops, Dictionary<Place, PartStep> First) WalkFrom(int limit, int most = 6000, Func<long, bool>? until = null)
    {
        if (WalksSafely)
        {
            return WalkSafelyFrom(limit, most, until);
        }

        var start = Here();
        var hops = new Dictionary<Place, int> { [start] = 0 };
        var first = new Dictionary<Place, PartStep>();
        var queue = new Queue<Place>([start]);
        while (queue.Count > 0 && hops.Count < most)
        {
            var current = queue.Dequeue();
            if (hops[current] >= limit)
            {
                continue;
            }

            foreach (var step in StepsFrom(current, KeptNeighbours))
            {
                var place = new Place(step.Map, step.Part);
                if (hops.TryAdd(place, hops[current] + 1))
                {
                    first[place] = current == start ? step : first[current];
                    if (until?.Invoke(step.Map) == true)
                    {
                        return (hops, first);
                    }

                    queue.Enqueue(place);
                }
            }
        }

        return (hops, first);
    }

    /// <summary>After a map change: a landing in another part than foreseen is kept for the next time.</summary>
    private void NoteLanding()
    {
        if (_crossing is not { } c)
        {
            return;
        }

        _crossing = null;
        if (c.Next != _mapId || MapParts.Of(maps, _mapId) is not { } parts || parts[_myCell] == 0 || maps.Info(_mapId) is not { } info || maps.Walkable(_mapId, false) is not { } floor)
        {
            return;
        }

        var foreseen = Landings.TryGetValue((c.Map, c.Cell, c.Side), out var seen) ? seen : MapParts.Landing(info, floor, c.Cell, c.Side);
        if (foreseen < 0 || parts[foreseen] != parts[_myCell])
        {
            log($"map {c.Map} left by cell {c.Cell} ({c.Side}) lands on cell {_myCell} of map {_mapId}, not {foreseen}: noted");
            Landings[(c.Map, c.Cell, c.Side)] = _myCell;
            CrossingsKept.TryRemove((c.Map, _mapId, c.Side), out _);
        }
    }

    /// <summary>
    /// How near a resource each part of a map comes: the distance from its closest cell (1: right beside it). Only the parts with a way out
    /// count, and the one given: a few closed-in cells in the water are nobody's way.
    /// </summary>
    private Dictionary<int, int> Approaches(long map, int cell, int mine = 0)
    {
        var near = new Dictionary<int, int>();
        if (PartsOf(map) is not { } parts || maps.Info(map) is not { } info)
        {
            return near;
        }

        var open = Enumerable.Range(0, 560).Where(c => parts[c] != 0 && info.Change[c] != 0).Select(c => parts[c]).Append(mine).ToHashSet();
        for (var c = 0; c < 560; c++)
        {
            if (parts[c] != 0 && open.Contains(parts[c]))
            {
                var distance = Math.Max(1, MapParts.Beside(c, cell));
                if (!near.TryGetValue(parts[c], out var known) || distance < known)
                {
                    near[parts[c]] = distance;
                }
            }
        }

        return near;
    }

    /// <summary>Whether the server refuses a job's resources from that far: three refusals from there or nearer, and no success from there or further.</summary>
    private static bool FarRefused(int job, int distance)
    {
        var uses = FarUses.Where(u => u.Key.Job == job).ToList();
        return distance > 1 && !uses.Any(u => u.Key.Distance >= distance && u.Value.Good > 0) && uses.Where(u => u.Key.Distance <= distance).Sum(u => u.Value.Refused) >= 3;
    }

    // How near one can come to each resource of the map files, from any side of its map.
    private static readonly ConcurrentDictionary<(long Map, long Element), int> Shores = new();

    /// <summary>The distance from which the server refuses a job's resources, as far as it is known.</summary>
    private static int FarLimit(int job) => Enumerable.Range(2, 40).FirstOrDefault(d => FarRefused(job, d), int.MaxValue);

    /// <summary>How many of the chosen resources of a map can be gathered, those too far from every side of it left out.</summary>
    private double GatherableValue(long map)
    {
        var total = 0.0;
        foreach (var spot in HarvestBook.On(map).Where(s => s.Items.Any(WantedItem)))
        {
            var limit = FarLimit(HarvestBook.OfItem(spot.Items[0])?.Job ?? 0);
            if (limit == int.MaxValue || Shores.GetOrAdd((map, spot.Element), _ => Approaches(map, spot.Cell).Values.DefaultIfEmpty(99).Min()) < limit)
            {
                total += (double)spot.Items.Count(WantedItem) / spot.Items.Length;
            }
        }

        return total;
    }

    private static void NoteUse(int job, int distance, bool good)
    {
        if (distance > 1)
        {
            FarUses.AddOrUpdate((job, distance), good ? (1, 0) : (0, 1), (_, u) => good ? (u.Good + 1, u.Refused) : (u.Good, u.Refused + 1));
        }
    }

    /// <summary>The parts of a map a resource is gathered from: of those that can be walked to, the ones that come the nearest to it.</summary>
    private IEnumerable<int> GatheredFrom(long map, int cell, int job, Dictionary<Place, int> walk)
    {
        var near = Approaches(map, cell);
        if (!walk.ContainsKey(new Place(map, 0)))
        {
            foreach (var part in near.Keys.Where(p => !walk.ContainsKey(new Place(map, p))).ToList())
            {
                near.Remove(part);
            }
        }

        var best = near.Count == 0 ? 0 : near.Values.Min();
        return FarRefused(job, best) ? [] : near.Where(n => n.Value == best).Select(n => n.Key);
    }

    /// <summary>
    /// The walk to the cell the client would use a resource from: one of the cells around it; when none can be reached (a fish out in the
    /// water), the nearest ring of cells with a reachable one. Null when another part of the map, which a way round leads to
    /// (<paramref name="roundTo"/>), comes nearer (<c>Across</c> is then true: the resource is on the other side) or when it cannot be
    /// gathered from anywhere.
    /// </summary>
    private (List<int>? Path, int Distance, bool Across) StandFor(int cell, int job, int[] distance, int[] previous, Func<int, bool> roundTo)
    {
        var here = Here();
        var near = Approaches(_mapId, cell, here.Part);
        var occupied = _groups.Values.ToHashSet();
        var reachable = Enumerable.Range(0, 560).Where(c => distance[c] < int.MaxValue && (c == _myCell || !occupied.Contains(c))).ToList();
        if (reachable.Count == 0)
        {
            return (null, 0, false);
        }

        var ring = reachable.Min(c => Math.Max(1, MapParts.Beside(c, cell)));
        if (near.Any(n => n.Key != here.Part && n.Value < ring && !FarRefused(job, n.Value) && roundTo(n.Key)))
        {
            return (null, ring, true);
        }

        if (FarRefused(job, ring))
        {
            return (null, ring, false);
        }

        var stand = reachable.Where(c => Math.Max(1, MapParts.Beside(c, cell)) == ring).MinBy(c => distance[c]);
        var path = new List<int>();
        for (var c = stand; c != _myCell; c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        return (path, ring, false);
    }
}
