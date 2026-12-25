using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using A2B.Relay;

namespace SpBot.Client;

/// <summary>A spell as the character really has it: its cost and limits with its gear on. <see cref="Level"/> is null for a spell that does no damage.</summary>
internal sealed record Spell(int Id, int Grade, string Name, int Ap, int Min, int Max, bool Boostable, bool Sight, bool Line, bool Diagonal, int PerTurn, int PerTarget, int Rest, SpellLevel? Level)
{
    public int Radius => Level is null ? 0 : Level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies).Select(e => e.Radius).DefaultIfEmpty(0).Max();
}

/// <summary>One of the player's characters: its spells, its characteristics and, for each spell, how its real hits compare with the plain formula.</summary>
internal sealed record Character(long Id, string Name, Spell[] Spells, Dictionary<int, int> Stats, Dictionary<int, double[]> Ratios, int Ap, int Mp);

internal sealed record Attack(int Spell, int Min, int Max, int[] Losses);

/// <summary>A kind of monster. Its attacks are those seen in the recorded fights; <see cref="Seen"/> is false when none was, and they are then a guess.</summary>
internal sealed record Kind(int Id, string Name, string Style, int Mp, Attack[] Attacks, int Hits, int[] Resists, bool Seen);

internal sealed record Start(long Id, int Kind, int Cell, int Life);

/// <summary>A recorded fight, as it began.</summary>
internal sealed record Scene(string Key, string Name, string Text, bool Boss, long Map, Start[] Monsters, Dictionary<long, (int Cell, int Life)> Mine, int Range);

/// <summary>
/// The real situations the bot met, read from its own data (engine/data, never written to): maps, spells, measured damage, monsters and
/// recorded fights. The pictures of the window are SpBot's own.
/// </summary>
internal static partial class World
{
    public const int Cells = 560;
    public const long Leader = 26030, Mate = 14794;
    private static readonly int[] NoResist = [0, 0, 0, 0, 0];

    private static Dictionary<int, Kind> _kinds = [];

    public static Character[] Team { get; private set; } = [];

    public static Scene[] Scenes { get; private set; } = [];

    public static MapStore Maps { get; } = new();

    public static Kind KindOf(int id) => _kinds.TryGetValue(id, out var kind) ? kind : new(id, "Monstre " + id, "melee", 4, [new(0, 1, 1, [200])], 1, NoResist, false);

    /// <summary>The engine's data folder: given, or the nearest one above the program.</summary>
    /// <summary>The engine's data folder in use.</summary>
    public static string? Folder { get; private set; }

    public static string? Source(string? given)
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); given is null && folder is not null; folder = folder.Parent)
        {
            var data = Path.Combine(folder.FullName, "engine", "data");
            given = File.Exists(Path.Combine(data, "alea-spells.json")) ? data : null;
        }

        return Folder = given;
    }

    /// <summary>Copies what the bot reads to play into the client's own folder, fresh at each start: what it learns here never goes back.</summary>
    public static void Copy(string source, string data)
    {
        // The maps already drawn stay: they are the same at each start.
        foreach (var old in Directory.CreateDirectory(data).EnumerateFileSystemInfos().Where(f => f.Name != "map-pictures"))
        {
            if (old is DirectoryInfo folder)
            {
                folder.Delete(true);
            }
            else
            {
                old.Delete();
            }
        }

        foreach (var file in Directory.GetFiles(source, "*.json"))
        {
            var name = Path.GetFileName(file);
            if (!name.StartsWith("bot-settings", StringComparison.Ordinal) && !name.StartsWith("companions", StringComparison.Ordinal) && !name.StartsWith("zia-", StringComparison.Ordinal))
            {
                File.Copy(file, Path.Combine(data, name), true);
            }
        }
    }

    /// <summary>The spells that teleport their caster (engine/data/alea-leaps.json).</summary>
    public static Dictionary<int, Dictionary<string, JsonElement>> Leaps { get; private set; } = [];

    public static void Load(string source, string data)
    {
        var book = SpellBook.Load(Path.Combine(data, "alea-spells.json"));
        var names = Json<Dictionary<string, string>>(data, "alea-spell-names.json");
        var own = Json<Dictionary<string, Dictionary<string, JsonElement>>>(data, "alea-self-spells.json");
        if (Environment.GetEnvironmentVariable("SPBOT_ESSAI_SAUT") == "0")
        {
            // Without the teleports, to compare: neither here nor for the bot, which reads the same copy.
            File.Delete(Path.Combine(data, "alea-leaps.json"));
        }

        Leaps = File.Exists(Path.Combine(data, "alea-leaps.json")) ? Json<Dictionary<string, Dictionary<string, JsonElement>>>(data, "alea-leaps.json").ToDictionary(s => int.Parse(s.Key, CultureInfo.InvariantCulture), s => s.Value) : [];
        var resists = new Dictionary<int, Dictionary<string, int>>();
        Team = [Read(Leader, "Deixa", 16, 8), Read(Mate, "Deix", 17, 10)];

        Character Read(long id, string name, int ap, int mp)
        {
            var spells = new Dictionary<int, Spell>();
            foreach (var line in Lines(source, $"spells.{name}.txt"))
            {
                if (SpellLine().Match(line) is not { Success: true } m)
                {
                    continue;
                }

                int N(string group) => m.Groups[group].Success ? int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture) : 0;
                var level = book.Find(N("id"), N("grade"));
                spells[N("id")] = new(N("id"), N("grade"), m.Groups["name"].Value, N("ap"), N("min"), N("max"), m.Groups["plus"].Success, !line.Contains("no-los", StringComparison.Ordinal),
                    line.Contains(" line", StringComparison.Ordinal), level?.InDiagonal == true && line.Contains(" line", StringComparison.Ordinal), N("turn"), N("target"), N("rest"), level);
            }

            // The others (boosts, summons...): known to the bot, cast here without their effect.
            foreach (var line in Lines(source, $"spells-effects.{name}.txt"))
            {
                if (OtherLine().Match(line) is not { Success: true } m || spells.ContainsKey(int.Parse(m.Groups["id"].Value, CultureInfo.InvariantCulture)))
                {
                    continue;
                }

                var (spell, grade) = (int.Parse(m.Groups["id"].Value, CultureInfo.InvariantCulture), int.Parse(m.Groups["grade"].Value, CultureInfo.InvariantCulture));
                var max = own.TryGetValue(m.Groups["id"].Value, out var grades) && grades.TryGetValue(m.Groups["grade"].Value, out var g) && g.TryGetProperty("range", out var r) ? r.GetInt32() : 63;
                spells[spell] = new(spell, grade, m.Groups["name"].Value, int.Parse(m.Groups["ap"].Value, CultureInfo.InvariantCulture), 0, max, true, false, false, false, 0, 0, 0, null);
            }

            // The weapon (spell 0) is in every list the server sends; the lantern in the characters' own.
            spells.TryAdd(0, new(0, 1, "Coup d'arme", 4, 1, 1, false, true, false, false, 1, 0, 0, null));
            spells.TryAdd(17295, new(17295, 1, "Lanterne des Spiritueurs", 2, 0, 1, false, false, false, false, 1, 0, 0, null));

            // The teleports are held to the game's own limits.
            foreach (var spell in spells.Values.ToList())
            {
                if (Leaps.TryGetValue(spell.Id, out var leaps) && leaps.TryGetValue(spell.Grade.ToString(CultureInfo.InvariantCulture), out var leap))
                {
                    int L(string key) => leap.GetProperty(key).GetInt32();
                    bool B(string key) => leap.GetProperty(key).GetBoolean();
                    spells[spell.Id] = spell with { Ap = L("ap"), Min = L("min"), Max = L("max"), Boostable = B("boost"), Sight = B("los"), Line = B("line"), Diagonal = B("diag"), PerTurn = L("turn"), Rest = L("rest") };
                }
            }

            var stats = new Dictionary<int, List<int>> { [10] = [], [13] = [], [14] = [], [15] = [], [25] = [] };
            var ratios = new Dictionary<int, List<double>>();
            foreach (var line in Tail(Path.Combine(source, $"damage-samples.{name}.jsonl"), 4_000_000))
            {
                try
                {
                    using var parsed = JsonDocument.Parse(line);
                    var x = parsed.RootElement;
                    double D(string key) => x.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : 0;
                    var kind = (int)D("kind");
                    if (x.TryGetProperty("resists", out var list) && list.GetArrayLength() == 5)
                    {
                        var seen = resists.TryGetValue(kind, out var known) ? known : resists[kind] = [];
                        var key = string.Join(',', list.EnumerateArray().Select(v => (int)v.GetDouble()));
                        seen[key] = seen.GetValueOrDefault(key) + 1;
                    }

                    foreach (var (stat, key) in new[] { (10, "str"), (13, "chance"), (14, "agi"), (15, "intel"), (25, "power") })
                    {
                        stats[stat].Add((int)D(key));
                    }

                    if (!x.TryGetProperty("crit", out var crit) || crit.ValueKind == JsonValueKind.True || D("resist") >= 90 || book.Find((int)D("spell"), (int)D("grade")) is not { } level)
                    {
                        continue;
                    }

                    var plain = Plain(level, s => s switch { 10 => (int)D("str"), 13 => (int)D("chance"), 14 => (int)D("agi"), 15 => (int)D("intel"), _ => (int)D("power") }, _ => 0);
                    if (plain > 0)
                    {
                        var all = ratios.TryGetValue((int)D("spell"), out var some) ? some : ratios[(int)D("spell")] = [];
                        all.Add(D("real") / plain / (1 - (D("resist") / 100)) / Math.Max(0.2, 1 - (0.1 * D("fromCenter"))));
                    }
                }
                catch (JsonException)
                {
                }
            }

            int Middle(List<int> all) => all.Count == 0 ? 0 : all.TakeLast(400).Order().ElementAt(Math.Min(all.Count, 400) / 2);
            return new(id, name, [.. spells.Values.OrderBy(s => s.Level is null).ThenBy(s => ratios.TryGetValue(s.Id, out var used) ? -used.Count : 0)], stats.ToDictionary(s => s.Key, s => Middle(s.Value)),
                ratios.ToDictionary(r => r.Key, r => r.Value.TakeLast(600).ToArray()), ap, mp);
        }

        var fights = new[] { "fight-records.Deixa.jsonl.old", "fight-records.Deixa.jsonl" }.SelectMany(f => Lines(source, f)).Select(Record).OfType<Fight>().ToList();
        ReadKinds(data, fights, resists);
        ReadScenes(data, fights);
        _ = names;
    }

    /// <summary>What a spell does by the game's formula, before what is measured on the character's real hits. Resistances in %: earth, water, air, fire, neutral.</summary>
    public static double Plain(SpellLevel level, Func<int, int> stat, Func<int, int> resist)
    {
        double sum = 0, either = 0;
        foreach (var effect in level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies))
        {
            var element = effect.Element == 5 ? Best(stat) : effect.Element;
            var hit = (effect.Max <= 0 ? effect.Min : (effect.Min + effect.Max) / 2.0) * (100 + stat(element switch { 2 => 15, 3 => 13, 4 => 14, _ => 10 }) + stat(25)) / 100;
            hit *= Math.Max(0, 1 - (resist(element) / 100.0));
            (sum, either) = effect.TargetMask.Contains('*') ? (sum, Math.Max(either, hit)) : (sum + hit, either);
        }

        return sum > 0 ? sum : either;
    }

    public static int Best(Func<int, int> stat) => new[] { (1, 10), (2, 15), (3, 13), (4, 14) }.MaxBy(e => stat(e.Item2)).Item1;

    /// <summary>Where an element stands in a list of resistances.</summary>
    public static int Slot(int element) => element switch { 1 => 0, 3 => 1, 4 => 2, 2 => 3, _ => 4 };

    // ---- the recorded fights ----

    private sealed record Fight(DateTime At, long Map, bool Boss, bool Won, string Why, Dictionary<long, int> Kinds, string[][] Events);

    private static Fight? Record(string line)
    {
        try
        {
            using var parsed = JsonDocument.Parse(line);
            var x = parsed.RootElement;
            return new(x.GetProperty("at").GetDateTime(), x.GetProperty("map").GetInt64(), x.TryGetProperty("boss", out var boss) && boss.ValueKind == JsonValueKind.True, x.TryGetProperty("won", out var won) && won.ValueKind == JsonValueKind.True,
                x.TryGetProperty("why", out var why) ? why.GetString() ?? string.Empty : string.Empty, x.GetProperty("kinds").EnumerateObject().ToDictionary(k => long.Parse(k.Name, CultureInfo.InvariantCulture), k => k.Value.GetInt32()),
                [.. x.GetProperty("events").EnumerateArray().Select(e => (e.GetString() ?? string.Empty).Split(' '))]);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }

    private static int After(string[] e, string word) => Array.IndexOf(e, word) is var at and >= 0 && at + 1 < e.Length && int.TryParse(e[at + 1], out var n) ? n : -1;

    private static void ReadKinds(string data, List<Fight> fights, Dictionary<int, Dictionary<string, int>> resists)
    {
        var traits = Json<Dictionary<string, JsonElement>>(data, "monster-traits.json");
        var seen = new Dictionary<(int Kind, int Spell), (int Min, int Max, List<int> Losses)>();
        var turns = new Dictionary<int, (int Turns, int Hits)>();
        foreach (var fight in fights)
        {
            var last = new Dictionary<long, (int Spell, int Far)>();
            foreach (var e in fight.Events.Where(e => e.Length > 4))
            {
                if (e[1] == "turn" && long.TryParse(e[2], out var who) && fight.Kinds.TryGetValue(who, out var kind))
                {
                    turns[kind] = (turns.GetValueOrDefault(kind).Turns + 1, turns.GetValueOrDefault(kind).Hits);
                }
                else if (e[1] == "cast" && long.TryParse(e[2], out who) && (e[4].StartsWith("15107/", StringComparison.Ordinal) || e[4].StartsWith("6314/", StringComparison.Ordinal)))
                {
                    // A character's own blow given back is no attack.
                    last.Remove(who);
                }
                else if (e[1] == "cast" && long.TryParse(e[2], out who) && who < 0 && e.Length > 6 && After(e, "cell") is var to and >= 0 && After(e, "from") is var from and >= 0 && e[6] is "26030" or "14794")
                {
                    last[who] = (int.Parse(e[4].Split('/')[0], CultureInfo.InvariantCulture), Far(After(e, "cell"), After(e, "from")));
                }
                else if (e[1] == "hurt" && e[2] is "26030" or "14794" && long.TryParse(e[4], out who) && last.TryGetValue(who, out var cast) && fight.Kinds.TryGetValue(who, out kind) && After(e, "life") + After(e, "shield") is var loss and > 0)
                {
                    var known = seen.TryGetValue((kind, cast.Spell), out var a) ? a : (Min: cast.Far, Max: cast.Far, Losses: []);
                    known.Losses.Add(loss);
                    seen[(kind, cast.Spell)] = (Math.Min(known.Min, cast.Far), Math.Max(known.Max, cast.Far), known.Losses);
                    turns[kind] = (turns.GetValueOrDefault(kind).Turns, turns.GetValueOrDefault(kind).Hits + 1);
                }
            }
        }

        foreach (var (id, t) in traits)
        {
            var kind = int.Parse(id, CultureInfo.InvariantCulture);
            int N(string key, int otherwise) => t.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : otherwise;
            var flags = t.TryGetProperty("flags", out var list) ? list.EnumerateArray().Select(f => f.GetString()).ToHashSet() : [];
            var boss = t.TryGetProperty("boss", out var b) && b.ValueKind == JsonValueKind.True;
            var reach = Math.Max(1, N("reach", 1));
            var attacks = seen.Where(s => s.Key.Kind == kind).Select(s => new Attack(s.Key.Spell, Math.Min(1, s.Value.Min), Math.Max(1, s.Value.Max), [.. s.Value.Losses])).ToArray();
            var rate = turns.GetValueOrDefault(kind);
            var level = N("level", 100);
            var guess = new Attack(0, 1, reach, [level + 40, level + 80, level + 120]);
            var style = kind is >= 2815 and <= 2818 ? "totem" + kind : kind == Moon.Shade ? "shade" : boss ? "boss" : flags.Contains("heals") ? "heal" : reach > 2 ? "range" : "melee";
            _kinds[kind] = new(kind, t.GetProperty("name").GetString() ?? id, style, N("mp", 4), kind is >= 2815 and <= 2818 or Moon.Shade or Gourlo.Barrel or Turning.Disciple || Turning.Fleas.Contains(kind) ? [] : attacks.Length > 0 ? attacks : [guess],
                attacks.Length > 0 && rate.Turns > 0 ? Math.Clamp((int)Math.Round((double)rate.Hits / rate.Turns), 1, 4) : boss ? 2 : 1,
                Moon.Resists(kind) ?? (resists.TryGetValue(kind, out var known) ? [.. known.MaxBy(k => k.Value).Key.Split(',').Select(v => int.Parse(v, CultureInfo.InvariantCulture))] : NoResist), attacks.Length > 0);
        }
    }

    private static void ReadScenes(string data, List<Fight> fights)
    {
        // The bosses with a mechanic of their own are offered only once it is played here (Moon's and Gourlo's are): without it their fight would say nothing.
        var special = Json<Dictionary<string, JsonElement>>(data, "monster-rules.json")["rules"].EnumerateArray()
            .Where(r => r.TryGetProperty("actions", out _) || r.TryGetProperty("vulnerableWhen", out _) || r.TryGetProperty("manual", out _) || r.TryGetProperty("killFirst", out _))
            .SelectMany(r => r.GetProperty("ids").EnumerateArray().Select(i => i.GetInt32())).ToHashSet();
        special.Remove(Moon.Boss);
        special.Remove(Gourlo.Boss);
        special.ExceptWith(Turning.Bosses);
        special.ExceptWith(Opening.Bosses);
        var scenes = new List<Scene>();
        var met = new HashSet<string>();
        foreach (var fight in fights.OrderByDescending(f => f.At))
        {
            var life = new Dictionary<long, int>();
            var lost = new Dictionary<long, int>();
            var cells = new Dictionary<long, int>();
            var summoned = new HashSet<long>();
            var (begun, range) = (false, 0);
            foreach (var e in fight.Events.Where(e => e.Length > 2))
            {
                if (e[1] == "turn" && long.TryParse(e[2], out var who))
                {
                    begun = true;
                    life.TryAdd(who, After(e, "life") + lost.GetValueOrDefault(who));
                    cells.TryAdd(who, After(e, "at"));
                }
                else if (e[1] == "hurt" && long.TryParse(e[2], out who))
                {
                    lost[who] = lost.GetValueOrDefault(who) + Math.Max(0, After(e, "life"));
                }
                else if (e[1] == "dead" && long.TryParse(e[2], out who))
                {
                    life.TryAdd(who, lost.GetValueOrDefault(who));
                }
                else if (e[1] == "cast" && long.TryParse(e[2], out who) && After(e, "from") is var from and >= 0)
                {
                    cells.TryAdd(who, from);
                    if (begun && who < 0 && !life.ContainsKey(who) && !lost.ContainsKey(who) && !Turning.Bosses.Contains(fight.Kinds.GetValueOrDefault(who)) && !Opening.Bosses.Contains(fight.Kinds.GetValueOrDefault(who)) && !e[4].StartsWith("32767", StringComparison.Ordinal))
                    {
                        summoned.Add(who);
                    }

                    var id = e[4].Split('/')[0];
                    if (who == Leader && Team[0].Spells.FirstOrDefault(s => s.Id.ToString(CultureInfo.InvariantCulture) == id) is { Level: not null, Boostable: true } spell)
                    {
                        range = Math.Max(range, Math.Min(8, Far(After(e, "cell"), from) - spell.Max));
                    }
                }
            }

            // A boss that never played, its killers dead before: its life is a guess.
            foreach (var (who, kind) in fight.Kinds.Where(k => Turning.Guess(k.Value) > 0))
            {
                life.TryAdd(who, Turning.Guess(kind));
            }

            // Klime's monsters died in round 1 (6600 each, by the hits recorded), and his team-mate then was a mule Deix has to stand for.
            if (fight.Kinds.ContainsValue(Klime.Boss))
            {
                foreach (var (who, _) in fight.Kinds)
                {
                    life.TryAdd(who, 6600);
                }

                if (!cells.ContainsKey(Mate) && cells.Keys.FirstOrDefault(k => k > 0 && k != Leader) is > 0 and var mule)
                {
                    (cells[Mate], life[Mate]) = (cells[mule], life.GetValueOrDefault(mule, 55));
                }
            }

            // The records of L'Éternel Conflit lost their middle: its first life read there may be the one it had left. Croqueleur never played.
            foreach (var (who, kind) in fight.Kinds.Where(k => k.Value is Opening.Conflict or Opening.Croqueleur))
            {
                life[who] = kind == Opening.Conflict ? 40300 : 15500;
                foreach (var one in Team)
                {
                    life.TryAdd(one.Id, 6000);
                }
            }

            // Nobody ever played against Tal Kasha: lives guessed, for her and for those with her.
            if (fight.Kinds.ContainsValue(Opening.Kasha))
            {
                foreach (var (who, kind) in fight.Kinds)
                {
                    life[who] = kind == Opening.Kasha ? 35000 : 10000;
                }

                // The fight was left before Deix' first turn: it starts near Deixa.
                if (cells.GetValueOrDefault(Leader, -1) is >= 0 and var near && Maps.Walkable(fight.Map, true) is { } ground)
                {
                    cells.Remove(Mate);
                    cells[Mate] = Enumerable.Range(0, Cells).Where(c => ground[c] && !cells.ContainsValue(c)).OrderBy(c => Math.Abs(Far(c, near) - 2)).First();
                }

                foreach (var one in Team)
                {
                    life[one.Id] = Math.Max(6000, life.GetValueOrDefault(one.Id));
                }
            }

            var monsters = fight.Kinds.Where(k => k.Value is not (>= 2815 and <= 2818) and not Moon.Shade and not Gourlo.Barrel && !Turning.Brought(k.Value) && !Opening.Brought(k.Value) && !summoned.Contains(k.Key) && cells.GetValueOrDefault(k.Key, -1) >= 0 && life.GetValueOrDefault(k.Key) > 0)
                .OrderByDescending(k => k.Key).Select(k => new Start(k.Key, k.Value, cells[k.Key], life[k.Key])).ToArray();
            var label = string.Join(", ", monsters.OrderByDescending(m => KindOf(m.Kind).Style == "boss").Select(m => KindOf(m.Kind).Name).Distinct());
            if (monsters.Length is 0 or > 8 || monsters.Length < Math.Min(fight.Kinds.Count, 1) || monsters.Any(m => special.Contains(m.Kind)) || monsters.Select(m => m.Cell).Distinct().Count() < monsters.Length
                || !cells.ContainsKey(Leader) || Maps.Walkable(fight.Map, true) is not { } floor || monsters.Any(m => !floor[m.Cell]) || !met.Add(label))
            {
                continue;
            }

            var mine = new Dictionary<long, (int, int)>();
            foreach (var one in Team.Where(t => life.GetValueOrDefault(t.Id) > 0 && cells.GetValueOrDefault(t.Id, -1) is >= 0 and var c && floor[c] && monsters.All(m => m.Cell != c)))
            {
                mine[one.Id] = (cells[one.Id], life[one.Id]);
            }

            if (!mine.ContainsKey(Leader))
            {
                continue;
            }

            var moon = monsters.Any(m => m.Kind == Moon.Boss);
            var guessed = monsters.Where(m => !KindOf(m.Kind).Seen).Select(m => KindOf(m.Kind).Name).Distinct().ToList();
            scenes.Add(new($"c{scenes.Count}", label, $"Combat du {fight.At:dd/MM à HH:mm}{(fight.Won ? ", gagné" : fight.Why.Length > 0 ? ". " + Regex.Replace(fight.Why, @" \(attend « [^»]*»\)", string.Empty) : string.Empty)}." + (moon ? " Totems et glyphes de Moon reproduits." : monsters.Any(m => m.Kind == Gourlo.Boss) ? " Tonneaux de Gourlo reproduits." : string.Empty)
                + (guessed.Count > 0 ? $" Attaques estimées pour : {string.Join(", ", guessed)}." : string.Empty), monsters.Any(m => KindOf(m.Kind).Style == "boss"), fight.Map, monsters, mine, range));
        }

        // The bosses whose rules are in Turning.cs: the two fights of each with the fewest other monsters.
        var turning = Turning.Bosses.SelectMany(b => scenes.Where(s => s.Monsters.Any(m => m.Kind == b)).OrderBy(s => s.Monsters.Length).Take(2)).Distinct().ToList();
        var opening = Opening.Bosses.SelectMany(b => scenes.Where(s => s.Monsters.Any(m => m.Kind == b) && (b != Opening.Grolloum || s.Monsters.Length > 1) && (b != Klime.Boss || s.Monsters.Length is 3 or 4)).OrderBy(s => s.Monsters.Length).Take(2)).Distinct().Except(turning).ToList();
        scenes.RemoveAll(s => s.Monsters.Any(m => Turning.Bosses.Contains(m.Kind) || Opening.Bosses.Contains(m.Kind)));
        var bosses = scenes.Where(s => s.Monsters.Any(m => m.Kind == Moon.Boss)).Take(4).Concat(scenes.Where(s => s.Monsters.Any(m => m.Kind == Gourlo.Boss) && s.Monsters.All(m => m.Kind != Moon.Boss)).Take(4))
            .Concat(scenes.Where(s => s.Boss && s.Monsters.All(m => m.Kind is not (Moon.Boss or Gourlo.Boss))).Take(12));
        Scenes = [.. bosses.Concat(scenes.Where(s => !s.Boss).Take(8)).Concat(turning).Concat(opening).Select((s, i) => s with { Key = "c" + i })];
    }

    // ---- files ----

    [GeneratedRegex(@"^(?<id>\d+) (?<name>.+) g(?<grade>\d+) AP(?<ap>\d+) range (?<min>\d+)-(?<max>\d+)(?<plus>\+)? (?:(?<turn>\d+)/turn|unlimited)(?: (?<target>\d+)/target)?(?: every (?<rest>\d+) turns)?")]
    private static partial Regex SpellLine();

    [GeneratedRegex(@"^(?<id>\d+) (?<name>.+) g(?<grade>\d+) \[[^\]]*\] AP(?<ap>\d+)")]
    private static partial Regex OtherLine();

    private static T Json<T>(string folder, string file) => JsonSerializer.Deserialize<T>(File.ReadAllText(Path.Combine(folder, file)))!;

    /// <summary>The lines of a file the relay may be writing to.</summary>
    private static string[] Lines(string folder, string file) => Tail(Path.Combine(folder, file), long.MaxValue);

    private static string[] Tail(string path, long most)
    {
        if (!File.Exists(path))
        {
            return [];
        }

        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        stream.Seek(Math.Max(0, stream.Length - most), SeekOrigin.Begin);
        using var reader = new StreamReader(stream);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))];
    }

    // ---- the grid ----

    public static (int X, int Y) Point(int cell) => ((cell % 14) + (((cell / 14) + 1) / 2), (cell % 14) - (cell / 14 / 2));

    public static int CellAt(int x, int y)
    {
        var row = x - y;
        var col = x - ((row + 1) / 2);
        return row is >= 0 and < 40 && col is >= 0 and < 14 ? (row * 14) + col : -1;
    }

    public static int Far(int a, int b)
    {
        var ((ax, ay), (bx, by)) = (Point(a), Point(b));
        return Math.Abs(ax - bx) + Math.Abs(ay - by);
    }

    /// <summary>
    /// Whether nothing stands between two cells. Written here on its own, from the segment between the two centres: the bot's rule is
    /// checked against it, not copied from it.
    /// </summary>
    public static bool Sees(int from, int to, Func<int, bool> closed)
    {
        var ((ax, ay), (bx, by)) = (Point(from), Point(to));
        var (dx, dy) = (bx - ax, by - ay);
        for (var x = Math.Min(ax, bx); x <= Math.Max(ax, bx); x++)
        {
            for (var y = Math.Min(ay, by); y <= Math.Max(ay, by); y++)
            {
                // The square is crossed when its corners are strictly on both sides of the line.
                if ((x, y) != (ax, ay) && (x, y) != (bx, by) && Math.Abs(2 * ((dx * (y - ay)) - (dy * (x - ax)))) < Math.Abs(dx) + Math.Abs(dy) && CellAt(x, y) is >= 0 and var cell && closed(cell))
                {
                    return false;
                }
            }
        }

        return true;
    }
}
