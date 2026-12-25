using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The gear monsters drop (data/zia/alea-drops.json, written by tools/ZiaData/drops.py from the client): for "Équipement à obtenir" in the
/// Farm mode, the bot farms the monsters that drop the piece chosen until it has it.
/// </summary>
internal static class DropBook
{
    internal sealed record Dropper(int Monster, double Rate, string Name, bool Boss);

    internal sealed record Piece(int Gid, string Name, int Level, int Kind, int Stats, Dropper[] Droppers, int[] Zones);

    private static readonly Lazy<IReadOnlyDictionary<int, Piece>> Data = new(Load);

    public static IReadOnlyDictionary<int, Piece> Pieces => Data.Value;

    /// <summary>The monsters to farm for <paramref name="gid"/>: those the bot knows where to find, the most generous first.</summary>
    public static List<int> MonstersFor(int gid) =>
        Pieces.TryGetValue(gid, out var piece) ? [.. piece.Droppers.Where(d => ZoneBook.Monsters.ContainsKey(d.Monster)).OrderByDescending(d => d.Rate).Select(d => d.Monster)] : [];

    private static Dictionary<int, Piece> Load()
    {
        var found = new Dictionary<int, Piece>();
        try
        {
            var path = Path.Combine(BotHub.DataDir, "alea-drops.json");
            if (!File.Exists(path))
            {
                return found;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(path));
            foreach (var entry in document.RootElement.EnumerateObject())
            {
                var a = entry.Value;
                var gid = int.Parse(entry.Name, System.Globalization.CultureInfo.InvariantCulture);
                var droppers = a[4].EnumerateArray().Select(d => new Dropper(d[0].GetInt32(), d[1].GetDouble(), d[2].GetString() ?? string.Empty, d[3].GetBoolean())).ToArray();
                found[gid] = new Piece(gid, a[0].GetString() ?? string.Empty, a[1].GetInt32(), a[2].GetInt32(), a[3].GetInt32(), droppers, [.. a[5].EnumerateArray().Select(z => z[0].GetInt32())]);
            }
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or FormatException)
        {
        }

        return found;
    }
}
