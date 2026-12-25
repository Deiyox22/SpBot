namespace A2B.Relay;

/// <summary>Finds walks over the 14 x 40 staggered grid, where each of the 8 directions is one step.</summary>
internal static class Pathfinder
{
    /// <summary>The 8 directions (E, SE, S, SW, W, NW, N, NE) as changes of the doubled-x and y coordinates.</summary>
    public static readonly (int Dx, int Dy)[] Steps = [(2, 0), (1, 1), (0, 2), (-1, 1), (-2, 0), (-1, -1), (0, -2), (1, -1)];

    /// <summary>The 4 steps a fighter may take in a fight: the diagonals of the screen, one MP each.</summary>
    public static readonly (int Dx, int Dy)[] FightSteps = [(1, 1), (-1, 1), (-1, -1), (1, -1)];

    /// <summary>The game's distance between cells, the one spell ranges and zones count: 1 to a screen diagonal, 2 to east, south, west or north.</summary>
    public static int MapDistance(int a, int b)
    {
        var (ax, ay) = Coords(a);
        var (bx, by) = Coords(b);
        return Math.Max(Math.Abs(ax - bx), Math.Abs(ay - by));
    }

    public static (int X, int Y) Coords(int cell) => ((2 * (cell % 14)) + ((cell / 14) % 2), cell / 14);

    public static int CellAt(int x, int y)
    {
        var col = (x - (y & 1)) / 2;
        return y is < 0 or > 39 || x < 0 || (x - (y & 1)) % 2 != 0 || col is < 0 or > 13 ? -1 : (y * 14) + col;
    }

    public static int Distance(int a, int b)
    {
        var (ax, ay) = Coords(a);
        var (bx, by) = Coords(b);
        return (Math.Abs(ax - bx) + Math.Abs(ay - by)) / 2;
    }

    /// <summary>The cells to walk from <paramref name="from"/> (excluded) to <paramref name="to"/> (included), or null.</summary>
    public static List<int>? Find(bool[]? walkable, ISet<int> blocked, int from, int to, bool fight = false)
    {
        if (from == to)
        {
            return [];
        }

        var best = new Dictionary<int, int> { [from] = 0 };
        var previous = new Dictionary<int, int>();
        var open = new PriorityQueue<int, int>();
        var steps = fight ? FightSteps : Steps;
        open.Enqueue(from, fight ? MapDistance(from, to) : Distance(from, to));
        while (open.TryDequeue(out var cell, out _))
        {
            if (cell == to)
            {
                var path = new List<int>();
                for (var c = to; c != from; c = previous[c])
                {
                    path.Add(c);
                }

                path.Reverse();
                return path;
            }

            var (x, y) = Coords(cell);
            foreach (var (dx, dy) in steps)
            {
                var next = CellAt(x + dx, y + dy);
                if (next < 0 || blocked.Contains(next) || (walkable is not null && !walkable[next]))
                {
                    continue;
                }

                var cost = best[cell] + 1;
                if (!best.TryGetValue(next, out var known) || cost < known)
                {
                    best[next] = cost;
                    previous[next] = cell;
                    open.Enqueue(next, cost + (fight ? MapDistance(next, to) : Distance(next, to)));
                }
            }
        }

        return null;
    }

    /// <summary>The cost of the cheapest walk from a cell to every other (int.MaxValue when there is none) and the cell before each on it.</summary>
    public static (int[] Distance, int[] Previous) Reach(int[] costs, int from, Func<int, int, bool>? step = null)
    {
        var distance = new int[costs.Length];
        var previous = new int[costs.Length];
        Array.Fill(distance, int.MaxValue);
        distance[from] = 0;
        var open = new PriorityQueue<int, int>();
        open.Enqueue(from, 0);
        while (open.TryDequeue(out var cell, out var reached))
        {
            if (reached > distance[cell])
            {
                continue;
            }

            var (x, y) = Coords(cell);
            foreach (var (dx, dy) in Steps)
            {
                var next = CellAt(x + dx, y + dy);
                if (next >= 0 && costs[next] > 0 && (step is null || step(cell, next)) && reached + costs[next] < distance[next])
                {
                    distance[next] = reached + costs[next];
                    previous[next] = cell;
                    open.Enqueue(next, distance[next]);
                }
            }
        }

        return (distance, previous);
    }

    /// <summary>The cells a key movement walks over, start included.</summary>
    public static List<int> Expand(IReadOnlyList<int> keys)
    {
        var cells = keys.Select(k => k & 4095).ToList();
        var path = new List<int> { cells[0] };
        for (var i = 0; i < cells.Count - 1; i++)
        {
            var direction = keys[i] >> 12;
            var (x, y) = Coords(path[^1]);
            for (var guard = 0; guard < 80; guard++)
            {
                x += Steps[direction].Dx;
                y += Steps[direction].Dy;
                var cell = CellAt(x, y);
                if (cell < 0)
                {
                    break;
                }

                path.Add(cell);
                if (cell == cells[i + 1])
                {
                    break;
                }
            }
        }

        return path;
    }

    /// <summary>Key movements for walking <paramref name="path"/> from <paramref name="from"/>: each key is the direction of the run starting there, then its cell.</summary>
    public static List<object?> Keys(int from, IReadOnlyList<int> path)
    {
        var cells = new List<int> { from };
        cells.AddRange(path);
        var directions = new List<int>();
        for (var i = 1; i < cells.Count; i++)
        {
            var (ax, ay) = Coords(cells[i - 1]);
            var (bx, by) = Coords(cells[i]);
            directions.Add(Array.IndexOf(Steps, (bx - ax, by - ay)));
        }

        var keys = new List<object?>();
        for (var i = 0; i < directions.Count; i++)
        {
            if (i == 0 || directions[i] != directions[i - 1])
            {
                keys.Add((directions[i] << 12) | cells[i]);
            }
        }

        keys.Add((directions[^1] << 12) | cells[^1]);
        return keys;
    }
}

/// <summary>
/// The walk the Alea client itself would ask for ($H in its index-*.js, read on 10 Dec 2026). The server refused the bot's own walks again and
/// again (178 refusals in an evening, the same walk 50 times) and 11 of the 12 refused walks were longer, by the client's measure, than the
/// one it would take: a step east, west, north or south of the screen costs 1.5 and a screen diagonal 1, with a small cost to turn. It also
/// keeps off the map-change cells but the last, and on maps with movement zones it never climbs or drops more than 10 out of a zone.
/// </summary>
internal static class ClientPath
{
    // The client's 8 directions on the map's own axes (x, y): odd ones are the screen diagonals.
    private static readonly (int X, int Y)[] Directions = [(1, 1), (1, 0), (1, -1), (0, -1), (-1, -1), (-1, 0), (-1, 1), (0, 1)];
    private const double TurnCost = 0.004;

    private static (int X, int Y) Point(int cell) => ((cell % 14) + (((cell / 14) + 1) / 2), (cell % 14) - ((cell / 14) / 2));

    private static int CellOf(int x, int y)
    {
        var row = x - y;
        var col = x - ((row + 1) / 2);
        return row is >= 0 and < 40 && col is >= 0 and < 14 && Point((row * 14) + col) == (x, y) ? (row * 14) + col : -1;
    }

    /// <summary>The cells to walk (start excluded), or null. <paramref name="blocked"/> are cells to keep off besides the map's walls.</summary>
    public static List<int>? Find(MapInfo? info, bool[] walkable, ISet<int> blocked, int from, int to, IReadOnlyCollection<int>? crowd = null)
    {
        if (info is { Speed: not null })
        {
            return ZiaPath.Find(info, walkable, blocked, crowd ?? [], from, to);
        }

        if (from == to)
        {
            return [];
        }

        bool Free(int c) => walkable[c] && !blocked.Contains(c);
        var change = info?.Change;
        var step = StepRule(info);
        var path = Search(c => Free(c) && (change is null || change[c] == 0 || c == to), from, to, step) ?? Search(Free, from, to, step);
        path?.RemoveAt(0);
        return path;
    }

    /// <summary>Whether one can step between two cells side by side: on maps with movement zones, not up or down more than 10 out of a zone.</summary>
    public static Func<int, int, bool> StepRule(MapInfo? info) => info is { Speed: not null } ? (a, b) => ZiaPath.Step(info, a, b) : info is { Floor: { } floor, Zone: { } zone } && zone.Contains((byte)1)
        ? (a, b) => Math.Abs(floor[a] - floor[b]) <= 10 || (zone[a] > 0 && zone[a] == zone[b])
        : (_, _) => true;

    private static List<int>? Search(Func<int, bool> ok, int from, int to, Func<int, int, bool> step)
    {
        if (!ok(to))
        {
            return null;
        }

        var target = Point(to);
        double Guess(int c)
        {
            var (x, y) = Point(c);
            return Math.Max(Math.Abs(x - target.X), Math.Abs(y - target.Y));
        }

        // As the client does it, to get the same walk when several cost the same: the open cells in the order they were first added (a
        // JavaScript Set), the first with the lowest score wins, and a cell may be opened again when a cheaper way to it turns up.
        var cost = new Dictionary<int, double> { [from] = 0 };
        var score = new Dictionary<int, double> { [from] = Guess(from) };
        var previous = new Dictionary<int, int>();
        var direction = new Dictionary<int, int>();
        var open = new List<int> { from };
        var isOpen = new HashSet<int> { from };
        while (open.Count > 0)
        {
            var cell = -1;
            var best = double.PositiveInfinity;
            foreach (var c in open)
            {
                var value = score.GetValueOrDefault(c, double.PositiveInfinity);
                if (value < best)
                {
                    best = value;
                    cell = c;
                }
            }

            if (cell < 0)
            {
                return null;
            }

            if (cell == to)
            {
                var path = new List<int> { cell };
                while (previous.TryGetValue(cell, out var back))
                {
                    path.Insert(0, cell = back);
                }

                return path;
            }

            open.Remove(cell);
            isOpen.Remove(cell);
            var (x, y) = Point(cell);
            for (var d = 0; d < 8; d++)
            {
                var next = CellOf(x + Directions[d].X, y + Directions[d].Y);
                if (next < 0 || !ok(next) || !step(cell, next))
                {
                    continue;
                }

                var turn = direction.TryGetValue(cell, out var before) && before != d ? TurnCost : 0;
                var reached = cost.GetValueOrDefault(cell) + (d % 2 == 1 ? 1 : 1.5) + turn;
                if (reached < cost.GetValueOrDefault(next, double.PositiveInfinity) - 1e-9)
                {
                    previous[next] = cell;
                    direction[next] = d;
                    cost[next] = reached;
                    score[next] = reached + Guess(next);
                    if (isOpen.Add(next))
                    {
                        open.Add(next);
                    }
                }
            }
        }

        return null;
    }
}
