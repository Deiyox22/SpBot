using System.Text.Json;

namespace A2B.Relay;

/// <summary>One damage effect of a spell level: the effect id, its dice, its area and who it hits.</summary>
internal sealed record SpellEffect(int EffectId, int Min, int Max, string Zone, string TargetMask)
{
    /// <summary>The element of a damage or life steal effect: 0 neutral, 1 earth, 2 fire, 3 water, 4 air, 5 the caster's best; -1 when it is neither.</summary>
    public int Element => EffectId switch
    {
        100 or 95 => 0,
        97 or 92 => 1,
        99 or 94 => 2,
        96 or 91 => 3,
        98 or 93 => 4,
        2822 or 2828 => 5,
        _ => -1,
    };

    /// <summary>Whether the effect reaches enemies: some only touch the caster ("C") or its side ("a", "g").</summary>
    public bool HitsEnemies { get; } = !TargetMask.Split(',').Any(t => t is "a" or "g" or "C" or "c") || TargetMask.Split(',').Contains("A");

    /// <summary>The radius of a circle area ("C3"), 0 for a single cell, or 0 for shapes the bot does not model.</summary>
    public int Radius => Zone.Length > 1 && Zone[0] == 'C' && int.TryParse(Zone[1..], out var r) ? r : 0;
}

/// <summary>What a spell costs and where it can be cast, at one level.</summary>
internal sealed record SpellLevel(
    int Ap,
    int MinRange,
    int Range,
    bool Los,
    bool InLine,
    bool InDiagonal,
    int MaxPerTurn,
    int MaxPerTarget,
    int Interval,
    int GlobalCooldown,
    bool RangeBoostable,
    IReadOnlyList<SpellEffect> Effects,
    bool Pushes = false,
    bool NeedsFighter = false,
    bool NeedsFreeCell = false)
{
    public bool HitsEnemies { get; } = Effects.Any(e => e.Element >= 0 && e.HitsEnemies);
}

/// <summary>The damage spells of the game, as extracted from its data files.</summary>
internal sealed class SpellBook
{
    private readonly Dictionary<int, Dictionary<int, SpellLevel>> _spells;

    private SpellBook(Dictionary<int, Dictionary<int, SpellLevel>> spells) => _spells = spells;

    /// <summary>Loads the file written by the extraction script.</summary>
    public static SpellBook Load(string path)
    {
        using var stream = File.OpenRead(path);
        var raw = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, JsonElement>>>(stream) ?? [];
        var spells = new Dictionary<int, Dictionary<int, SpellLevel>>();
        foreach (var (spell, levels) in raw)
        {
            var byGrade = new Dictionary<int, SpellLevel>();
            foreach (var (grade, row) in levels)
            {
                var a = row.EnumerateArray().ToArray();
                var effects = a[11].EnumerateArray()
                    .Select(e => e.EnumerateArray().ToArray())
                    .Select(e => new SpellEffect(e[0].GetInt32(), e[1].GetInt32(), e[2].GetInt32(), e[3].GetString() ?? string.Empty, e[4].GetString() ?? string.Empty))
                    .ToList();
                byGrade[int.Parse(grade)] = new SpellLevel(
                    a[0].GetInt32(),
                    a[1].GetInt32(),
                    a[2].GetInt32(),
                    a[3].GetInt32() != 0,
                    a[4].GetInt32() != 0,
                    a[5].GetInt32() != 0,
                    a[6].GetInt32(),
                    a[7].GetInt32(),
                    a[8].GetInt32(),
                    a[9].GetInt32(),
                    a[10].GetInt32() != 0,
                    effects,
                    a.Length > 12 && a[12].GetInt32() != 0,
                    a.Length > 13 && a[13].GetInt32() == 1,
                    a.Length > 13 && a[13].GetInt32() == 2);
            }

            spells[int.Parse(spell)] = byGrade;
        }

        return new SpellBook(spells);
    }

    /// <summary>The level of <paramref name="spell"/> at <paramref name="grade"/> (or the nearest lower one), or null.</summary>
    public SpellLevel? Find(int spell, int grade)
    {
        if (!_spells.TryGetValue(spell, out var levels))
        {
            return null;
        }

        return levels.TryGetValue(grade, out var exact)
            ? exact
            : levels.Where(l => l.Key <= grade).OrderByDescending(l => l.Key).Select(l => l.Value).FirstOrDefault();
    }
}
