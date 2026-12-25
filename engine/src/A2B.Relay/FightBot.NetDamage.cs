using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// What a spell really takes off once the life it gives back later is counted. On the Zia servers Tout ou rien leaves an effect that heals
/// each monster it hit at the start of the monsters' turn (19 Dec, 16:00: about 120 to 150 a monster, twice a round, against 100 to 160
/// dealt: the group never went down and the character died). The life given back more than 1.5 s after the bot's cast is put on the last
/// spell that hit that monster; each spell's damage is then counted at what is left (data/&lt;game&gt;/spell-net.&lt;name&gt;.json).
/// </summary>
internal sealed partial class FightBot
{
    private (int Spell, DateTime At) _castSpell;
    private readonly Dictionary<long, int> _lastHitBy = [];
    private Dictionary<int, double[]>? _net;

    private Dictionary<int, double[]> Net()
    {
        if (_net is null)
        {
            _net = [];
            try
            {
                var path = SidePath("spell-net.json");
                if (File.Exists(path))
                {
                    foreach (var (id, v) in JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(path)) ?? [])
                    {
                        _net[int.Parse(id, CultureInfo.InvariantCulture)] = v;
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException)
            {
            }
        }

        return _net;
    }

    private void NoteDealt(long target, long loss)
    {
        if (target == _me || loss <= 0 || _castSpell.Spell == 0)
        {
            return;
        }

        _lastHitBy[target] = _castSpell.Spell;
        var v = Entry(_castSpell.Spell);
        v[0] += loss;

        // Each hit next to what the spell's figures say for that monster: the estimate before a fight is put right with it.
        if (_kindOf.TryGetValue(target, out var kind) && MonsterStats().TryGetValue(kind, out var grades) && grades.Length > 0
            && LevelOf(_castSpell.Spell) is { } level && FormulaHit(level, grades[0]) is var formula and > 0)
        {
            v[2] += formula;
            v[3] += loss;
        }
    }

    private double[] Entry(int spell)
    {
        var v = Net().TryGetValue(spell, out var known) ? known : [];
        if (v.Length < 4)
        {
            Array.Resize(ref v, 4);
        }

        _net![spell] = v;
        return v;
    }

    /// <summary>
    /// What a spell really deals against its figures, from the hits seen (19 Dec: Tout ou rien about half of them). 0.6 until enough was
    /// seen. Not the fight planner's own factor: that one is laid on its estimate, made another way (7.25 for Tout ou rien).
    /// </summary>
    private double OddsFactor(int spell) =>
        Net().TryGetValue(spell, out var v) && v.Length >= 4 && v[2] >= 500 ? Math.Clamp(v[3] / v[2], 0.1, 3) : 0.6;

    private void NoteLateHeal(long target, long healed)
    {
        // Given back with the cast itself: already in the spell's own measure (the calibration).
        if (healed <= 0 || DateTime.UtcNow - _castSpell.At < TimeSpan.FromSeconds(1.5) || !_lastHitBy.TryGetValue(target, out var spell))
        {
            return;
        }

        Entry(spell)[1] += healed;
    }

    /// <summary>The share of a spell's damage that stays (1 until 300 damage were seen; at least 5 %).</summary>
    private double NetFactor(int spell) =>
        Net().TryGetValue(spell, out var v) && v[0] >= 300 ? Math.Clamp((v[0] - v[1]) / v[0], 0.05, 1) : 1;

    private void SaveNet()
    {
        if (_net is null || _net.Count == 0)
        {
            return;
        }

        try
        {
            File.WriteAllText(SidePath("spell-net.json"), JsonSerializer.Serialize(_net.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value.Select(x => Math.Round(x)).ToArray())));
        }
        catch (IOException)
        {
        }
    }
}
