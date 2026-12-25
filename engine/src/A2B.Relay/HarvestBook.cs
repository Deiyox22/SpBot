using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The gathering jobs' resources, from data/alea-harvest.json (tools/GearData/harvest.py, made from the client's files): each skill with
/// its job, the job level it asks and the resource it gives; how many of each resource every sub-area has; and every map's resources with
/// their cell, from the map files, where each graphic is one resource. A few elements are another one than their graphic: what the server
/// says of an element when a character sees its map is kept in data/harvest-learned.json, for every character and every player, and wins.
/// </summary>
internal static class HarvestBook
{
    internal sealed record Harvest(int Skill, int Job, int Level, int Item, int Interactive, string Name);

    internal sealed record SubArea(string Name, int Level, Dictionary<string, int> Items, long[] Maps);

    /// <summary>A resource of a map: its element, its cell, and the resources it may be (one when sure).</summary>
    internal readonly record struct Spot(long Element, int Cell, int[] Items);

    private sealed record FileData(Dictionary<string, string> Jobs, Harvest[] Skills, int[][]? Looks, Dictionary<string, long[][]>? Maps, Dictionary<string, SubArea>? Subs);

    private sealed class Book
    {
        public Dictionary<int, string> Jobs { get; init; } = [];

        public Dictionary<int, Harvest> Skills { get; init; } = [];

        public Dictionary<int, Harvest> ByItem { get; init; } = [];

        public int[][] Looks { get; init; } = [];

        public Dictionary<long, long[][]> Maps { get; init; } = [];

        public Dictionary<int, SubArea> Subs { get; init; } = [];
    }

    private static readonly Lazy<Book> Data = new(Load);

    private static readonly object Gate = new();

    private static Dictionary<long, int>? _learned;

    private static string LearnedPath => Path.Combine(BotHub.DataDir, "harvest-learned.json");

    private static Book Load()
    {
        try
        {
            var path = Path.Combine(BotHub.DataDir, "alea-harvest.json");
            var file = JsonSerializer.Deserialize<FileData>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (file is not null)
            {
                return new Book
                {
                    Jobs = file.Jobs.ToDictionary(j => int.Parse(j.Key, System.Globalization.CultureInfo.InvariantCulture), j => j.Value),
                    Skills = file.Skills.ToDictionary(s => s.Skill),
                    ByItem = file.Skills.GroupBy(s => s.Item).ToDictionary(g => g.Key, g => g.First()),
                    Looks = file.Looks ?? [],
                    Maps = Own((file.Maps ?? []).ToDictionary(m => long.Parse(m.Key, System.Globalization.CultureInfo.InvariantCulture), m => m.Value)),
                    Subs = (file.Subs ?? []).ToDictionary(s => int.Parse(s.Key, System.Globalization.CultureInfo.InvariantCulture), s => s.Value),
                };
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException)
        {
        }

        return new Book();
    }

    /// <summary>
    /// Each resource on its own map only. The map files draw a resource standing near an edge on the neighbour map too, on a cell of its edge
    /// (7868 of the 14087 resources): the server does not give it there (onCurrentMap), nothing is gathered from that side. When one copy
    /// stands inside its map, the others, on an edge, are such drawings.
    /// </summary>
    private static Dictionary<long, long[][]> Own(Dictionary<long, long[][]> maps)
    {
        static bool OnEdge(long cell) => cell / 14 is 0 or 1 or 38 or 39 || cell % 14 is 0 or 13;
        var inside = maps.Values.SelectMany(m => m).Where(s => s.Length >= 3 && !OnEdge(s[1])).Select(s => s[0]).ToHashSet();
        return maps.ToDictionary(m => m.Key, m => m.Value.Where(s => s.Length < 3 || !OnEdge(s[1]) || !inside.Contains(s[0])).ToArray());
    }

    public static IReadOnlyDictionary<int, string> Jobs => Data.Value.Jobs;

    public static IReadOnlyDictionary<int, SubArea> Subs => Data.Value.Subs;

    public static Harvest? Of(long skill) => Data.Value.Skills.GetValueOrDefault((int)skill);

    public static Harvest? OfItem(int item) => Data.Value.ByItem.GetValueOrDefault(item);

    /// <summary>Every gatherable resource, for the app's resource picker.</summary>
    public static IEnumerable<Harvest> Resources => Data.Value.ByItem.Values;

    public static string JobName(int job) => Data.Value.Jobs.GetValueOrDefault(job, $"métier {job}");

    private static Dictionary<long, int> Learned()
    {
        lock (Gate)
        {
            if (_learned is null)
            {
                try
                {
                    _learned = File.Exists(LearnedPath)
                        ? (JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(LearnedPath)) ?? []).ToDictionary(e => long.Parse(e.Key, System.Globalization.CultureInfo.InvariantCulture), e => e.Value)
                        : [];
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException)
                {
                    _learned = [];
                }
            }

            return _learned;
        }
    }

    /// <summary>Keeps what the server said the elements of a map are (element, resource). Returns how many were new.</summary>
    public static int Learn(IEnumerable<(long Element, int Item)> seen)
    {
        lock (Gate)
        {
            var learned = Learned();
            var added = 0;
            foreach (var (element, item) in seen)
            {
                if (!learned.TryGetValue(element, out var known) || known != item)
                {
                    learned[element] = item;
                    added++;
                }
            }

            if (added > 0)
            {
                try
                {
                    File.WriteAllText(LearnedPath, JsonSerializer.Serialize(learned.ToDictionary(e => e.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), e => e.Value)));
                }
                catch (IOException)
                {
                }
            }

            return added;
        }
    }

    /// <summary>The resources of a map, from the map files, with what the server said of them when it did.</summary>
    public static IEnumerable<Spot> On(long map)
    {
        var book = Data.Value;
        if (!book.Maps.TryGetValue(map, out var spots))
        {
            yield break;
        }

        var learned = Learned();
        foreach (var spot in spots)
        {
            if (spot.Length < 3)
            {
                continue;
            }

            int[] items;
            lock (Gate)
            {
                items = learned.TryGetValue(spot[0], out var item) ? [item] : spot[2] >= 0 && spot[2] < book.Looks.Length ? book.Looks[spot[2]] : [];
            }

            yield return new Spot(spot[0], (int)spot[1], items);
        }
    }
}
