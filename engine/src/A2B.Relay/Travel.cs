using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Where each key drops and how to walk there, from data/alea-travel.json (tools/GearData/keyzones.py): the sub-areas whose monsters drop
/// a key, the dungeons' entrances, the zaaps, and every map's world position. The map files name some neighbours Alea removed (seen: above
/// 156240384, at Cania, the file names 156240641, a map that does not exist; the map there is 127927823): the position gives the real one.
/// </summary>
internal static class Travel
{
    internal sealed record Zone(int Sub, string Name, int Level, long Zaap, double Weight, long[] Maps);

    private sealed record FileData(Dictionary<string, Zone[]> Keys, Dictionary<string, long> Entrances, Dictionary<string, int[]> Positions, long[] Zaaps);

    internal readonly record struct Place(int X, int Y, int World, bool Outdoor, int Sub);

    private static readonly object Gate = new();
    private static bool _loaded;
    private static Dictionary<int, Zone[]> _keys = [];
    private static Dictionary<int, long> _entrances = [];
    private static Dictionary<long, Place> _places = [];
    private static Dictionary<(int X, int Y, int World), List<long>> _at = [];
    private static HashSet<long> _zaaps = [];
    private static Dictionary<long, Dictionary<string, long>> _scrolls = [];

    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private static void Load()
    {
        lock (Gate)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            try
            {
                var scrolls = Path.Combine(BotHub.DataDir, "alea-scroll.json");
                _scrolls = File.Exists(scrolls) ? JsonSerializer.Deserialize<Dictionary<long, Dictionary<string, long>>>(File.ReadAllText(scrolls)) ?? [] : [];
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }

            try
            {
                var path = Path.Combine(BotHub.DataDir, "alea-travel.json");
                if (!File.Exists(path) || JsonSerializer.Deserialize<FileData>(File.ReadAllText(path), Options) is not { } data)
                {
                    return;
                }

                _keys = data.Keys.ToDictionary(k => int.Parse(k.Key, System.Globalization.CultureInfo.InvariantCulture), k => k.Value);
                _entrances = data.Entrances.ToDictionary(k => int.Parse(k.Key, System.Globalization.CultureInfo.InvariantCulture), k => k.Value);
                _places = data.Positions.Where(p => p.Value.Length >= 5).ToDictionary(
                    p => long.Parse(p.Key, System.Globalization.CultureInfo.InvariantCulture),
                    p => new Place(p.Value[0], p.Value[1], p.Value[2], p.Value[3] != 0, p.Value[4]));
                _at = _places.GroupBy(p => (p.Value.X, p.Value.Y, p.Value.World)).ToDictionary(g => g.Key, g => g.Select(p => p.Key).ToList());
                _zaaps = [.. data.Zaaps];
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException)
            {
            }
        }
    }

    /// <summary>The map the client's own table (MapScrollActions, tools/GearData/scroll.py) puts on a side of a map, whatever the map file names; 0: none.</summary>
    public static long Scroll(long map, string side)
    {
        Load();
        return _scrolls.TryGetValue(map, out var sides) ? sides.GetValueOrDefault(side) : 0;
    }

    /// <summary>The sub-areas where a key drops, the best first.</summary>
    public static Zone[] ZonesOf(int key)
    {
        Load();
        return _keys.GetValueOrDefault(key, []);
    }

    public static long EntranceOf(int dungeon)
    {
        Load();
        return _entrances.GetValueOrDefault(dungeon);
    }

    private static Dictionary<int, int>? _subLevels;

    /// <summary>A sub-area's level, from the zones of the keys and of the resources; 0 when it is not known.</summary>
    public static int LevelOfSub(int sub)
    {
        if (_subLevels is null)
        {
            Load();
            var levels = HarvestBook.Subs.ToDictionary(s => s.Key, s => s.Value.Level);
            foreach (var zone in _keys.Values.SelectMany(z => z))
            {
                levels.TryAdd(zone.Sub, zone.Level);
            }

            _subLevels = levels;
        }

        return _subLevels.GetValueOrDefault(sub);
    }

    /// <summary>Every dungeon's entrance map, one dungeon for each map.</summary>
    public static IEnumerable<(int Dungeon, long Map)> Entrances()
    {
        Load();
        return _entrances.Where(e => e.Value > 0).GroupBy(e => e.Value).Select(g => (g.Min(e => e.Key), g.Key));
    }

    public static IEnumerable<long> ZaapMaps()
    {
        Load();
        return _zaaps;
    }

    /// <summary>Zaaps the server itself named: the truth, whatever the files say (the Zia client's table is an old one).</summary>
    public static void AddZaaps(IEnumerable<long> zaaps)
    {
        Load();
        _zaaps = [.. _zaaps, .. zaaps];
    }

    public static bool IsZaap(long map)
    {
        Load();
        return _zaaps.Contains(map);
    }

    public static Place? PlaceOf(long map)
    {
        Load();
        return _places.TryGetValue(map, out var place) ? place : null;
    }

    /// <summary>Every map's world position, for the resource map.</summary>
    public static IEnumerable<(long Map, Place Place)> Places()
    {
        Load();
        return _places.Select(p => (p.Key, p.Value));
    }

    /// <summary>The sub-area of a map: the map file's, else the positions'.</summary>
    public static int SubOf(MapStore maps, long map) => maps.Info(map)?.SubArea ?? PlaceOf(map)?.Sub ?? -1;

    /// <summary>
    /// The map really next to a map on a side, when the map file names one that no longer exists: the map at the next position on the same
    /// world map, an outdoor one first, one the map files know first. The named one otherwise.
    /// </summary>
    public static long Guess(MapStore maps, long from, string side, long named)
    {
        if (maps.Info(named) is not null || PlaceOf(from) is not { } place)
        {
            return named;
        }

        var (dx, dy) = side switch
        {
            "top" => (0, -1),
            "bottom" => (0, 1),
            "left" => (-1, 0),
            _ => (1, 0),
        };
        if (!_at.TryGetValue((place.X + dx, place.Y + dy, place.World), out var there))
        {
            return named;
        }

        return there.OrderByDescending(m => _places[m].Outdoor == place.Outdoor).ThenByDescending(m => maps.Info(m) is not null).First();
    }

    /// <summary>
    /// The first step of the shortest walk (in maps) from a map to one the goal accepts, and the number of maps on the way, or null when
    /// none is within <paramref name="limit"/> maps. <paramref name="ways"/> gives each map's ways out (the map reached and the side).
    /// </summary>
    public static (long Map, string Side, int Hops)? Route(long from, Func<long, IEnumerable<(long Map, string Side)>> ways, Func<long, bool> goal, int limit)
    {
        var first = new Dictionary<long, (long Map, string Side)>();
        var hops = new Dictionary<long, int> { [from] = 0 };
        var queue = new Queue<long>([from]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            if (hops[current] >= limit)
            {
                continue;
            }

            foreach (var (next, side) in ways(current))
            {
                if (!hops.TryAdd(next, hops[current] + 1))
                {
                    continue;
                }

                first[next] = current == from ? (next, side) : first[current];
                if (goal(next))
                {
                    return (first[next].Map, first[next].Side, hops[next]);
                }

                queue.Enqueue(next);
            }
        }

        return null;
    }
}
