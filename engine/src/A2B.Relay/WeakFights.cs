using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace A2B.Relay;

/// <summary>
/// The fights the bot loses: every character's history (data/history.*.jsonl) put together, boss by boss (or group by group without a boss), with
/// the last results, so that one sees what is still not handled and what was fixed. A fight two characters did together counts once.
/// </summary>
internal static partial class WeakFights
{
    private const int CacheSeconds = 20, LastResults = 10, MostShown = 80;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();
    private static string _report = string.Empty;
    private static DateTime _madeAt;

    [GeneratedRegex(@"^\d+ ")]
    private static partial Regex Count();

    private static string SincePath => Path.Combine(BotHub.DataDir, "weak-since.txt");

    /// <summary>Starts the report again from now, or shows every fight again. The history itself is kept: the statistics read it too.</summary>
    public static void Reset(bool fromNow)
    {
        lock (Gate)
        {
            if (fromNow)
            {
                File.WriteAllText(SincePath, DateTime.Now.ToString("O"));
            }
            else
            {
                File.Delete(SincePath);
            }

            _report = string.Empty;
        }
    }

    /// <summary>When the player last started the report again, if ever.</summary>
    private static DateTime? ResetAt()
    {
        try
        {
            return File.Exists(SincePath) && DateTime.TryParse(File.ReadAllText(SincePath), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var at) ? at : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static string Report()
    {
        lock (Gate)
        {
            if (_report.Length == 0 || DateTime.UtcNow - _madeAt > TimeSpan.FromSeconds(CacheSeconds))
            {
                var since = ResetAt();
                var fights = ReadAll().Where(f => since is null || f.At > since).ToList();
                var bosses = Bosses();
                var unmanaged = Unmanaged();
                _report = JsonSerializer.Serialize(
                    new
                    {
                        since,
                        today = Since(DateTime.Today),
                        yesterday = Since(DateTime.Today.AddDays(-1)),
                        week = Since(DateTime.Today.AddDays(-6)),
                        month = Since(DateTime.Today.AddDays(-29)),
                    },
                    Json);
                _madeAt = DateTime.UtcNow;

                object Since(DateTime start) => Of(fights.Where(f => f.At >= start).ToList(), bosses, unmanaged);
            }

            return _report;
        }
    }

    private static object Of(List<FightRecord> fights, HashSet<string> bosses, Dictionary<string, string> unmanaged)
    {
        var enemies = new Dictionary<string, (bool Boss, List<FightRecord> Fights)>();
        foreach (var fight in fights)
        {
            var names = fight.Boss ? fight.Group.Split(", ").Select(n => Count().Replace(n, string.Empty)).Where(bosses.Contains).Distinct().ToList() : [];
            foreach (var name in names.Count > 0 ? names : [fight.Group])
            {
                if (name.Length == 0)
                {
                    continue;
                }

                if (!enemies.TryGetValue(name, out var entry))
                {
                    enemies[name] = entry = (names.Count > 0, []);
                }

                entry.Fights.Add(fight);
            }
        }

        var rows = enemies.Where(e => e.Value.Fights.Exists(f => !f.Won)).Select(e =>
        {
            var all = e.Value.Fights;
            var lost = all.Where(f => !f.Won).ToList();
            var why = unmanaged.GetValueOrDefault(e.Key);
            var verdict = why is not null ? "manual" : lost.Count == all.Count ? "never" : !all[^1].Won ? "loses" : "better";
            var rounds = (int)Math.Round(lost.Average(f => f.Rounds));
            var hint = lost[^1].Why ?? (why is not null ? "Pas géré par le bot : " + why
                : rounds <= 2 ? $"Tué très vite, au tour {Math.Max(1, rounds)}"
                : rounds >= 10 ? $"Combat long, {rounds} tours : sans doute protégé"
                : $"Perdu vers le tour {rounds}");
            return new
            {
                name = e.Key,
                boss = e.Value.Boss,
                fights = all.Count,
                losses = lost.Count,
                verdict,
                hint,
                results = string.Concat(all.TakeLast(LastResults).Select(f => f.Won ? 'V' : 'D')),
                lastAt = lost[^1].At,
                lastMap = BotHub.MapName(lost[^1].Map),
                lastGroup = lost[^1].Group,
            };
        }).ToList();

        return new
        {
            fights = fights.Count,
            losses = fights.Count(f => !f.Won),
            bossFights = fights.Count(f => f.Boss),
            bossLosses = fights.Count(f => f.Boss && !f.Won),
            enemies = rows.OrderBy(r => r.verdict == "better").ThenByDescending(r => r.losses).ThenByDescending(r => r.lastAt).Take(MostShown),
        };
    }

    /// <summary>Every character's fights of the last thirty days, the oldest first, those done together counted once.</summary>
    private static List<FightRecord> ReadAll()
    {
        var all = new List<(string Who, FightRecord Fight)>();
        foreach (var path in Directory.GetFiles(BotHub.DataDir, "history.*.jsonl"))
        {
            try
            {
                // The bot may be adding a line at the same time.
                using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                while (reader.ReadLine() is { } line)
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<FightRecord>(line, Json) is { } fight && fight.At >= DateTime.Today.AddDays(-29))
                        {
                            all.Add((path, fight with { Group = fight.Group ?? string.Empty }));
                        }
                    }
                    catch (JsonException)
                    {
                        // A line cut short when the relay was stopped.
                    }
                }
            }
            catch (IOException)
            {
            }
        }

        var fights = new List<FightRecord>();
        var seen = new Dictionary<(long Map, string Group), (FightRecord Fight, HashSet<string> Who)>();
        foreach (var (who, fight) in all.OrderBy(f => f.Fight.At))
        {
            var key = (fight.Map, fight.Group);
            if (seen.TryGetValue(key, out var same) && fight.Won == same.Fight.Won && (fight.At - same.Fight.At).TotalSeconds < 15 && same.Who.Add(who))
            {
                continue;
            }

            seen[key] = (fight, [who]);
            fights.Add(fight);
        }

        return fights;
    }

    private static readonly Lazy<HashSet<string>> BossNames = new(Bosses);

    public static bool IsBoss(string name) => BossNames.Value.Contains(name);

    private static HashSet<string> Bosses()
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-bosses.json")));
            return document.RootElement.GetProperty("names").EnumerateArray().Select(n => n.GetString() ?? string.Empty).ToHashSet();
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException)
        {
            return [];
        }
    }

    /// <summary>The bosses the bot cannot play ("manual" in monster-rules.json), and why.</summary>
    private static Dictionary<string, string> Unmanaged()
    {
        var all = new Dictionary<string, string>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "monster-rules.json")));
            foreach (var rule in document.RootElement.GetProperty("rules").EnumerateArray())
            {
                if (rule.TryGetProperty("manual", out var manual) && manual.ValueKind == JsonValueKind.True)
                {
                    all[rule.GetProperty("name").GetString() ?? string.Empty] = rule.TryGetProperty("why", out var why) ? why.GetString() ?? string.Empty : "mécanique non gérée";
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException)
        {
        }

        return all;
    }
}
