using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The names of the characteristics and the icons and texts of the spells (data/&lt;game&gt;/alea-sheet.json, written by
/// tools/ZiaData/sheet.py): for the character sheet and the spells the site shows.
/// </summary>
internal static class SheetBook
{
    internal sealed record Characteristic(string Name, int Category, int Order);

    private static readonly Lazy<(Dictionary<int, Characteristic> Chars, Dictionary<int, (int Icon, string Text)> Spells)> Data = new(Load);

    public static Characteristic? Of(int id) => Data.Value.Chars.GetValueOrDefault(id);

    public static (int Icon, string Text) Spell(int id) => Data.Value.Spells.GetValueOrDefault(id);

    private static (Dictionary<int, Characteristic>, Dictionary<int, (int, string)>) Load()
    {
        var chars = new Dictionary<int, Characteristic>();
        var spells = new Dictionary<int, (int, string)>();
        try
        {
            var path = Path.Combine(BotHub.DataDir, "alea-sheet.json");
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var c in document.RootElement.GetProperty("characteristics").EnumerateObject())
                {
                    chars[int.Parse(c.Name, System.Globalization.CultureInfo.InvariantCulture)] = new(c.Value[0].GetString() ?? string.Empty, c.Value[1].GetInt32(), c.Value[2].GetInt32());
                }

                foreach (var s in document.RootElement.GetProperty("spells").EnumerateObject())
                {
                    spells[int.Parse(s.Name, System.Globalization.CultureInfo.InvariantCulture)] = (s.Value[0].GetInt32(), s.Value[1].GetString() ?? string.Empty);
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or FormatException or InvalidOperationException or KeyNotFoundException)
        {
            Console.WriteLine($"sheet: alea-sheet.json not read ({e.Message})");
        }

        return (chars, spells);
    }
}
