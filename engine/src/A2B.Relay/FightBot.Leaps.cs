using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The spells that teleport the character (Astrolabe, Entrechat, Traversée...), used when a boss' protection asks for a cell that cannot be
/// walked to this turn: to be in line with a totem of Moon, beside a boss, behind what is to be pushed (player's idea, 22 Dec).
/// The spells: data/alea-leaps.json, from the game's tables (engine/tools/AleaData/leaps.py).
/// </summary>
internal sealed partial class FightBot
{
    private sealed record LeapSpell(int Ap, int Min, int Max, bool Los, bool Line, bool Diagonal, bool Boost, int PerTurn, int Rest, bool Hurts, int[] Never);

    private static readonly object LeapLock = new();
    private static readonly Dictionary<string, Dictionary<int, Dictionary<int, LeapSpell>>> LeapBooks = [];

    private Dictionary<int, Dictionary<int, LeapSpell>> LeapBook()
    {
        // By folder: each server has its own data.
        var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-leaps.json");
        lock (LeapLock)
        {
            if (LeapBooks.TryGetValue(path, out var known))
            {
                return known;
            }

            var all = new Dictionary<int, Dictionary<int, LeapSpell>>();
            try
            {
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var spell in document.RootElement.EnumerateObject())
                    {
                        all[int.Parse(spell.Name, CultureInfo.InvariantCulture)] = spell.Value.EnumerateObject().ToDictionary(g => int.Parse(g.Name, CultureInfo.InvariantCulture), g => Read(g.Value));
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                log($"table of teleports not read: {e.Message}");
            }

            return LeapBooks[path] = all;
        }

        static LeapSpell Read(JsonElement g)
        {
            int N(string key) => g.GetProperty(key).GetInt32();
            bool B(string key) => g.GetProperty(key).GetBoolean();
            return new(N("ap"), N("min"), N("max"), B("los"), B("line"), B("diag"), B("boost"), N("turn"), N("rest"), B("hurts"), [.. g.GetProperty("not").EnumerateArray().Select(s => s.GetInt32())]);
        }
    }

    private int LeapAp(int spell, LeapSpell leap) => LevelOf(spell) is { } level ? ApCost(spell, level) : slot.EffectiveAp(spell, leap.Ap);

    /// <summary>The teleports the character can cast now, the cheapest first.</summary>
    private List<(int Spell, LeapSpell Leap, int Ap)> MyLeaps()
    {
        var mine = new List<(int Spell, LeapSpell Leap, int Ap)>();
        if (_diedThisFight || Carrying)
        {
            return mine;
        }

        foreach (var (spell, grade) in _spells)
        {
            if (!LeapBook().TryGetValue(spell, out var grades) || grades.GetValueOrDefault(grade) is not { } leap)
            {
                continue;
            }

            var ap = LeapAp(spell, leap);
            if (ap <= _apLeft && slot.SpellRules.GetValueOrDefault(spell) is not { Enabled: false } && _cooldownUntil.GetValueOrDefault(spell) <= _round && !_stateRefused.Contains(spell)
                && (leap.PerTurn == 0 || _castCount.GetValueOrDefault(spell) < leap.PerTurn) && !leap.Never.Any(s => HasState(_me, s)))
            {
                mine.Add((spell, leap, ap));
            }
        }

        return [.. mine.OrderBy(l => l.Leap.Hurts ? 1 : 0).ThenBy(l => l.Ap)];
    }

    private bool CanLeap(int spell, LeapSpell leap, int from, int to, bool[]? floor)
    {
        if (!FreeCell(to, floor) || _hazards.Contains(to) || _badShots.Contains((spell, from, to))
            || !CanCast(from, to, leap.Min, leap.Max, leap.Boost, leap.Los, leap.Line, leap.Diagonal))
        {
            return false;
        }

        if (!leap.Hurts)
        {
            return true;
        }

        // One that also strikes would move a totem or change places with a boss: only with nobody around the arrival nor on the line there.
        var ((fx, fy), (tx, ty)) = (Pathfinder.Coords(from), Pathfinder.Coords(to));
        return !_monsters.Values.Any(m =>
        {
            var (x, y) = Pathfinder.Coords(m);
            return Distance(m, to) <= 2 || (((tx - fx) * (y - fy)) == ((ty - fy) * (x - fx)));
        });
    }

    /// <summary>
    /// Goes, with one teleport and what movement is left before and after it, to where <paramref name="plan"/> finds a cast it can still pay.
    /// True when the character has teleported: the rest of the way is walked by the caller.
    /// </summary>
    private async Task<bool> LeapForAsync(string what, Func<int, (int Spell, int Cell)?> plan)
    {
        var floor = WalkableNow();
        var (depth, _) = Reach(_myCell, MpLeft);
        foreach (var (spell, leap, ap) in MyLeaps())
        {
            // Where the cast would be possible with the AP that remain.
            HashSet<int> good;
            _apLeft -= ap;
            try
            {
                good = Enumerable.Range(0, 560).Where(c => FreeCell(c, floor) && !_hazards.Contains(c) && plan(c) is not null).ToHashSet();
            }
            finally
            {
                _apLeft += ap;
            }

            if (good.Count == 0)
            {
                continue;
            }

            var best = (From: -1, To: -1, Steps: int.MaxValue);
            foreach (var (from, walked) in depth.OrderBy(d => d.Value))
            {
                if (walked >= best.Steps)
                {
                    break;
                }

                foreach (var to in Enumerable.Range(0, 560).Where(c => Distance(from, c) <= leap.Max + (leap.Boost ? Stat(19) : 0) && CanLeap(spell, leap, from, c, floor)))
                {
                    var steps = good.Contains(to) ? 0 : good.Min(c => Distance(c, to)) > MpLeft - walked ? int.MaxValue
                        : Reach(to, MpLeft - walked).Depth.Where(d => good.Contains(d.Key)).Select(d => d.Value).DefaultIfEmpty(int.MaxValue).Min();
                    if (steps < int.MaxValue && walked + steps < best.Steps)
                    {
                        best = (from, to, walked + steps);
                    }
                }
            }

            if (best.To >= 0)
            {
                return await LeapAsync(what, spell, leap, best.From, best.To);
            }
        }

        return false;
    }

    /// <summary>With the AP nothing else needs: a teleport that shortens the way to <paramref name="spot"/> by two steps at least.</summary>
    private async Task LeapTowardsAsync(string what, int spot)
    {
        if (!_inFight || _myCell < 0 || _myCell == spot)
        {
            return;
        }

        var floor = WalkableNow();
        var (left, _) = Reach(spot, FarthestWalk * 2);
        var now = left.GetValueOrDefault(_myCell, int.MaxValue);
        foreach (var (spell, leap, _) in MyLeaps())
        {
            var to = left.Where(c => c.Value <= now - 2 && CanLeap(spell, leap, _myCell, c.Key, floor)).OrderBy(c => c.Value).Select(c => c.Key).FirstOrDefault(-1);
            if (to >= 0)
            {
                await LeapAsync(what, spell, leap, _myCell, to);
                return;
            }
        }
    }

    private async Task<bool> LeapAsync(string what, int spell, LeapSpell leap, int from, int to)
    {
        if (from != _myCell && !await WalkToAsync(from))
        {
            return false;
        }

        log($"BOSS {what}: teleport {spell} from {_myCell} to {to}");
        if (!await CastAsync(spell, to))
        {
            _badShots.Add((spell, _myCell, to));
            return false;
        }

        _castCount[spell] = _castCount.GetValueOrDefault(spell) + 1;
        if (leap.Rest > 0)
        {
            _cooldownUntil[spell] = _round + leap.Rest;
        }

        DrainFightEvents();
        if (_myCell != to)
        {
            log($"BOSS {what}: the teleport left the character on {_myCell}");
        }

        return _myCell == to;
    }

    private async Task<bool> WalkToAsync(int cell)
    {
        var (_, previous) = Reach(_myCell, MpLeft);
        var path = new List<int>();
        for (var c = cell; c != _myCell && previous.ContainsKey(c); c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        return path.Count > 0 && await WalkAsync(path, (int)MpLeft) && _myCell == cell;
    }
}
