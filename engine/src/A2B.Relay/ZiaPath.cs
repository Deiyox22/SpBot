namespace A2B.Relay;

/// <summary>
/// The walk the Zia client itself would ask for, out of fights: its path search line for line (findPath of its scripts, December 2026, which
/// is Dofus 2's own, with its quirks), so that the server sees the same requests from the bot as from the player.
/// </summary>
internal static class ZiaPath
{
    private const int Cells = 560;
    private static readonly int[] X = new int[Cells], Y = new int[Cells];
    private static readonly Dictionary<(int, int), int> Ids = [];

    static ZiaPath()
    {
        for (var c = 0; c < Cells; c++)
        {
            (X[c], Y[c]) = ((c % 14) + (((c / 14) + 1) / 2), (c % 14) - (c / 14 / 2));
            Ids[(X[c], Y[c])] = c;
        }
    }

    private static int At(int x, int y) => Ids.GetValueOrDefault((x, y), -1);

    private static int Far(int a, int b) => Math.Abs(X[a] - X[b]) + Math.Abs(Y[a] - Y[b]);

    /// <summary>Whether one can step between two cells side by side: on the maps with the newer movement, the floor and the zones count.</summary>
    public static bool Step(MapInfo info, int from, int to)
    {
        if (!info.NewMoves || info.Floor is not { } floor || info.Zone is not { } zone)
        {
            return true;
        }

        var climb = Math.Abs(Math.Abs((int)floor[to]) - Math.Abs((int)floor[from]));
        return !((zone[from] != zone[to] && climb > 0) || (zone[from] == zone[to] && zone[to] == 0 && climb > 11));
    }

    /// <summary>The cells to walk (start excluded), or null. <paramref name="crowd"/>: where someone stands, walked through only when the way round is long.</summary>
    public static List<int>? Find(MapInfo info, bool[] walkable, ISet<int> blocked, IReadOnlyCollection<int> crowd, int from, int to)
    {
        if (from == to)
        {
            return [];
        }

        var speed = info.Speed!;
        var taken = new bool[Cells];
        foreach (var c in crowd)
        {
            if (c is >= 0 and < Cells)
            {
                taken[c] = true;
            }
        }

        taken[from] = true;
        bool Open(int x, int y, int before)
        {
            var c = At(x, y);
            return c >= 0 && walkable[c] && !blocked.Contains(c) && (before < 0 || before == c || Step(info, before, c));
        }

        int Weight(int x, int y)
        {
            var c = At(x, y);
            return taken[c] ? 20 : 1 + (speed[c] >= 0 ? 5 - speed[c] : 11 - speed[c]);
        }

        bool ZoneChange(int a, int b) => info.Zone is { } zone && info.Floor is { } floor && zone[a] != zone[b] && Math.Abs((int)floor[a]) == Math.Abs((int)floor[b]);

        int tx = X[to], ty = Y[to], ox = X[from], oy = Y[from];
        var parent = Enumerable.Repeat(-1, Cells).ToArray();
        var cost = new int[Cells];
        var score = new int[Cells];
        var closed = new bool[Cells];
        var open = new List<int> { from };
        while (open.Count > 0 && !closed[to])
        {
            var (best, index) = (99999999, 0);
            for (var i = 0; i < open.Count; i++)
            {
                if (score[open[i]] <= best)
                {
                    (best, index) = (score[open[i]], i);
                }
            }

            // The client compares this counter with a coordinate below (a slip of the original game): kept, it changes which walk wins.
            var leftover = open.Count;
            var cell = open[index];
            open[index] = open[^1];
            open.RemoveAt(open.Count - 1);
            closed[cell] = true;
            var (cx, cy) = (X[cell], Y[cell]);
            for (var y = cy - 1; y <= cy + 1; y++)
            {
                for (var x = cx - 1; x <= cx + 1; x++)
                {
                    var next = At(x, y);
                    if (next < 0 || closed[next] || next == cell || !Open(x, y, cell) || !(y == cy || x == cx || Open(cx, y, cell) || Open(x, cy, cell)))
                    {
                        continue;
                    }

                    var weight = next == to ? 1 : taken[next] ? 20 : speed[next] >= 0 ? 6 - speed[next] : 12 - speed[next];
                    var reached = cost[cell] + ((y == cy || x == cx ? 10 : 15) * weight);
                    bool sumTo = x + y == tx + ty, sumFrom = x + y == ox + oy, gapTo = x - y == tx - ty, gapFrom = x - y == ox - oy;
                    if ((!sumTo && !gapTo) || (!sumFrom && !gapFrom))
                    {
                        reached += Far(next, to) + Far(next, from);
                    }

                    reached -= x == tx || y == ty ? 3 : 0;
                    reached -= sumTo || gapTo || x + y == cx + cy || x - y == cx - cy ? 2 : 0;
                    reached -= leftover == ox || y == oy ? 3 : 0;
                    reached -= sumFrom || gapFrom ? 2 : 0;
                    if (parent[next] == -1 || reached < cost[next])
                    {
                        parent[next] = cell;
                        cost[next] = reached;
                        score[next] = (int)((10 * Math.Sqrt(((ty - y) * (ty - y)) + ((tx - x) * (tx - x)))) + reached);
                        if (!open.Contains(next))
                        {
                            open.Add(next);
                        }
                    }
                }
            }
        }

        if (parent[to] == -1)
        {
            return null;
        }

        // Back from the end, straightening the walk where a neighbour further back can be reached at once.
        var path = new List<int>();
        var guard = 0;
        for (var c = to; c != from; c = parent[c])
        {
            if (++guard > Cells)
            {
                return null;
            }

            path.Insert(0, c);
            var one = parent[c];
            var two = one == -1 ? -1 : parent[one];
            var three = two == -1 ? -1 : parent[two];
            var (x, y) = (X[c], Y[c]);
            if (two != -1 && Far(c, two) == 1)
            {
                if (Open(x, y, two))
                {
                    parent[c] = two;
                }
            }
            else if (three != -1 && Far(c, three) == 2)
            {
                var mx = x + (int)Math.Floor(((X[three] - x) / 2.0) + 0.5);
                var my = y + (int)Math.Floor(((Y[three] - y) / 2.0) + 0.5);
                if (Open(mx, my, c) && Weight(mx, my) < 2)
                {
                    parent[c] = At(mx, my);
                }
            }
            else if (two != -1 && Far(c, two) == 2)
            {
                var (x2, y2, x1, y1) = (X[two], Y[two], X[one], Y[one]);
                var straight = !ZoneChange(c, one) && !ZoneChange(one, two);
                if ((x + y == x2 + y2 && x - y != x1 - y1 && straight) || (x - y == x2 - y2 && x - y != x1 - y1 && straight))
                {
                    parent[c] = two;
                }
                else if (x == x2 && x != x1 && Open(x, y1, c) && Weight(x, y1) < 2)
                {
                    parent[c] = At(x, y1);
                }
                else if (y == y2 && y != y1 && Open(x1, y, c) && Weight(x1, y) < 2)
                {
                    parent[c] = At(x1, y);
                }
            }

            if (parent[c] == -1)
            {
                return null;
            }
        }

        return path;
    }
}
