using System.Text.Json;

namespace A2B.Relay;

/// <summary>What the bot shows the interface (status, recent log) and what the interface sets (mode, keys wanted, pause).</summary>
internal static partial class BotHub
{
    /// <summary>An item followed: its id, from when it is counted, the quantity wanted (0: no goal).</summary>
    public sealed record TrackedItem(int Gid, DateTime Since, long Goal);

    /// <summary>The settings the interface edits while the bot runs.</summary>
    public sealed class SettingsData
    {
        public string Mode { get; set; } = (Environment.GetEnvironmentVariable("A2B_MODE") ?? "auto").ToLowerInvariant();

        public int KeyGid { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("A2B_KEY"), out var k) ? k : 15093;

        public int KeysWanted { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("A2B_KEYS"), out var w) ? w : 10;

        public int DungeonId { get; set; } = int.TryParse(Environment.GetEnvironmentVariable("A2B_DUNGEON"), out var d) ? d : 75;

        public bool Paused { get; set; }

        /// <summary>A mule only follows the fights its group starts: it says it is ready and passes its turn, and never hunts.</summary>
        public bool Mule { get; set; }

        /// <summary>The character of another account this one follows everywhere (its name; empty: nobody). With Mule, it passes its turns.</summary>
        public string Follow { get; set; } = string.Empty;

        /// <summary>The bot starts by itself when the character enters the game.</summary>
        public bool AutoStart { get; set; }

        /// <summary>The character of the account brought back as companion when it is missing (0: the last one played with, -1: none).</summary>
        public long CompanionId { get; set; }

        /// <summary>A companion makes its Nouvelle Main by itself at this level, with the choices of the last one. 0: never, until the player asks for it (it starts again at level 1).</summary>
        public int NewHandLevel { get; set; }

        /// <summary>The same for the character played as the main one. Apart from NewHandLevel, which many files hold at 200 since it was the companion's default: no main character starts again at level 1 unasked.</summary>
        public int SelfHandLevel { get; set; }

        /// <summary>Keep the fight's challenges the bot knows how to (Statue, Premier, Pusillanime…).</summary>
        public bool Challenges { get; set; } = true;

        /// <summary>Zia servers, against a boss: cast Capture d'âmes, and summon the Coffre Animé, when the character knows them (FightBot.BossSpells.cs).</summary>
        public bool BossCapture { get; set; } = true;

        public bool BossChest { get; set; } = true;

        /// <summary>Zia servers: the characteristic the points of each level go to (0: the one already raised, or that of the best spell; -1: none; else its number).</summary>
        public int RaiseStat { get; set; }

        /// <summary>Zia: the most of its life the bot accepts to lose in a fight before attacking a group (percent; 0 = no check).</summary>
        public int Risk { get; set; } = 60;

        /// <summary>The "farm" mode: the zone (sub-area) to farm, 0 for the one where the character stands, and the monsters wanted in a group (none: all).</summary>
        public int FarmZone { get; set; }

        public List<int> FarmMonsters { get; set; } = [];

        /// <summary>The "farm" mode: a piece of gear to get (0: none). The monsters that drop it are farmed until it is in the bag.</summary>
        public int FarmGear { get; set; }

        /// <summary>The "farm" mode: a set (panoplie) to get then wear (0: none). The monsters that drop its missing pieces are farmed; once all are in the bag it is put on.</summary>
        public int FarmSet { get; set; }

        /// <summary>The monsters a goal (piece or set) added to <see cref="FarmMonsters"/>: only these are taken out again, the player's own choice and zone stay.</summary>
        public List<int> FarmAdded { get; set; } = [];

        /// <summary>Puts the monsters of a goal in the farm list, next to those the player chose; null or empty takes the goal's out again.</summary>
        public void SetFarmGoal(IReadOnlyCollection<int>? monsters)
        {
            var goal = monsters ?? [];
            var gone = FarmAdded.Where(m => !goal.Contains(m)).ToHashSet();
            var mine = FarmMonsters.Where(m => !gone.Contains(m)).ToList();
            FarmAdded = [.. FarmAdded.Where(goal.Contains).Concat(goal.Where(m => !mine.Contains(m)))];
            FarmMonsters = [.. mine.Concat(goal.Where(m => !mine.Contains(m)))];
        }

        /// <summary>Stop once the fight under way is over, then forget it.</summary>
        public bool StopAfterFight { get; set; }

        /// <summary>Stop once the dungeon under way is over (its boss fought, the character out), then forget it.</summary>
        public bool StopAfterDungeon { get; set; }

        /// <summary>Stop after so many fights, minutes, defeats in a row, or at this share of the bag's weight (0: never).</summary>
        public int StopFights { get; set; }

        public int StopMinutes { get; set; }

        public int StopLosses { get; set; }

        public int StopPods { get; set; }

        /// <summary>Zia: between fights the character rests until it has this share of its life (0: never rests). RetroZia gives
        /// half its life back after a won fight, then 2 points a second: at 80 % by default, every fight was followed by five minutes of rest (22 Dec).</summary>
        public int RestLife { get; set; } = 45;

        /// <summary>In a fight, the heals come before the attacks under this share of the life (0: never).</summary>
        public int HealLife { get; set; } = 45;

        /// <summary>The style of fight (FightBot.Style.cs), each from 0 to 100, 50 changing nothing: the risk taken, finishing monsters off
        /// rather than spreading the damage, healing the team sooner. The distance to keep: 0 for the bot's own choice.</summary>
        public int FightRisk { get; set; } = 50;

        public int FightFinish { get; set; } = 50;

        public int FightSupport { get; set; } = 50;

        public int FightRange { get; set; }

        /// <summary>The kinds of monsters to hit before the others, and after them.</summary>
        public List<int> FightFirst { get; set; } = [];

        public List<int> FightLast { get; set; } = [];

        /// <summary>Put the resources and consumables in the bank at this share of the bag's weight (0: never).</summary>
        public int BankPods { get; set; } = 90;

        /// <summary>Alea: buy the dungeon's key at the auction house when none is left, at this price per key at most, within this budget a day.</summary>
        public bool BuyKeys { get; set; }

        public int KeyPriceMax { get; set; } = 15000;

        public int KeyBudget { get; set; } = 300000;

        /// <summary>What was spent on keys on <see cref="KeySpentDay"/> (yyyy-MM-dd).</summary>
        public long KeySpent { get; set; }

        public string KeySpentDay { get; set; } = string.Empty;

        /// <summary>Why the bot last stopped by itself: still shown after the relay restarts, until the player starts it again.</summary>
        public string LastStop { get; set; } = string.Empty;

        /// <summary>Also put in the bank the gear not worn, except what the auto-equip uses.</summary>
        public bool BankGear { get; set; } = true;

        /// <summary>In a fight, a pause like a player's before each action (on by default), of about this many milliseconds.</summary>
        public bool HumanPace { get; set; } = true;

        public int PaceMs { get; set; } = 600;

        /// <summary>The "route" mode: the dungeons to play once each, in this order, and the one under way.</summary>
        public List<int> Route { get; set; } = [];

        public int RouteStep { get; set; }

        /// <summary>Once the route is over: "stop", "loop" (play it again), "farm" or "auto" (switch to that mode).</summary>
        public string RouteThen { get; set; } = "stop";

        /// <summary>The Tourment tier the "dungeon", "auto" and "route" modes enter their dungeons at (0: a normal run, 1 to 5), and the push level at tier 5.</summary>
        public int Tourment { get; set; }

        public int TourmentPush { get; set; }

        /// <summary>The "dreams" mode (Songes Infinis): the profile started (reve1 … cauchemar3), the depth at which a run is given up (0: to its end),
        /// the runs to make (0: endless), buying at the Fontaine, mystery rooms preferred to combats, and a stop when a defeat ends the run.</summary>
        public string DreamProfile { get; set; } = "reve1";

        public int DreamDepth { get; set; }

        public int DreamRuns { get; set; }

        public bool DreamBuy { get; set; } = true;

        /// <summary>The Fontaine's upgrades (by name) the bot must never buy; every other one, and any new one, may be bought.</summary>
        public List<string> DreamSkip { get; set; } = [];

        public bool DreamMystery { get; set; }

        public bool DreamStopOnDefeat { get; set; } = true;

        /// <summary>The "arena" mode: the pile of soul stones to use (its uid), 0 for every pile of dungeon guardians.</summary>
        public long ArenaStone { get; set; }

        /// <summary>The "harvest" mode: the gathering jobs whose resources it gathers (28 Paysan, 36 Pêcheur, 2 Bûcheron, 24 Mineur, 26 Alchimiste).</summary>
        public List<int> HarvestJobs { get; set; } = [28, 36];

        public int HarvestItem { get; set; }

        /// <summary>The resources chosen one by one (any job): when some are, only they are gathered, and the zone and the round are planned for them.</summary>
        public List<int> HarvestItems { get; set; } = [];

        /// <summary>The harvest mode's own route, drawn on the resource map (/harvest): the maps to go round, in this order. Empty: the bot plans its own.</summary>
        public List<long> HarvestRoute { get; set; } = [];

        /// <summary>The items the player follows (Butin on the site): counted from the moment chosen, with a goal (0: none).</summary>
        public List<TrackedItem> Track { get; set; } = [];

        public void CopyFrom(SettingsData other)
        {
            Track = [.. other.Track ?? []];
            HarvestJobs = [.. other.HarvestJobs];
            HarvestItem = other.HarvestItem;
            HarvestItems = [.. other.HarvestItems ?? []];
            HarvestRoute = [.. other.HarvestRoute ?? []];
            (Route, RouteStep, RouteThen) = ([.. other.Route], other.RouteStep, other.RouteThen);
            (Tourment, TourmentPush) = (other.Tourment, other.TourmentPush);
            (DreamProfile, DreamDepth, DreamRuns, DreamBuy, DreamMystery, DreamStopOnDefeat) = (other.DreamProfile ?? "reve1", other.DreamDepth, other.DreamRuns, other.DreamBuy, other.DreamMystery, other.DreamStopOnDefeat);
            DreamSkip = [.. other.DreamSkip ?? []];
            ArenaStone = other.ArenaStone;
            (HumanPace, PaceMs) = (other.HumanPace, other.PaceMs);
            (Mode, KeyGid, KeysWanted, DungeonId, Mule, AutoStart, NewHandLevel, SelfHandLevel) = (other.Mode, other.KeyGid, other.KeysWanted, other.DungeonId, other.Mule, other.AutoStart, other.NewHandLevel, other.SelfHandLevel);
            Follow = other.Follow ?? string.Empty;
            CompanionId = other.CompanionId;
            Challenges = other.Challenges;
            HealLife = other.HealLife;
            (BossCapture, BossChest) = (other.BossCapture, other.BossChest);
            (FightRisk, FightFinish, FightSupport, FightRange) = (other.FightRisk, other.FightFinish, other.FightSupport, other.FightRange);
            (FightFirst, FightLast) = ([.. other.FightFirst ?? []], [.. other.FightLast ?? []]);
            RaiseStat = other.RaiseStat;
            Risk = other.Risk;
            (FarmZone, FarmMonsters, FarmGear, FarmSet, FarmAdded) = (other.FarmZone, [.. other.FarmMonsters ?? []], other.FarmGear, other.FarmSet, [.. other.FarmAdded ?? []]);
            (StopFights, StopMinutes, StopLosses, StopPods, BankPods, BankGear) = (other.StopFights, other.StopMinutes, other.StopLosses, other.StopPods, other.BankPods, other.BankGear);
            (BuyKeys, KeyPriceMax, KeyBudget, KeySpent, KeySpentDay) = (other.BuyKeys, other.KeyPriceMax, other.KeyBudget, other.KeySpent, other.KeySpentDay ?? string.Empty);
            LastStop = other.LastStop ?? string.Empty;
        }

        public SettingsData Clone() => new() { Mode = Mode, KeyGid = KeyGid, KeysWanted = KeysWanted, DungeonId = DungeonId, Paused = true };
    }

    /// <summary>A pile of soul stones of dungeon guardians in the bag, and the monsters in them (empty when not known).</summary>
    public sealed record Stone(long Uid, long Quantity, string Souls);

    /// <summary>A character of the account connected.</summary>
    public sealed record AccountCharacter(long Id, string Name, int Level);

    /// <summary>What the player wants of one spell: whether the AI may use it, the most casts a turn (0 keeps the game's own limit), and whether it is preferred (1) or kept for last (-1).</summary>
    public sealed record SpellRule(bool Enabled = true, int MaxPerTurn = 0, int Ap = 0, int Wish = 0);

    /// <summary>One spell the character knows and the AI can use, as the combat page lists it.</summary>
    public sealed record SpellInfo(int Id, string Name, int Grade, int Ap, int MinRange, int Range, int GameMaxPerTurn, bool Line, bool Los);

    /// <summary>One key item of the inventory.</summary>
    public sealed record KeyStock(int Gid, string Name, long Quantity);

    /// <summary>What the bot knows, as the interface displays it.</summary>
    public sealed record Snapshot
    {
        public bool Connected { get; init; }

        public long Map { get; init; }

        public int Level { get; init; }

        public string MapName { get; init; } = string.Empty;

        public string DungeonName { get; init; } = string.Empty;

        public int Cell { get; init; } = -1;

        public bool InFight { get; init; }

        public int Monsters { get; init; }

        public int Groups { get; init; }

        public int Fights { get; init; }

        public int Runs { get; init; }

        public bool Looping { get; init; }

        public string KeyName { get; init; } = string.Empty;

        public long KeysHeld { get; init; }

        public long KeysGained { get; init; }

        public IReadOnlyList<KeyStock> Keys { get; init; } = [];

        public long Life { get; init; }

        public long LifeMax { get; init; }

        public long Ap { get; init; }

        public long Mp { get; init; }

        public long Kamas { get; init; }

        /// <summary>Progress in the current level, 0 to 100.</summary>
        public double XpPercent { get; init; }

        public long XpLeft { get; init; }

        public long Pods { get; init; }

        public long PodsMax { get; init; }

        public long Wisdom { get; init; }

        public long Prospecting { get; init; }
    }

    /// <summary>One pile of the inventory; position 63 is the bag.</summary>
    public sealed record BagItem(long Uid, int Gid, long Quantity, int Position);

    /// <summary>The gear and the level the auto-equip would choose from.</summary>
    public sealed record GearSnapshot(IReadOnlyList<GearItem> Items, int Level, IReadOnlySet<long> Refused);

    /// <summary>Someone on the map or in the fight.</summary>
    /// <summary>One on the map; <paramref name="Pic"/> is its picture of the creature mode (<see cref="WebAssets.Creature"/>), 0 for none; <paramref name="Crea"/> the creature it is in that mode (<see cref="Creatures"/>).</summary>
    /// <summary>Whether the character knows the two spells kept for the bosses, and the empty soul stones of its bag.</summary>
    public sealed record BossSpellsKnown(bool Capture, bool Chest, long Stones);

    public sealed record Actor(string Kind, string Name, int Cell, long Life, long LifeMax, int Pic = 0, int Crea = 0);

    /// <summary>One step of the bot's plan, in French: "done", "now" or "next".</summary>
    public sealed record PlanStep(string Text, string Detail, string State);

    /// <summary>A kind of group the character has lost against.</summary>
    public sealed record GroupOutcome(string Names, int Wins, int Losses, bool Avoided);

    /// <summary>The folder holding the game's names (alea-names.json, alea-keys.json).</summary>
    public static string DataDir { get; set; } = "data";

    /// <summary>The release this bot comes from (engine\version.txt, written by the package), or "" when unknown.</summary>
    public static string Version => _version ??= ReadVersion();

    private static string? _version;

    private static string ReadVersion()
    {
        try
        {
            // Beside the ui folder (engine\\ui): a Zia data folder is one deeper (data\\zia).
            var file = Path.Combine(UiDir, "..", "version.txt");
            return File.Exists(file) ? File.ReadAllText(file).Trim() : string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }

    /// <summary>The folder of the pages and patch notes, the same for every game (<see cref="DataDir"/> is the game's own).</summary>
    public static string UiDir { get; set; } = Path.Combine("data", "..", "ui");

    private static JsonDocument? _names;

    private static JsonDocument? Names()
    {
        if (_names is null)
        {
            var path = Path.Combine(DataDir, "alea-names.json");
            _names = File.Exists(path) ? JsonDocument.Parse(File.ReadAllText(path)) : null;
        }

        return _names;
    }

    /// <summary>The map's area and coordinates, e.g. "Dents de Pierre [-5,-54]".</summary>
    public static string MapName(long map)
    {
        if (Names()?.RootElement.GetProperty("maps").TryGetProperty(map.ToString(System.Globalization.CultureInfo.InvariantCulture), out var m) == true)
        {
            var a = m.EnumerateArray().ToArray();
            return a[1].GetInt32() == 0 && a[2].GetInt32() == 0 ? a[0].GetString() ?? string.Empty : $"{a[0].GetString()} [{a[1].GetInt32()},{a[2].GetInt32()}]";
        }

        return map == 0 ? string.Empty : $"Map {map}";
    }

    /// <summary>The dungeon a map is a room of, or null.</summary>
    public static int? DungeonOf(long map)
    {
        if (Names()?.RootElement.GetProperty("dungeons") is not { } all)
        {
            return null;
        }

        foreach (var dungeon in all.EnumerateObject())
        {
            foreach (var room in dungeon.Value.GetProperty("maps").EnumerateArray())
            {
                if (room.GetInt64() == map)
                {
                    return int.Parse(dungeon.Name, System.Globalization.CultureInfo.InvariantCulture);
                }
            }
        }

        return null;
    }

    /// <summary>Whether a map is a room of a dungeon (the farm must not walk out of a dungeon room looking for monsters).</summary>
    public static bool HasRoom(int dungeon, long map) =>
        Names()?.RootElement.GetProperty("dungeons").TryGetProperty(dungeon.ToString(System.Globalization.CultureInfo.InvariantCulture), out var known) == true
            && known.GetProperty("maps").EnumerateArray().Any(room => room.GetInt64() == map);

    public static bool IsDungeonMap(long map)
    {
        if (Names()?.RootElement.GetProperty("dungeons") is not { } all)
        {
            return false;
        }

        foreach (var dungeon in all.EnumerateObject())
        {
            foreach (var room in dungeon.Value.GetProperty("maps").EnumerateArray())
            {
                if (room.GetInt64() == map)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static Dictionary<string, string>? _spellNames;

    /// <summary>The French name of a spell, or "Sort N".</summary>
    public static string SpellName(int id)
    {
        if (_spellNames is null)
        {
            var path = Path.Combine(DataDir, "alea-spell-names.json");
            _spellNames = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [] : [];
        }

        return _spellNames.TryGetValue(id.ToString(System.Globalization.CultureInfo.InvariantCulture), out var name) ? name : $"Sort {id}";
    }

    public static string DungeonName(int id) =>
        Names()?.RootElement.GetProperty("dungeons").TryGetProperty(id.ToString(System.Globalization.CultureInfo.InvariantCulture), out var d) == true ? d.GetProperty("name").GetString() ?? string.Empty : $"Donjon {id}";

    // The dungeons whose key is not named after them (the others are found by name).
    private static readonly Dictionary<int, int> KeyByHand = new() { [4] = 7924, [148] = 7924, [39] = 8971, [49] = 9254, [151] = 9254, [55] = 11175, [56] = 11176, [62] = 8329, [96] = 17785 };

    private static Dictionary<int, int>? _keyOf;

    private static Dictionary<string, string> Keys()
    {
        var keysPath = Path.Combine(DataDir, "alea-keys.json");
        return File.Exists(keysPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(keysPath)) ?? [] : [];
    }

    private static string Plain(string text) =>
        string.Concat(text.Normalize(System.Text.NormalizationForm.FormD).Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.NonSpacingMark))
            .ToLowerInvariant().Replace('’', (char)39);

    /// <summary>Every connected character, as the choice of a leader sees it.</summary>
    public static IReadOnlyCollection<SquadPlan.Choice> Choices() => [.. Slots.Values.Select(s => new SquadPlan.Choice(s.Name, s.Settings.Follow, s.IsCompanion))];

    /// <summary>The key that opens a dungeon, 0 when the game's data names none.</summary>
    public static int KeyOf(int dungeon)
    {
        if (_keyOf is null)
        {
            var found = new Dictionary<int, int>(KeyByHand);
            var keys = Keys().Select(k => (Gid: int.Parse(k.Key, System.Globalization.CultureInfo.InvariantCulture), Name: Plain(k.Value))).ToList();
            if (Names()?.RootElement.GetProperty("dungeons") is { } all)
            {
                foreach (var d in all.EnumerateObject())
                {
                    var id = int.Parse(d.Name, System.Globalization.CultureInfo.InvariantCulture);
                    var name = Plain(d.Value.GetProperty("name").GetString() ?? string.Empty);

                    // "Clef de la Grotte de Kanigroula" for the "Grotte de Kanigroula"; a secret key only when there is no other.
                    var key = keys.Where(k => name.Length > 0 && k.Name.Contains(name, StringComparison.Ordinal)).OrderBy(k => k.Name.Contains("secrete", StringComparison.Ordinal)).ThenBy(k => k.Name.Length).FirstOrDefault();
                    if (key.Gid > 0)
                    {
                        found.TryAdd(id, key.Gid);
                    }
                }
            }

            _keyOf = found;
        }

        return _keyOf.GetValueOrDefault(dungeon);
    }

    /// <summary>Every key item and every dungeon with its real name and its key, for the interface's lists.</summary>
    /// <summary>The dungeons whose boss the bot cannot beat by itself (monster-rules.json "skipDungeons"), with why.</summary>
    public static Dictionary<int, string> Unmanaged()
    {
        var all = new Dictionary<int, string>();
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(DataDir, "monster-rules.json")));
            if (document.RootElement.TryGetProperty("skipDungeons", out var skip))
            {
                foreach (var d in skip.EnumerateArray())
                {
                    all[d.GetProperty("id").GetInt32()] = d.GetProperty("why").GetString() ?? string.Empty;
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
        }

        return all;
    }

    public static string CatalogJson()
    {
        var keys = Keys();
        var dungeons = new List<(int Id, string Name, int Level)>();
        if (Names()?.RootElement.GetProperty("dungeons") is { } all)
        {
            foreach (var d in all.EnumerateObject())
            {
                dungeons.Add((int.Parse(d.Name, System.Globalization.CultureInfo.InvariantCulture), d.Value.GetProperty("name").GetString() ?? string.Empty, d.Value.GetProperty("level").GetInt32()));
            }
        }

        return JsonSerializer.Serialize(new { keys = keys.Select(k => new { gid = int.Parse(k.Key, System.Globalization.CultureInfo.InvariantCulture), name = k.Value }).OrderBy(k => k.name), dungeons = dungeons.OrderBy(d => d.Name).Select(d => new { id = d.Id, name = d.Name, level = d.Level, keyGid = KeyOf(d.Id), manual = Unmanaged().GetValueOrDefault(d.Id, string.Empty) }), resources = HarvestBook.Resources.Where(h => h.Name.Length > 0).Select(h => new { item = h.Item, name = h.Name, job = h.Job, jobName = HarvestBook.JobName(h.Job), level = h.Level }).OrderBy(r => r.jobName).ThenBy(r => r.level).ThenBy(r => r.name),
            zones = ZoneBook.Zones.Values.Select(z => new { id = z.Sub, name = z.Name, level = z.Level, monsters = z.Monsters.Where(ZoneBook.Monsters.ContainsKey) }).OrderBy(z => z.level).ThenBy(z => z.name),
            monsters = ZoneBook.Monsters.Values.Select(m => new { id = m.Id, name = m.Name, level = m.Level, zones = m.Subs }).OrderBy(m => m.name).ThenBy(m => m.level),
            foes = ZoneBook.Foes,
            gear = DropBook.Pieces.Values.Where(p => DropBook.MonstersFor(p.Gid).Count > 0 && GearPicker.Shared?.Knows(p.Gid) != false).Select(p => new { gid = p.Gid, name = p.Name, level = p.Level, stats = p.Stats, droppers = DropBook.MonstersFor(p.Gid).Count }).OrderBy(p => p.level).ThenBy(p => p.name), sets = SetBook.Farmable.Select(s => new { id = s.Id, name = s.Name, level = s.Items.Select(g => ItemBook.Of(g).Level).DefaultIfEmpty(0).Max(), pieces = s.Items.Length, drops = SetBook.Droppable(s).Count() }).OrderBy(s => s.level).ThenBy(s => s.name), gearStats = GearPicker.Characteristics }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
    }

    /// <summary>One running bot (one game connection, one character): its settings, its status and its log.</summary>
    public sealed class Slot(string id)
    {
        private readonly object _gate = new();
        private readonly Queue<string> _lines = new();
        private long _lineCount;

        public string Id { get; } = id;

        public string Name { get; set; } = "Personnage";

        /// <summary>A Nouvelle Main is under way, the companion's or this character's own: its bot does nothing else meanwhile.</summary>
        public bool Yielding { get; set; }

        /// <summary>The Blop Royal last chosen in the Clos des Blops (the NPC's reply), for the followers to choose the same.</summary>
        public int Blop { get; set; }

        /// <summary>The dungeon room where an NPC was last spoken to, with the replies given, for the followers to say the same.</summary>
        public (long Map, int[] Replies) Hall { get; set; } = (0, []);

        /// <summary>When a Nouvelle Main became due, this character's or its companion's: the arena opens no new fight for a while, so that it can begin.</summary>
        public DateTime HandWantedAt { get; set; }

        /// <summary>Where this character's Nouvelle Main stands, for the window (empty when none is under way).</summary>
        public string NewHand { get; set; } = string.Empty;

        /// <summary>The gathering jobs' levels ("Paysan 12 · Pêcheur 3"), and the resources gathered since the connection.</summary>
        public string Jobs { get; set; } = string.Empty;

        public int Harvested { get; set; }

        /// <summary>The sub-area the harvest mode works in.</summary>
        public string HarvestZone { get; set; } = string.Empty;

        /// <summary>How many of the chosen resources the bot knows in the harvest zone, from the game's data.</summary>
        public int HarvestKnown { get; set; }

        /// <summary>The harvest round under way (maps in order) and the map it heads for, for the resource map.</summary>
        public long[] HarvestTour { get; set; } = [];

        public long HarvestTarget { get; set; }

        /// <summary>Each gathering job's level, as the server said it.</summary>
        public Dictionary<int, int> JobLevels { get; set; } = [];

        /// <summary>Where the character's Table stands (La Table mode), as the interface shows it.</summary>
        public string Table { get; set; } = string.Empty;

        /// <summary>The same, dungeon by dungeon, for the activity's own screen; null until the server has said, or in another mode.</summary>
        public TableSheet? TableSheet { get; set; }

        /// <summary>The bunch of keys (Trousseau de clefs): empty until the server has said, then active with its time left, or inactive.</summary>
        public string KeyRing { get; set; } = string.Empty;

        /// <summary>Where the route stands (route mode), as the interface shows it.</summary>
        public string Route { get; set; } = string.Empty;

        /// <summary>The Tourment chosen or under way (stake, monsters, best tier done), as the interface shows it.</summary>
        public string Tourment { get; set; } = string.Empty;

        /// <summary>Where the Songes run stands ("dreams" mode), as the interface shows it.</summary>
        public string Dreams { get; set; } = string.Empty;

        /// <summary>The soul stones the "arena" mode can use.</summary>
        public IReadOnlyList<Stone> Stones { get; set; } = [];

        /// <summary>The class (1 to 20), the sex and the Prestige, for the portrait shown in the interface.</summary>
        public int Breed { get; set; }

        public bool Female { get; set; }

        public int Prestige { get; set; }

        public SettingsData Settings { get; } = Defaults.Clone();

        public History History { get; } = new();

        public IReadOnlyList<BagItem> Bag { get; set; } = [];

        public GearSnapshot? Gear { get; set; }

        public IReadOnlyList<Actor> Actors { get; set; } = [];

        /// <summary>The map's floor, one digit a cell: 0 wall, 1 floor, 2 a hole one sees over.</summary>
        public string Floor { get; set; } = string.Empty;

        /// <summary>What the bot does now and why, in French, for the control tower.</summary>
        public string Doing { get; set; } = string.Empty;

        public string Why { get; set; } = string.Empty;

        /// <summary>What a follower does about its leader, as the interface shows it.</summary>
        public string Following { get; set; } = string.Empty;

        /// <summary>What this character's bot tells the others of the relay (see Squad.cs), and how another bot makes it look again.</summary>
        public volatile SquadState Squad = new(0, string.Empty);

        public Action? Wake { get; set; }

        /// <summary>The player started the bot after a stop: its bots look at once (the companion's too).</summary>
        public event Action? Restarted;

        /// <summary>In the fight under way this character gave up, or died: its companion does not stay in it alone for nothing.</summary>
        public volatile bool GaveUpFight;

        public volatile bool DiedInFight;

        /// <summary>The steps of its plan (the turn in a fight), done ones first.</summary>
        public IReadOnlyList<PlanStep> Plan { get; set; } = [];

        /// <summary>The cells of the walk under way, and the cell the next spell aims at (-1: none).</summary>
        public IReadOnlyList<int> Path { get; set; } = [];

        public int Aim { get; set; } = -1;

        public IReadOnlyList<GroupOutcome> LostGroups { get; set; } = [];

        /// <summary>The player wants the bot to forget its defeats: it does so at its next message.</summary>
        public volatile bool ForgetLosses;

        /// <summary>The player wants the bag emptied in the bank now: done as soon as the character is free.</summary>
        public volatile bool BankNow;

        /// <summary>The player wants this fight left: the main character and its companion do so as soon as each may act (FightBot.Leave.cs).</summary>
        public volatile bool LeaveFight;

        /// <summary>Why the bot stopped by itself, empty while it runs or when the player stopped it.</summary>
        public string StopReason { get; private set; } = string.Empty;

        public DateTime PausedAt { get; private set; } = DateTime.MinValue;

        public DateTime RunningSince { get; private set; } = DateTime.Now;

        public int FightsSinceStart { get; set; }

        public int LossesInARow { get; set; }

        public BossSpellsKnown? BossSpells { get; set; }

        public bool IsCompanion { get; set; }

        /// <summary>The characters of this account, read at the connection: any other one may be the companion.</summary>
        public IReadOnlyList<AccountCharacter> Account { get; set; } = [];

        /// <summary>The player has just chosen the companion: the bot goes for it at once, even stopped.</summary>
        public bool CompanionAsked { get; set; }

        /// <summary>Where the return of the companion stands, for the window (empty when nothing is under way).</summary>
        public string CompanionNote { get; set; } = string.Empty;

        private string? _settingsPath;

        /// <summary>Single walks can be asked for from the interface while the bot is stopped (the Zia servers).</summary>
        public bool Orders { get; init; }

        /// <summary>What the player has just asked for there ("step", "top", "bottom", "left", "right"), and how it went.</summary>
        public string Order { get; set; } = string.Empty;

        public string OrderNote { get; set; } = string.Empty;

        public void SetPaused(bool paused, string reason = "")
        {
            var starts = !paused && Settings.Paused;
            if (starts)
            {
                RunningSince = DateTime.Now;
                FightsSinceStart = 0;
                LossesInARow = 0;
            }

            // Paused again while it already stands still: what stopped it stays said.
            if (!paused || reason.Length > 0 || !Settings.Paused)
            {
                StopReason = paused ? reason : string.Empty;
            }

            var tell = Settings.LastStop != StopReason;
            Settings.LastStop = StopReason;
            PausedAt = DateTime.UtcNow;
            Settings.StopAfterFight = false;
            Settings.StopAfterDungeon = false;
            Settings.Paused = paused;
            if (tell)
            {
                SaveSettings();
            }

            if (starts)
            {
                Restarted?.Invoke();
            }
        }

        /// <summary>Reads what the player last chose for this character; true the first time.</summary>
        public bool LoadSettings(string path)
        {
            if (_settingsPath == path)
            {
                return false;
            }

            _settingsPath = path;
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<SettingsData>(File.ReadAllText(path)) is { } saved)
                {
                    Settings.CopyFrom(saved);
                    if (Settings.Paused)
                    {
                        StopReason = Settings.LastStop;
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }

            return true;
        }

        public void SaveSettings()
        {
            if (_settingsPath is null)
            {
                return;
            }

            try
            {
                File.WriteAllText(_settingsPath, JsonSerializer.Serialize(Settings));
            }
            catch (IOException)
            {
            }
        }

        public string MapJson() => JsonSerializer.Serialize(new { map = Current.Map, mapName = Current.MapName, inFight = Current.InFight, floor = Floor, actors = Actors, doing = Doing, why = Why, plan = Plan, path = Path, aim = Aim }, Json);

        public string BagJson() => JsonSerializer.Serialize(Bag.Select(i =>
        {
            var item = ItemBook.Of(i.Gid);
            return new { uid = i.Uid, gid = i.Gid, name = item.Name, type = item.Type, category = item.Category, level = item.Level, weight = item.Weight * i.Quantity, icon = item.Icon, quantity = i.Quantity, position = i.Position };
        }), Json);

        private string _gearKey = string.Empty;
        private string _gearJson = "null";

        /// <summary>The set (panoplie) the player asked to put on, 0 for none: done by the bot out of a fight, then back to 0.</summary>
        public int WearSet { get; set; }

        /// <summary>The character sheet: characteristic id -> base, added, gear, fight, total.</summary>
        public Dictionary<int, long[]> Sheet { get; set; } = [];

        public string SheetJson()
        {
            var sheet = Sheet;
            long Total(int id) => sheet.TryGetValue(id, out var v) ? v[4] : 0;
            var rows = sheet.Select(p => (p.Key, p.Value, Info: SheetBook.Of(p.Key))).Where(r => r.Info is not null && r.Info.Category is >= 2 and <= 5 && (r.Value[4] != 0 || r.Info.Category == 2))
                .OrderBy(r => r.Info!.Category).ThenBy(r => r.Info!.Order)
                .Select(r => new { id = r.Key, name = r.Info!.Name, cat = r.Info.Category, @base = r.Value[0], added = r.Value[1], gear = r.Value[2], fight = r.Value[3], total = r.Value[4] });
            return JsonSerializer.Serialize(new { statsPoints = Total(3), spellsPoints = Total(4), rows }, Json);
        }

        /// <summary>What is worn and what the auto-equip would put on, worked out again only when the gear changed.</summary>
        public string GearJson()
        {
            if (Gear is not { Level: > 0 } gear || GearPicker.Shared is not { } picker)
            {
                return "null";
            }

            var key = gear.Level + " " + gear.Refused.Count + " " + string.Join(' ', gear.Items.Where(i => picker.Knows(i.Gid)).OrderBy(i => i.Uid).Select(i => $"{i.Uid}@{i.Position}"));
            if (key == _gearKey)
            {
                return _gearJson;
            }

            var worn = gear.Items.Where(i => GearPicker.IsGearSlot(i.Position)).ToList();
            var best = picker.Best(gear.Items, gear.Level, gear.Refused);
            object? Show(GearItem? item) => item is null ? null : new { gid = item.Gid, name = ItemBook.Name(item.Gid), icon = ItemBook.Of(item.Gid).Icon, level = ItemBook.Of(item.Gid).Level, wisdom = GearPicker.Sum(item, 124, 156), prospecting = GearPicker.Sum(item, 176, 177) };
            // The sets the character owns pieces of: the most complete first.
            var owned = gear.Items.Select(i => i.Gid).ToHashSet();
            var sets = owned.Select(SetBook.Of).OfType<SetBook.ItemSet>().DistinctBy(s => s.Id).Select(s => new
            {
                id = s.Id,
                name = s.Name,
                owned = s.Items.Count(owned.Contains),
                worn = s.Items.Count(g => worn.Any(i => i.Gid == g)),
                pieces = s.Items.Select(g => new { gid = g, name = ItemBook.Name(g), icon = ItemBook.Of(g).Icon, level = ItemBook.Of(g).Level, have = owned.Contains(g), worn = worn.Any(i => i.Gid == g) }),
            }).OrderByDescending(s => s.owned).ThenBy(s => s.name).ToList();
            _gearJson = JsonSerializer.Serialize(new { wornTotal = Math.Round(picker.Total(worn)), bestTotal = Math.Round(picker.Total(best.Values.ToList())), goal = GearPicker.Goal, slots = GearPicker.Positions.Select(p => new { position = p, worn = Show(worn.FirstOrDefault(i => i.Position == p)), best = Show(best.GetValueOrDefault(p)) }), sets }, Json);
            _gearKey = key;
            return _gearJson;
        }

        /// <summary>The spells the AI may use, by the player's rules; a spell with no rule is used as before.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<int, SpellRule> SpellRules { get; } = new();

        /// <summary>The AP cost this character really pays per spell, learned from the AP it loses when it casts it.</summary>
        public System.Collections.Concurrent.ConcurrentDictionary<int, int> LearnedAp { get; } = new();

        /// <summary>The AP a cast costs this character: the player's own figure, else what it was seen to pay, else the game data's.</summary>
        public int EffectiveAp(int spell, int dataAp) =>
            SpellRules.GetValueOrDefault(spell) is { Ap: > 0 } rule ? rule.Ap : LearnedAp.TryGetValue(spell, out var learned) ? learned : dataAp;

        /// <summary>Whether the character puts on its best wisdom and prospecting gear before each fight.</summary>
        public bool AutoGear { get; private set; }

        /// <summary>What it wore before, by slot, while the auto-equip gear is on it.</summary>
        public Dictionary<int, long>? GearBefore { get; set; }

        private string? _gearPath;

        private sealed record GearFile(bool On, Dictionary<int, long>? Before);

        /// <summary>Reads the character's choice, once; a choice made before its name was known is kept.</summary>
        public void LoadGear(string path)
        {
            if (_gearPath == path)
            {
                return;
            }

            _gearPath = path;
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<GearFile>(File.ReadAllText(path)) is { } saved)
                {
                    AutoGear |= saved.On;
                    GearBefore = saved.Before;
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }
        }

        public void SetAutoGear(bool on)
        {
            AutoGear = on;
            SaveGear();
        }

        public void SaveGear()
        {
            if (_gearPath is null)
            {
                return;
            }

            try
            {
                File.WriteAllText(_gearPath, JsonSerializer.Serialize(new GearFile(AutoGear, GearBefore)));
            }
            catch (IOException)
            {
            }
        }

        /// <summary>The spells the character knows and the AI can use, set when the server lists them.</summary>
        public IReadOnlyList<SpellInfo> KnownSpells { get; set; } = [];

        /// <summary>Where the rules are kept, per character.</summary>
        public string? RulesPath { get; set; }

        public void LoadRules()
        {
            try
            {
                if (CostsPath is not null && File.Exists(CostsPath))
                {
                    foreach (var (key, cost) in JsonSerializer.Deserialize<Dictionary<string, int>>(File.ReadAllText(CostsPath)) ?? [])
                    {
                        if (int.TryParse(key, out var id))
                        {
                            LearnedAp[id] = cost;
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }

            if (RulesPath is null || !File.Exists(RulesPath))
            {
                return;
            }

            try
            {
                foreach (var (key, rule) in JsonSerializer.Deserialize<Dictionary<string, SpellRule>>(File.ReadAllText(RulesPath)) ?? [])
                {
                    if (int.TryParse(key, out var id))
                    {
                        SpellRules[id] = rule;
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }
        }

        private string? CostsPath => RulesPath?.Replace("spell-rules", "spell-ap", StringComparison.Ordinal);

        public void SaveCosts()
        {
            if (CostsPath is null)
            {
                return;
            }

            try
            {
                File.WriteAllText(CostsPath, JsonSerializer.Serialize(LearnedAp.ToDictionary(r => r.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), r => r.Value)));
            }
            catch (IOException)
            {
            }
        }

        public void SaveRules()
        {
            if (RulesPath is null)
            {
                return;
            }

            try
            {
                File.WriteAllText(RulesPath, JsonSerializer.Serialize(SpellRules.ToDictionary(r => r.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), r => r.Value)));
            }
            catch (IOException)
            {
            }
        }

        public string SpellsJson() =>
            JsonSerializer.Serialize(KnownSpells.OrderByDescending(s => s.Ap).ThenBy(s => s.Name).Select(s =>
            {
                var rule = SpellRules.GetValueOrDefault(s.Id) ?? new SpellRule();
                var (icon, text) = SheetBook.Spell(s.Id);
                return new { id = s.Id, name = s.Name, icon = WebAssets.SpellPic(icon), text, grade = s.Grade, ap = EffectiveAp(s.Id, s.Ap), apData = s.Ap, apLearned = LearnedAp.GetValueOrDefault(s.Id), apOverride = rule.Ap, minRange = s.MinRange, range = s.Range, gameMax = s.GameMaxPerTurn, line = s.Line, los = s.Los, enabled = rule.Enabled, max = rule.MaxPerTurn, wish = rule.Wish };
            }), Json);

        public Snapshot Current { get; set; } = new() { Connected = true };

        public void Log(string line)
        {
            lock (_gate)
            {
                _lineCount++;
                _lines.Enqueue($"{DateTime.Now:HH:mm:ss} {line}");
                while (_lines.Count > 2000)
                {
                    _lines.Dequeue();
                }
            }
        }

        /// <summary>The last <paramref name="count"/> lines of the journal.</summary>
        public string[] LastLines(int count)
        {
            lock (_gate)
            {
                return [.. _lines.TakeLast(count)];
            }
        }

        /// <summary>The lines after number <paramref name="since"/>, and the number of the last one.</summary>
        public string LogJson(long since)
        {
            lock (_gate)
            {
                var missing = since > _lineCount ? _lineCount : _lineCount - since;
                return JsonSerializer.Serialize(new { last = _lineCount, lines = _lines.TakeLast((int)Math.Min(missing, _lines.Count)).ToArray() }, Json);
            }
        }

        public string StateJson()
        {
            string[] recent;
            lock (_gate)
            {
                recent = _lines.TakeLast(60).ToArray();
            }

            return JsonSerializer.Serialize(new { id = Id, name = Name, state = Current, settings = Settings, log = recent }, Json);
        }
    }

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The settings a new bot starts with: those last applied from the interface.</summary>
    public static SettingsData Defaults { get; } = new();

    public static System.Collections.Concurrent.ConcurrentDictionary<string, Slot> Slots { get; } = new();

    public static Slot Open(string id, bool orders = false) => Slots[id] = new Slot(id) { Orders = orders };

    public static void Close(string id) => Slots.TryRemove(id, out _);

    /// <summary>A dungeon of the Table: its state is done, now, next, todo, key (none held), lost, refused or manual; Why says more.</summary>
    public sealed record TableStep(int Id, string Name, string State, string Why);

    /// <summary>The Table: the rank aimed at, how many of its dungeons are enough, the Tourment tier the game asks for (0: normal), and its dungeons in the server's order.</summary>
    public sealed record TableSheet(int Rank, int Need, int Tier, bool Ready, IReadOnlyList<TableStep> Steps);

    public static string BotsJson() =>
        JsonSerializer.Serialize(Slots.Values.OrderBy(s => s.Id).Select(s => new
        {
            id = s.Id, name = s.Name, server = ServerProfile.Current.Name, level = s.Current.Level, inFight = s.Current.InFight, paused = s.Settings.Paused, canLeave = !s.IsCompanion, leaving = s.LeaveFight, orders = s.Orders, orderNote = s.OrderNote, mule = s.Settings.Mule, follow = s.Settings.Follow, following = s.Settings.Follow.Length > 0 ? s.Following : string.Empty, autoGear = s.AutoGear,
            companion = s.IsCompanion, stopReason = s.StopReason, runningSince = s.RunningSince, state = s.Current, settings = s.Settings, session = s.History.Totals("session"),
            bossSpells = s.BossSpells is { } bs ? new { capture = bs.Capture, chest = bs.Chest, stones = bs.Stones } : null,
            breed = s.Breed, female = s.Female, prestige = s.Prestige, drops = s.History.RecentDrops(8), tracked = s.Settings.Track.Select(t => new { gid = t.Gid, name = ItemBook.Name(t.Gid), icon = ItemBook.Of(t.Gid).Icon, since = t.Since, goal = t.Goal, won = s.History.DroppedSince(t.Gid, t.Since), held = s.Bag.Where(i => i.Gid == t.Gid).Sum(i => (long)i.Quantity) }), keyIcon = ItemBook.Of(s.Settings.KeyGid).Icon, newHand = s.NewHand, table = s.Table, tableSheet = s.TableSheet, keyRing = s.KeyRing, route = s.Route, tourment = s.Tourment, dreams = s.Dreams, dreamOffers = s.IsCompanion || s.Settings.Mode != "dreams" ? null : FightBot.DreamBook.All, stones = s.Stones, jobs = s.Jobs, harvested = s.Harvested, harvestZone = s.HarvestZone, harvestKnown = s.HarvestKnown, harvestTour = s.HarvestTour.Length,
            partners = s.IsCompanion ? [] : s.Account.Where(c => c.Name != s.Name), partner = s.CompanionNote, modes = ServerProfile.Current.Modes, version = Version,
            unhandled = s.IsCompanion || ServerProfile.Current.Name.Contains("Zia", StringComparison.Ordinal) ? [] : UnhandledDungeons(),
        }), Json);
}
