using System.Text.Json;

namespace A2B.Relay;

/// <summary>One finished fight, as data/history.&lt;name&gt;.jsonl keeps it. Active is the time since the fight before it, in seconds; Why, the reason the bot left it.</summary>
internal sealed record FightRecord(DateTime At, bool Won, bool Died, bool Boss, int Rounds, long Ms, long Xp, long Kamas, int Active, long Map, Dictionary<int, long> Drops, string Group, string? Why = null);

/// <summary>The fights of one character over the last thirty days, and the totals the interface shows.</summary>
internal sealed class History
{
    /// <summary>A longer wait between two fights is a break, not playing time.</summary>
    private const int LongestWait = 180;
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly DateTime RelayStart = DateTime.Now;

    private readonly object _gate = new();
    private readonly List<FightRecord> _fights = [];
    private string? _path;

    public void Load(string path)
    {
        lock (_gate)
        {
            if (_path == path)
            {
                return;
            }

            _path = path;
            _fights.Clear();
            if (!File.Exists(path))
            {
                return;
            }

            try
            {
                var lines = File.ReadAllLines(path);
                foreach (var line in lines)
                {
                    try
                    {
                        if (JsonSerializer.Deserialize<FightRecord>(line, Json) is { } fight && fight.At > DateTime.Now.AddDays(-30))
                        {
                            _fights.Add(fight with { Drops = fight.Drops ?? [], Group = fight.Group ?? string.Empty });
                        }
                    }
                    catch (JsonException)
                    {
                        // A line cut short when the relay was stopped.
                    }
                }

                if (lines.Length > _fights.Count + 500)
                {
                    File.WriteAllLines(path, _fights.Select(f => JsonSerializer.Serialize(f, Json)));
                }
            }
            catch (IOException)
            {
            }
        }
    }

    /// <summary>The bosses' fights of the last thirty days.</summary>
    public List<FightRecord> BossFights()
    {
        lock (_gate)
        {
            return [.. _fights.Where(f => f.Boss)];
        }
    }

    public void Add(FightRecord fight)
    {
        lock (_gate)
        {
            var wait = _fights.Count == 0 ? double.MaxValue : (fight.At - _fights[^1].At).TotalSeconds;
            fight = fight with { Active = (int)(wait is >= 0 and <= LongestWait ? wait : Math.Min(LongestWait, fight.Ms / 1000)) };
            _fights.Add(fight);
            if (_path is null)
            {
                return;
            }

            try
            {
                File.AppendAllText(_path, JsonSerializer.Serialize(fight, Json) + Environment.NewLine);
            }
            catch (IOException)
            {
            }
        }
    }

    private static DateTime StartOf(string period) => period switch
    {
        "today" => DateTime.Today,
        "week" => DateTime.Today.AddDays(-6),
        "month" => DateTime.Today.AddDays(-29),
        _ => RelayStart,
    };

    private List<FightRecord> Since(DateTime start)
    {
        lock (_gate)
        {
            return _fights.Where(f => f.At >= start).ToList();
        }
    }

    /// <summary>How many of an item the fights brought since a moment (kept on disk: a restart or a trip to the bank changes nothing).</summary>
    public long DroppedSince(int gid, DateTime since)
    {
        lock (_gate)
        {
            return _fights.Where(f => f.At >= since && f.Drops.ContainsKey(gid)).Sum(f => f.Drops[gid]);
        }
    }

    /// <summary>What the last fights of the session brought, the newest first, one entry per item.</summary>
    public object RecentDrops(int count)
    {
        var seen = new Dictionary<int, long>();
        foreach (var fight in Since(RelayStart).AsEnumerable().Reverse())
        {
            foreach (var (gid, quantity) in fight.Drops)
            {
                if (seen.Count >= count && !seen.ContainsKey(gid))
                {
                    continue;
                }

                seen[gid] = seen.GetValueOrDefault(gid) + quantity;
            }

            if (seen.Count >= count)
            {
                break;
            }
        }

        return seen.Select(d => new { gid = d.Key, name = ItemBook.Name(d.Key), icon = ItemBook.Of(d.Key).Icon, quantity = d.Value, rare = ItemBook.IsDofus(d.Key) || ItemBook.Of(d.Key).Type.StartsWith("Clef", StringComparison.Ordinal) }).ToList();
    }

    public object Totals(string period)
    {
        var all = Since(StartOf(period));
        return Totals(all);
    }

    private static object Totals(List<FightRecord> all)
    {
        var won = all.Where(f => f.Won).ToList();
        return new
        {
            fights = all.Count,
            wins = won.Count,
            losses = all.Count - won.Count,
            deaths = all.Count(f => f.Died),
            bosses = won.Count(f => f.Boss),
            oneTurn = won.Count(f => f.Rounds <= 1),
            xp = all.Sum(f => f.Xp),
            kamas = all.Sum(f => f.Kamas),
            active = all.Sum(f => (long)f.Active),
            averageMs = all.Count == 0 ? 0 : all.Sum(f => f.Ms) / all.Count,
        };
    }

    /// <summary>The totals, the curve (by hour for a day or a session, by day beyond), the drops and the last fights.</summary>
    public string Report(string period)
    {
        var start = StartOf(period);
        var all = Since(start);
        var byDay = period is "week" or "month";
        var first = byDay ? start : period == "today" || all.Count == 0 ? DateTime.Today.AddHours(Math.Max(0, DateTime.Now.Hour - 11)) : Hour(all[0].At);
        if (!byDay && (DateTime.Now - first).TotalHours > 24)
        {
            first = Hour(DateTime.Now.AddHours(-23));
        }

        var buckets = new List<object>();
        for (var at = first; at <= DateTime.Now; at = byDay ? at.AddDays(1) : at.AddHours(1))
        {
            var end = byDay ? at.AddDays(1) : at.AddHours(1);
            var inside = all.Where(f => f.At >= at && f.At < end).ToList();
            buckets.Add(new { label = byDay ? at.ToString("dd/MM", System.Globalization.CultureInfo.InvariantCulture) : at.Hour + " h", fights = inside.Count, xp = inside.Sum(f => f.Xp), kamas = inside.Sum(f => f.Kamas) });
        }

        var drops = all.SelectMany(f => f.Drops).GroupBy(d => d.Key).Select(g => new { gid = g.Key, name = ItemBook.Name(g.Key), type = ItemBook.Of(g.Key).Type, icon = ItemBook.Of(g.Key).Icon, quantity = g.Sum(d => d.Value) }).OrderByDescending(d => d.quantity).ThenBy(d => d.name).Take(200);
        var last = all.TakeLast(60).Reverse().Select(f => new { at = f.At.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture), won = f.Won, died = f.Died, boss = f.Boss, rounds = f.Rounds, ms = f.Ms, xp = f.Xp, kamas = f.Kamas, map = BotHub.MapName(f.Map), group = f.Group, drops = f.Drops.Values.Sum() });
        return JsonSerializer.Serialize(new { totals = Totals(all), buckets, drops, last }, Json);
    }

    private static DateTime Hour(DateTime at) => at.Date.AddHours(at.Hour);
}

/// <summary>What each item is (data/alea-items.json, written by tools/GearData/items.py).</summary>
internal static class ItemBook
{
    private static readonly Lazy<Dictionary<int, (string Name, string Type, int Category, int Level, int Weight, int Icon)>> Items = new(Load);

    public static string Name(int gid) => Items.Value.TryGetValue(gid, out var item) ? item.Name : $"Objet {gid}";

    /// <summary>The items of the game's own "Dofus" type.</summary>
    public static bool IsDofus(int gid) => Of(gid).Type == "Dofus";

    public static IEnumerable<int> AllDofus() => Items.Value.Where(i => i.Value.Type == "Dofus").Select(i => i.Key);

    public static (string Name, string Type, int Category, int Level, int Weight, int Icon) Of(int gid) => Items.Value.TryGetValue(gid, out var item) ? item : ($"Objet {gid}", string.Empty, -1, 0, 0, 0);

    private static Dictionary<int, (string, string, int, int, int, int)> Load()
    {
        var all = new Dictionary<int, (string, string, int, int, int, int)>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-items.json")));
            var types = document.RootElement.GetProperty("types").EnumerateObject().ToDictionary(t => t.Name, t => (Name: t.Value[0].GetString() ?? string.Empty, Category: t.Value[1].GetInt32()));
            foreach (var item in document.RootElement.GetProperty("items").EnumerateObject())
            {
                var type = types.GetValueOrDefault(item.Value[1].GetRawText());
                all[int.Parse(item.Name, System.Globalization.CultureInfo.InvariantCulture)] = (item.Value[0].GetString() ?? string.Empty, type.Name ?? string.Empty, type.Category, item.Value[2].GetInt32(), item.Value[3].GetInt32(), item.Value[4].GetInt32());
            }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Console.WriteLine($"item names not loaded: {e.Message}");
        }

        return all;
    }
}

/// <summary>One Dofus a character dropped.</summary>
internal sealed record DofusDrop(DateTime At, string Character, int Gid, long Quantity, long Map, bool Boss);

/// <summary>Every Dofus dropped, by any character, kept for good in data/dofus-drops.jsonl.</summary>
internal static class DofusLog
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();
    private static List<DofusDrop>? _drops;

    private static string FilePath => Path.Combine(BotHub.DataDir, "dofus-drops.jsonl");

    private static List<DofusDrop> Drops()
    {
        if (_drops is not null)
        {
            return _drops;
        }

        var all = new List<DofusDrop>();
        if (File.Exists(FilePath))
        {
            foreach (var line in File.ReadAllLines(FilePath))
            {
                try
                {
                    if (JsonSerializer.Deserialize<DofusDrop>(line, Json) is { } drop)
                    {
                        all.Add(drop);
                    }
                }
                catch (JsonException)
                {
                }
            }
        }

        return _drops = all;
    }

    public static void Add(DofusDrop drop)
    {
        lock (Gate)
        {
            try
            {
                Drops().Add(drop);
                File.AppendAllText(FilePath, JsonSerializer.Serialize(drop, Json) + Environment.NewLine);
            }
            catch (IOException e)
            {
                Console.WriteLine($"dofus drop not written: {e.Message}");
            }
        }
    }

    /// <summary>The whole collection: for each Dofus of the game, how many were dropped and how many the connected characters hold; then every drop.</summary>
    public static string Report()
    {
        List<DofusDrop> drops;
        lock (Gate)
        {
            drops = [.. Drops()];
        }

        var held = BotHub.Slots.Values.SelectMany(s => s.Bag).Where(i => ItemBook.IsDofus(i.Gid)).GroupBy(i => i.Gid).ToDictionary(g => g.Key, g => g.Sum(i => i.Quantity));
        var dropped = drops.GroupBy(d => d.Gid).ToDictionary(g => g.Key, g => g.Sum(d => d.Quantity));
        var items = ItemBook.AllDofus().Select(gid => new { gid, name = ItemBook.Name(gid), icon = ItemBook.Of(gid).Icon, held = held.GetValueOrDefault(gid), dropped = dropped.GetValueOrDefault(gid) }).OrderBy(i => i.gid);
        var last = drops.AsEnumerable().Reverse().Take(300).Select(d => new { at = d.At, character = d.Character, gid = d.Gid, name = ItemBook.Name(d.Gid), icon = ItemBook.Of(d.Gid).Icon, quantity = d.Quantity, map = BotHub.MapName(d.Map), boss = d.Boss });
        return JsonSerializer.Serialize(new { total = drops.Sum(d => d.Quantity), today = drops.Where(d => d.At >= DateTime.Today).Sum(d => d.Quantity), items, last }, Json);
    }
}
