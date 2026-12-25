using System.Text.Json;

namespace A2B.Relay;

internal static partial class BotHub
{
    /// <summary>A dungeon the bot does not manage yet: why, what was left standing, how many times, since when it was last seen and by whom.</summary>
    public sealed record Unhandled(int Id, string Name, string Why, string Foes, int Times, DateTime Last, string Who);

    private static readonly object _unhandledLock = new();
    private static readonly JsonSerializerOptions _unhandledJson = new(JsonSerializerDefaults.Web) { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private static Dictionary<int, Unhandled>? _unhandled;

    private static Dictionary<int, Unhandled> LoadUnhandled(string path)
    {
        if (_unhandled is null)
        {
            try
            {
                _unhandled = File.Exists(path) ? (JsonSerializer.Deserialize<List<Unhandled>>(File.ReadAllText(path), _unhandledJson) ?? []).ToDictionary(u => u.Id) : [];
            }
            catch (Exception e) when (e is JsonException or IOException or ArgumentException)
            {
                _unhandled = [];
            }
        }

        return _unhandled;
    }

    private static void SaveUnhandled(string path)
    {
        try
        {
            File.WriteAllText(path, JsonSerializer.Serialize(_unhandled!.Values.OrderByDescending(u => u.Last), _unhandledJson));
        }
        catch (IOException)
        {
            // Read by somebody just now: written at the next change.
        }
    }

    /// <summary>One more time a dungeon was not managed. "once": only told the first time (known by the rules, nothing happened). True when written.</summary>
    public static bool NoteUnhandled(string path, int dungeon, string why, string foes, string who, bool once)
    {
        lock (_unhandledLock)
        {
            var all = LoadUnhandled(path);
            var known = all.GetValueOrDefault(dungeon);
            if (once && known is not null)
            {
                return false;
            }

            all[dungeon] = new Unhandled(dungeon, DungeonName(dungeon), why, foes.Length > 0 ? foes : known?.Foes ?? string.Empty, (known?.Times ?? 0) + (once ? 0 : 1), DateTime.UtcNow, who);
            SaveUnhandled(path);
            return true;
        }
    }

    public static void ForgetUnhandled(string path, int dungeon)
    {
        lock (_unhandledLock)
        {
            if (LoadUnhandled(path).Remove(dungeon))
            {
                SaveUnhandled(path);
            }
        }
    }

    /// <summary>The dungeons not managed yet, the latest first, for the app.</summary>
    public static IReadOnlyList<Unhandled> UnhandledDungeons()
    {
        lock (_unhandledLock)
        {
            return [.. LoadUnhandled(Path.Combine(DataDir, "unhandled-dungeons.json")).Values.OrderByDescending(u => u.Last).Take(40)];
        }
    }
}
