using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Walking outside fights. The server goes by the client's own cells (data/alea-grids.json): of 89 cells it refused, 87 are closed there. So
/// a closed cell is never crossed: a river cutting the map in two is gone round (see FightBot.Parts.cs). The cells actors stood on and those
/// refused are still remembered, and only in dungeons may a closed cell someone crossed be tried when there is no other way.
/// </summary>
internal sealed partial class FightBot
{
    private const int KnownCost = 10;
    private const int FreeCost = 11;
    private const int EdgeCost = 13;
    private const int WallCost = 200;

    private sealed class Ground
    {
        public HashSet<int> Good { get; init; } = [];

        public HashSet<int> Bad { get; init; } = [];
    }

    private readonly Dictionary<long, Ground> _ground = [];

    // Cells refused since the last accepted walk: right after a fight the server may refuse everything, so they only count once it accepts one.
    private readonly HashSet<int> _suspects = [];
    private bool _groundChanged;
    private bool _moveRefused;

    // On while RoamAsync asks for parts of a refused walk: the walk the server held was closed at the first refusal already.
    private bool _probing;

    // The cells of the last walk asked for (the client's own way to the goal, not always the one planned): a refusal is about these.
    private IReadOnlyList<int> _walkAsked = [];

    /// <summary>The cells of this map the server refused to let the character walk on.</summary>
    private HashSet<int> RefusedCells() => [.. GroundHere().Bad, .. _suspects];

    private string GroundPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "ground.json");

    private Ground GroundHere()
    {
        if (!_ground.TryGetValue(_mapId, out var ground))
        {
            _ground[_mapId] = ground = new Ground();
        }

        return ground;
    }

    /// <summary>An actor stood on these cells outside a fight: they can be walked on.</summary>
    private void LearnGround(IEnumerable<int> cells)
    {
        if (_inFight || _mapId == 0)
        {
            return;
        }

        var ground = GroundHere();
        foreach (var cell in cells)
        {
            if (cell is >= 0 and < 560)
            {
                _groundChanged |= ground.Good.Add(cell) | ground.Bad.Remove(cell);
                _suspects.Remove(cell);
            }
        }
    }

    /// <summary>Learns the cell a character or a monster group stands on (an NPC may be drawn on a wall).</summary>
    private void LearnStanding(IReadOnlyDictionary<string, object?> actor)
    {
        if (actor["$type"] is string type && (type.Contains("GroupMonster", StringComparison.Ordinal) || type.Contains("Character", StringComparison.Ordinal))
            && actor["disposition"] is IReadOnlyDictionary<string, object?> stands)
        {
            LearnGround([(int)ToLong(stands["cellId"])]);
        }
    }

    private void LoadGround()
    {
        try
        {
            if (File.Exists(GroundPath))
            {
                MergeGround();
                log($"ground known on {_ground.Count} map(s)");
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException)
        {
            log($"ground not loaded: {e.Message}");
        }
    }

    /// <summary>Adds what the file knows, which another account's bot may have written; a cell someone stood on is never bad.</summary>
    private void MergeGround()
    {
        foreach (var (map, saved) in JsonSerializer.Deserialize<Dictionary<string, Ground>>(File.ReadAllText(GroundPath)) ?? [])
        {
            var id = long.Parse(map, CultureInfo.InvariantCulture);
            if (!_ground.TryGetValue(id, out var ground))
            {
                _ground[id] = ground = new Ground();
            }

            ground.Good.UnionWith(saved.Good);
            ground.Bad.UnionWith(saved.Bad);
            ground.Bad.ExceptWith(ground.Good);
        }
    }

    private void SaveGround()
    {
        if (!_groundChanged || IsCompanion)
        {
            return;
        }

        try
        {
            lock (Returns)
            {
                if (File.Exists(GroundPath))
                {
                    MergeGround();
                }

                // Written aside first, so that a stop in the middle never leaves half a file.
                File.WriteAllText(GroundPath + ".tmp", JsonSerializer.Serialize(_ground.ToDictionary(g => g.Key.ToString(CultureInfo.InvariantCulture), g => g.Value)));
                File.Move(GroundPath + ".tmp", GroundPath, true);
            }

            _groundChanged = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            // Saved with the next change.
        }
    }

    /// <summary>What a step onto each cell costs here; 0 for a cell that cannot be entered. <paramref name="loose"/>: the closed cells too, dearly.</summary>
    private int[] RoamCosts(bool loose = false)
    {
        var free = FloorHere();
        var ground = GroundHere();
        var costs = new int[560];
        for (var cell = 0; cell < 560; cell++)
        {
            if (ground.Bad.Contains(cell) || _suspects.Contains(cell))
            {
                continue;
            }

            if (!loose && free is not null && !free[cell])
            {
                continue;
            }

            if (ground.Good.Contains(cell))
            {
                costs[cell] = KnownCost;
            }
            else if (free is null)
            {
                costs[cell] = FreeCost;
            }
            else if (!free[cell])
            {
                costs[cell] = WallCost;
            }
            else
            {
                // The server's walls differ from the file's next to them: keep away when it costs nothing.
                var (x, y) = Pathfinder.Coords(cell);
                var edge = Pathfinder.FightSteps.Any(s => Pathfinder.CellAt(x + s.Dx, y + s.Dy) is >= 0 and var next && !free[next]);
                costs[cell] = edge ? EdgeCost : FreeCost;
            }
        }

        return costs;
    }

    /// <summary>The cheapest walk to one of the goals, around the other monster groups, or null.</summary>
    private List<int>? RoamPath(IReadOnlyCollection<int> goals) =>
        RoamPath(goals, false, true) ?? RoamPath(goals, false, false) ?? (BotHub.IsDungeonMap(_mapId) ? RoamPath(goals, true, true) : null);

    private List<int>? RoamPath(IReadOnlyCollection<int> goals, bool loose, bool aroundGroups)
    {
        var costs = RoamCosts(loose);
        foreach (var cell in aroundGroups ? _groups.Values.ToList() : [])
        {
            if (!goals.Contains(cell))
            {
                costs[cell] = 0;
            }
        }

        var (distance, previous) = Pathfinder.Reach(costs, _myCell, loose ? null : ClientPath.StepRule(maps.Info(_mapId)));
        var goal = goals.Where(g => distance[g] < int.MaxValue).OrderBy(g => distance[g]).DefaultIfEmpty(-1).First();
        if (goal < 0)
        {
            return null;
        }

        var path = new List<int>();
        for (var c = goal; c != _myCell; c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        return path;
    }

    /// <summary>
    /// Walks to one of the goals (asked again before each walk, as a monster group moves). A refusal takes a few milliseconds, so when a walk
    /// is refused the bot halves it until it knows the cell at fault, then goes around it.
    /// </summary>
    private async Task<bool> RoamAsync(Func<IReadOnlyCollection<int>> goals)
    {
        var map = _mapId;
        var deaf = 0;
        for (var walk = 0; walk < 25 && !_inFight && _mapId == map && _myCell >= 0; walk++)
        {
            var wanted = goals();
            if (wanted.Contains(_myCell))
            {
                return true;
            }

            var path = RoamPath(wanted);
            if (path is null)
            {
                log("no walk found");
                break;
            }

            var length = path.Count;
            var asked = false;
            for (var part = 0; part < 30; part++)
            {
                var from = _myCell;
                _probing = part > 0;
                bool moved;
                try
                {
                    moved = await TryMoveAsync(path.Take(length).ToList());
                }
                finally
                {
                    _probing = false;
                }

                if (moved)
                {
                    deaf = 0;
                    if (_mapId == map && _suspects.Count > 0)
                    {
                        log($"cells the server refuses on map {map}: {string.Join(", ", _suspects)}");
                        GroundHere().Bad.UnionWith(_suspects);
                        _groundChanged = true;
                        _suspects.Clear();
                        SaveGround();
                    }

                    break;
                }

                if (_inFight || _mapId != map)
                {
                    return false;
                }

                if (_myCell != from)
                {
                    // The character was not where the bot thought: the server just said where it stands.
                    break;
                }

                if (_moveRefused && _walkAsked.Count > 0)
                {
                    path = [.. _walkAsked];
                    length = path.Count;
                }

                var good = GroundHere().Good;
                var doubtful = Enumerable.Range(0, length).Where(i => !good.Contains(path[i])).ToList();
                if (!_moveRefused || doubtful.Count == 0)
                {
                    // No answer, or a refusal on cells known to be fine: the server is not listening yet.
                    if (++deaf >= 4)
                    {
                        _suspects.Clear();
                        return false;
                    }

                    await Task.Delay(300, _token);
                    break;
                }

                if (doubtful.Count > 1)
                {
                    length = doubtful[(doubtful.Count - 1) / 2] + 1;
                    continue;
                }

                if (!asked)
                {
                    // One cell left: ask again before blaming it, the server sometimes refuses a walk for another reason.
                    asked = true;
                    length = doubtful[0] + 1;
                    await Task.Delay(250, _token);
                    continue;
                }

                _suspects.Add(path[doubtful[0]]);
                if (_suspects.Count >= 8)
                {
                    log("the server refuses every walk: waiting a little");
                    _suspects.Clear();
                    await Task.Delay(1000, _token);
                    return false;
                }

                break;
            }
        }

        _suspects.Clear();
        return false;
    }

    /// <summary>The group to attack first so that clearing the map, then leaving it, takes the least walking.</summary>
    private long FirstOfTour(IReadOnlyList<KeyValuePair<long, int>> groups)
    {
        if (groups.Count == 1 || _myCell < 0)
        {
            return groups[0].Key;
        }

        const int far = 100_000;
        var costs = RoamCosts();
        var rule = ClientPath.StepRule(maps.Info(_mapId));
        var (start, _) = Pathfinder.Reach(costs, _myCell, rule);
        var stops = groups.OrderBy(g => start[g.Value]).Take(9).ToList();
        var n = stops.Count;
        var exits = maps.Info(_mapId) is { } info && !BotHub.IsDungeonMap(_mapId) ? Ways().Select(w => (Cells: ExitCells(info, w.Side), w.Seconds)).ToList() : [];
        var reach = stops.Select(s => Pathfinder.Reach(costs, s.Value, rule).Distance).ToArray();

        // best[done, last]: the least walking left once the groups in "done" are beaten and the character stands on the last one.
        var best = new int[1 << n, n];
        for (var done = (1 << n) - 1; done > 0; done--)
        {
            for (var last = 0; last < n; last++)
            {
                var left = done == (1 << n) - 1 ? exits.Select(e => (int)(SecondsBy(reach[last], e.Cells, e.Seconds) / SecondsPerCost)).DefaultIfEmpty(0).Min() : int.MaxValue;
                for (var to = 0; to < n; to++)
                {
                    if ((done & (1 << to)) == 0)
                    {
                        left = Math.Min(left, Math.Min(far, reach[last][stops[to].Value]) + best[done | (1 << to), to]);
                    }
                }

                best[done, last] = left;
            }
        }

        return stops[Enumerable.Range(0, n).MinBy(i => Math.Min(far, start[stops[i].Value]) + best[1 << i, i])].Key;
    }
}
