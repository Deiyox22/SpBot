using System.Text.Json;

namespace A2B.Relay;

/// <summary>The zones with monsters, and who lives there, from data/alea-zones.json (tools/GearData/zones.py).</summary>
internal static class ZoneBook
{
    internal sealed record Zone(int Sub, string Name, int Level, long[] Maps, int[] Monsters);

    internal sealed record Monster(int Id, string Name, int Level, int[] Subs);

    private static readonly Lazy<IReadOnlyDictionary<int, Zone>> Data = new(Load);
    private static readonly Lazy<IReadOnlyDictionary<int, Monster>> Living = new(LoadMonsters);

    public static IReadOnlyDictionary<int, Zone> Zones => Data.Value;

    public static IReadOnlyDictionary<int, Monster> Monsters => Living.Value;

    private static Dictionary<int, Zone> Load()
    {
        try
        {
            var path = Path.Combine(BotHub.DataDir, "alea-zones.json");
            return File.Exists(path) ? JsonSerializer.Deserialize<Zone[]>(File.ReadAllText(path), new JsonSerializerOptions { PropertyNameCaseInsensitive = true })?.ToDictionary(z => z.Sub) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return [];
        }
    }

    private static readonly Lazy<object[][]> Named = new(LoadFoes);

    /// <summary>Every monster by name, bosses and dungeon guards too: [name, kind, kind…] (one name may have several versions).</summary>
    public static object[][] Foes => Named.Value;

    private static object[][] LoadFoes()
    {
        try
        {
            using var traits = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "monster-traits.json")));
            return [.. traits.RootElement.EnumerateObject().Select(t => (Id: int.TryParse(t.Name, out var id) ? id : 0, Name: t.Value.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty))
                .Where(t => t.Id > 0 && t.Name.Length > 0).GroupBy(t => t.Name).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (object[])[g.Key, .. g.Select(t => (object)t.Id)])];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return [];
        }
    }

    private static Dictionary<int, Monster> LoadMonsters()
    {
        var subs = Zones.Values.SelectMany(z => z.Monsters.Select(m => (Id: m, z.Sub))).GroupBy(m => m.Id).ToDictionary(g => g.Key, g => g.Select(m => m.Sub).ToArray());
        var found = new Dictionary<int, Monster>();
        try
        {
            using var traits = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "monster-traits.json")));
            foreach (var (id, where) in subs)
            {
                if (traits.RootElement.TryGetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture), out var one) && one.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } called)
                {
                    found[id] = new Monster(id, called, one.TryGetProperty("level", out var level) && level.TryGetInt32(out var l) ? l : 0, where);
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
        }

        return found;
    }
}
