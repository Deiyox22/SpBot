namespace A2B.Relay;

/// <summary>
/// What the enemies can do next round, as D3B's AI imagines their reply: each one walks as far as its MP allow and casts from where
/// it ends, so the cells it can hit are those within its spells' range of any cell it can reach. The bot picks cells outside.
/// </summary>
internal sealed partial class FightBot
{
    // Each monster's kind (from its fight entry), and the cells it can hit next round, worked out once per search.
    private readonly Dictionary<long, long> _kindOf = [];
    private readonly Dictionary<long, bool[]> _threat = [];

    private (int Mp, int Reach) MonsterReach(long monster)
    {
        var kind = _kindOf.GetValueOrDefault(monster, -1);
        var traits = kind >= 0 ? TraitsOf(kind) : null;

        // Its MP: what the server says of the fighter, else the game's data.
        var mp = _fighterStats.TryGetValue(monster, out var stats) && stats.TryGetValue(23, out var m) && m.Total > 0 ? (int)m.Total : (traits?.Mp ?? 3);
        var reach = traits?.Reach ?? 0;

        // Unknown reach: a melee monster, one that walks up and hits.
        return (mp, reach > 0 ? reach : 2);
    }

    /// <summary>The cells the monster can hit next round (never null): the area around every cell it can walk to.</summary>
    private bool[] ThreatZone(long monster)
    {
        if (_threat.TryGetValue(monster, out var cached))
        {
            return cached;
        }

        var zone = new bool[560];
        if (_monsters.TryGetValue(monster, out var start))
        {
            var (mp, reach) = MonsterReach(monster);
            var blocked = _monsters.Where(m => m.Key != monster).Select(m => m.Value).ToHashSet();
            if (_myCell >= 0)
            {
                blocked.Add(_myCell);
            }

            var floor = WalkableNow();
            var depth = new Dictionary<int, int> { [start] = 0 };
            var queue = new Queue<int>([start]);
            while (queue.Count > 0)
            {
                var cell = queue.Dequeue();
                if (depth[cell] >= mp)
                {
                    continue;
                }

                var (x, y) = Pathfinder.Coords(cell);
                foreach (var (dx, dy) in Pathfinder.FightSteps)
                {
                    var next = Pathfinder.CellAt(x + dx, y + dy);
                    if (next < 0 || blocked.Contains(next) || depth.ContainsKey(next) || (floor is not null && !floor[next]))
                    {
                        continue;
                    }

                    depth[next] = depth[cell] + 1;
                    queue.Enqueue(next);
                }
            }

            foreach (var standing in depth.Keys)
            {
                for (var c = 0; c < 560; c++)
                {
                    if (!zone[c] && Distance(standing, c) <= reach)
                    {
                        zone[c] = true;
                    }
                }
            }
        }

        _threat[monster] = zone;
        return zone;
    }
}
