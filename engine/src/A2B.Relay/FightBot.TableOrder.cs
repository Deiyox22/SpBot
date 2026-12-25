using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The order of the Table's dungeons: only some of them are asked for (10 out of 27 at rank 3), so the surest ones come first. A boss this
/// character beats, then one that nothing protects, then one whose protection the bot knows how to take off, then one whose protection has
/// to fall by itself, then one it has no rule for, and at the end those that beat it more often than not. (24 December: rank 3 began with
/// the Goulet du Rasboul, 200 % resistances and no rule, and lost it.)
/// </summary>
internal sealed partial class FightBot
{
    private const int CareUnhandled = 4, CareLost = 5;
    private static Dictionary<int, int>? _dungeonCare;

    /// <summary>data/alea-dungeon-care.json (engine/tools/AleaData/dungeon_care.py).</summary>
    private static Dictionary<int, int> DungeonCare()
    {
        if (_dungeonCare is { } known)
        {
            return known;
        }

        var all = new Dictionary<int, int>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-dungeon-care.json")));
            foreach (var one in document.RootElement.GetProperty("care").EnumerateObject())
            {
                all[int.Parse(one.Name, CultureInfo.InvariantCulture)] = one.Value.GetString() switch { "none" => 1, "handled" => 2, "unhandled" => CareUnhandled, _ => 3 };
            }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or FormatException)
        {
            // Without the file, the game's order.
        }

        return _dungeonCare = all;
    }

    /// <summary>The surest dungeons first; the game's order between two alike.</summary>
    private List<TableDungeon> InOrder(List<TableDungeon> dungeons)
    {
        var results = new Dictionary<int, (int Won, int Lost)>();
        foreach (var fight in slot.History.BossFights())
        {
            if (BotHub.DungeonOf(fight.Map) is { } dungeon)
            {
                var (won, lost) = results.GetValueOrDefault(dungeon);
                results[dungeon] = fight.Won ? (won + 1, lost) : (won, lost + 1);
            }
        }

        _tableCare.Clear();
        foreach (var dungeon in dungeons)
        {
            var (won, lost) = results.GetValueOrDefault(dungeon.Id);
            _tableCare[dungeon.Id] = won > lost ? 0 : lost > won ? CareLost : DungeonCare().GetValueOrDefault(dungeon.Id, 3);
        }

        return [.. dungeons.OrderBy(d => _tableCare[d.Id])];
    }

    private readonly Dictionary<int, int> _tableCare = [];

    /// <summary>Why a dungeon still to do waits at the end of the list.</summary>
    private string WhyLater(int dungeon) => _tableCare.GetValueOrDefault(dungeon) switch
    {
        CareUnhandled => "Boss protégé que le bot gère mal : en dernier",
        CareLost => "Boss déjà perdu : en dernier",
        _ => string.Empty,
    };
}
