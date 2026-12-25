using System.Text.Json;

namespace A2B.Relay;

/// <summary>One piece of gear the character owns, with its real rolls (effect, value).</summary>
internal sealed record GearItem(long Uid, int Gid, int Position, IReadOnlyList<(int Effect, int Value)> Effects);

/// <summary>Picks, among what a character owns, the gear with the most wisdom and prospecting, set bonuses included.</summary>
internal sealed class GearPicker
{
    public const int Bag = 63;

    /// <summary>On an upgraded item: it counts as a level 200 one.</summary>
    private const int Upgraded = 5029;
    private const int Ring = 3;
    private const int BeamWidth = 3000;

    // The kind of gear each slot takes: amulet, weapon, rings, belt, boots, hat, cloak, pet, shield. Dofus and trophies are left alone.
    private static readonly (int Position, int Kind)[] Slots = [(0, 1), (1, 2), (2, Ring), (4, Ring), (3, 4), (5, 5), (6, 10), (7, 11), (8, 12), (15, 7)];

    private readonly Dictionary<int, (string Name, int Kind, int Level, int Set)> _items = [];
    private readonly Dictionary<int, double[]> _sets = [];

    /// <summary>Loads data/alea-gear.json, written by tools/GearData/gear.py; null when it is missing.</summary>
    public static GearPicker? Load(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        var picker = new GearPicker();
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var item in document.RootElement.GetProperty("items").EnumerateObject())
        {
            var a = item.Value;
            if (a[5].GetString() is null or "")
            {
                // The few items with a condition other than the level are left out.
                picker._items[int.Parse(item.Name, System.Globalization.CultureInfo.InvariantCulture)] = (a[0].GetString() ?? string.Empty, a[1].GetInt32(), a[2].GetInt32(), a[3].GetInt32());
            }
        }

        foreach (var set in document.RootElement.GetProperty("sets").EnumerateObject())
        {
            var rows = set.Value.EnumerateArray().Select(row => row.EnumerateArray().Sum(e => Worth(e[0].GetInt32(), e[1].GetInt32()))).ToArray();
            if (rows.Any(r => r >= 1))
            {
                picker._sets[int.Parse(set.Name, System.Globalization.CultureInfo.InvariantCulture)] = rows;
            }
        }

        return picker;
    }

    private static readonly Lazy<GearPicker?> Common = new(() =>
    {
        try
        {
            return Load(Path.Combine(BotHub.DataDir, "alea-gear.json"));
        }
        catch (Exception e) when (e is IOException or JsonException or InvalidOperationException)
        {
            return null;
        }
    });

    /// <summary>The picker the interface asks.</summary>
    public static GearPicker? Shared => Common.Value;

    public static IEnumerable<int> Positions => Slots.Select(s => s.Position);

    public static int Sum(GearItem item, int plus, int minus) => item.Effects.Sum(e => e.Effect == plus ? e.Value : e.Effect == minus ? -e.Value : 0);

    public static bool IsGearSlot(int position) => Slots.Any(s => s.Position == position);

    public bool Knows(int gid) => _items.ContainsKey(gid);

    /// <summary>The slots a piece can go in (two for a ring), none when the picker does not know it.</summary>
    public IEnumerable<int> PositionsOf(int gid) => _items.TryGetValue(gid, out var item) ? Slots.Where(s => s.Kind == item.Kind).Select(s => s.Position) : [];

    public string NameOf(int gid) => _items.TryGetValue(gid, out var item) ? item.Name : $"item {gid}";

    /// <summary>
    /// On the Zia servers the gear is chosen on its characteristics only (the player's choice, 19 Dec: a low-level character farms the gear it
    /// drops and wears it): force, intelligence, chance, agility, vitality and wisdom, one point each. On Alea, on wisdom and prospecting.
    /// </summary>
    public static bool Characteristics { get; } = Environment.GetEnvironmentVariable("A2B_SERVER") == "zia";

    /// <summary>What the chosen gear is counted in, for the journal.</summary>
    public static string Goal => Characteristics ? "characteristics" : "wisdom + prospecting";

    private static double Worth(int effect, int value) => Characteristics ? Stat(effect, value) : Wisdom(effect, value);

    /// <summary>The characteristics; AP and MP only decide between equals.</summary>
    private static double Stat(int effect, int value) => effect switch
    {
        118 or 126 or 123 or 119 or 125 or 124 => value,
        157 or 155 or 152 or 154 or 153 or 156 => -value,
        111 or 128 => value * 0.2,
        101 or 168 or 127 or 169 => -value * 0.2,
        _ => 0,
    };

    /// <summary>Wisdom and prospecting, ten chance being one prospecting; life, AP and MP only decide between equals.</summary>
    private static double Wisdom(int effect, int value) => effect switch
    {
        124 or 176 => value,
        156 or 177 => -value,
        123 => value / 10.0,
        152 => -value / 10.0,
        125 => value * 0.0005,
        153 => -value * 0.0005,
        111 or 128 => value * 0.2,
        101 or 168 or 127 or 169 => -value * 0.2,
        _ => 0,
    };

    private static double Worth(GearItem item) => item.Effects.Sum(e => Worth(e.Effect, e.Value));

    private double SetBonus(IEnumerable<int> gids) =>
        gids.Distinct().Select(SetOf).Where(_sets.ContainsKey).GroupBy(s => s).Sum(g => Bonus(g.Key, g.Count()));

    private double Bonus(int set, int pieces) => pieces <= 0 ? 0 : _sets[set][Math.Min(pieces, _sets[set].Length) - 1];

    private int SetOf(int gid) => _items.TryGetValue(gid, out var item) ? item.Set : -1;

    /// <summary>The wisdom and prospecting of what is worn.</summary>
    public double Total(IReadOnlyCollection<GearItem> worn) => worn.Sum(Worth) + SetBonus(worn.Select(i => i.Gid));

    private sealed record Pick(double Value, Dictionary<int, int> Sets, GearItem?[] Items);

    /// <summary>The best gear a character of <paramref name="level"/> can wear, by slot.</summary>
    public Dictionary<int, GearItem> Best(IReadOnlyCollection<GearItem> owned, int level, IReadOnlySet<long> refused)
    {
        var usable = owned
            .Where(i => !refused.Contains(i.Uid) && _items.TryGetValue(i.Gid, out var known) && (i.Effects.Any(e => e.Effect == Upgraded) ? Math.Max(200, known.Level) : known.Level) <= level)
            .ToLookup(i => _items[i.Gid].Kind);
        var beam = new List<Pick> { new(0, [], []) };
        foreach (var (_, kind) in Slots)
        {
            var options = Options(usable[kind], kind == Ring ? 2 : 1);
            var next = new Dictionary<string, Pick>();
            foreach (var pick in beam)
            {
                foreach (var option in options.Append(null))
                {
                    // A ring cannot be worn twice, nor two of the same when it belongs to a set.
                    if (option is not null && pick.Items.Any(i => i is not null && (i.Uid == option.Uid || (i.Gid == option.Gid && SetOf(i.Gid) >= 0))))
                    {
                        continue;
                    }

                    var sets = pick.Sets;
                    if (option is not null && _sets.ContainsKey(SetOf(option.Gid)))
                    {
                        sets = new Dictionary<int, int>(sets);
                        sets[SetOf(option.Gid)] = sets.GetValueOrDefault(SetOf(option.Gid)) + 1;
                    }

                    // What is already worn is kept between equals.
                    var value = pick.Value + (option is null ? 0 : Worth(option) + (option.Position != Bag ? 0.3 : 0));
                    var key = string.Join(' ', sets.OrderBy(s => s.Key).Select(s => $"{s.Key}x{s.Value}")) + (kind == Ring ? "|" + option?.Uid : string.Empty);
                    if (!next.TryGetValue(key, out var known) || value > known.Value)
                    {
                        next[key] = new Pick(value, sets, [.. pick.Items, option]);
                    }
                }
            }

            // A set started may still be completed: half of its best bonus counts while choosing.
            beam = next.Values.OrderByDescending(p => p.Value + p.Sets.Sum(s => Math.Max(Bonus(s.Key, s.Value), _sets[s.Key].Max() / 2))).Take(BeamWidth).ToList();
        }

        var best = beam.MaxBy(p => p.Value + p.Sets.Sum(s => Bonus(s.Key, s.Value)))!;
        var chosen = new Dictionary<int, GearItem>();
        for (var i = 0; i < Slots.Length; i++)
        {
            if (best.Items[i] is { } item)
            {
                chosen[Slots[i].Position] = item;
            }
        }

        // The rings can swap fingers: one already worn stays where it is, and a better copy takes the place of the one it replaces.
        var left = chosen.GetValueOrDefault(2);
        var right = chosen.GetValueOrDefault(4);
        bool Belongs(GearItem? ring, int position) => ring is not null && owned.Any(i => i.Position == position && (i.Uid == ring.Uid || i.Gid == ring.Gid));
        if ((left?.Position == 4 || right?.Position == 2 || Belongs(left, 4) || Belongs(right, 2)) && left?.Position != 2 && right?.Position != 4)
        {
            chosen.Remove(2);
            chosen.Remove(4);
            if (right is not null)
            {
                chosen[2] = right;
            }

            if (left is not null)
            {
                chosen[4] = left;
            }
        }

        return chosen;
    }

    /// <summary>The pieces of one kind worth trying: the best of each item of a useful set, and the best of all the others.</summary>
    private List<GearItem> Options(IEnumerable<GearItem> pieces, int count)
    {
        var ranked = pieces.OrderByDescending(i => Worth(i) + (i.Position != Bag ? 0.3 : 0)).ToList();
        var singles = ranked.Where(i => SetOf(i.Gid) < 0).Concat(ranked.Where(i => SetOf(i.Gid) >= 0).DistinctBy(i => i.Gid)).OrderByDescending(i => Worth(i) + (i.Position != Bag ? 0.3 : 0)).ToList();
        return [.. singles.Where(i => _sets.ContainsKey(SetOf(i.Gid))), .. singles.Where(i => !_sets.ContainsKey(SetOf(i.Gid))).Take(count)];
    }
}
