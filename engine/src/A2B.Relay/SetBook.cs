using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The item sets (panoplies) of the game, with their names and pieces: data/&lt;game&gt;/alea-sets.json, written by tools/ZiaData/sets.py
/// (RetroZia, MultiZia) or tools/GearData/sets.py (Alea). The site and the app list the sets a character owns pieces of, and the bot puts
/// one on when asked ("Équiper cette panoplie").
/// </summary>
internal static class SetBook
{
    internal sealed record ItemSet(int Id, string Name, int[] Items);

    private static readonly Lazy<Dictionary<int, ItemSet>> Data = new(Load);
    private static readonly Lazy<Dictionary<int, ItemSet>> ByItem = new(() => Data.Value.Values.SelectMany(s => s.Items.Select(i => (i, s))).GroupBy(x => x.i).ToDictionary(g => g.Key, g => g.First().s));

    public static ItemSet? Get(int id) => Data.Value.GetValueOrDefault(id);

    public static ItemSet? Of(int gid) => ByItem.Value.GetValueOrDefault(gid);

    /// <summary>The pieces of a set that monsters drop (the others are crafted or bought).</summary>
    public static IEnumerable<int> Droppable(ItemSet set) => set.Items.Where(g => DropBook.MonstersFor(g).Count > 0);

    /// <summary>The monsters to farm for the droppable pieces of <paramref name="set"/> not owned yet, the most generous first.</summary>
    public static List<int> MonstersFor(ItemSet set, IReadOnlySet<int> owned) =>
        [.. Droppable(set).Where(g => !owned.Contains(g)).SelectMany(DropBook.MonstersFor).Distinct()];

    /// <summary>The sets with at least one piece monsters drop: the list "Panoplie à farmer" offers.</summary>
    public static IEnumerable<ItemSet> Farmable => Data.Value.Values.Where(s => Droppable(s).Any());

    private static Dictionary<int, ItemSet> Load()
    {
        var found = new Dictionary<int, ItemSet>();
        try
        {
            var path = Path.Combine(BotHub.DataDir, "alea-sets.json");
            if (!File.Exists(path))
            {
                return found;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                var id = int.Parse(entry.Name, System.Globalization.CultureInfo.InvariantCulture);
                found[id] = new ItemSet(id, entry.Value[0].GetString() ?? string.Empty, [.. entry.Value[1].EnumerateArray().Select(i => i.GetInt32())]);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException or InvalidOperationException)
        {
            Console.WriteLine($"sets: alea-sets.json not read ({e.Message})");
        }

        return found;
    }
}
