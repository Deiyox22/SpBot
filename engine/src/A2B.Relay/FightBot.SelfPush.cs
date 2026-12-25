using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// "pushSelfInto": true — a boss whose protection goes when a character takes push damage beside it (Obsidiantre: Obligation takes his
/// invulnerability off for 3 turns): the character throws itself against him, with a spell that pushes from the centre of its area and does
/// not spare its caster (Vapor: cross of 2, two cells), cast behind its own back. Told by the player on 24 December.
/// </summary>
internal sealed partial class FightBot
{
    private sealed record SelfPush(int Push, int From, int To, bool Enemies, int Ap, int Min, int Max, bool Boost, bool Los, bool Line, bool Diagonal, bool FreeCell, int PerTurn);

    private static Dictionary<int, Dictionary<int, SelfPush>>? _selfPushes;

    private static Dictionary<int, Dictionary<int, SelfPush>> SelfPushes()
    {
        if (_selfPushes is null)
        {
            var all = new Dictionary<int, Dictionary<int, SelfPush>>();
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-self-push.json")));
                foreach (var spell in document.RootElement.GetProperty("spells").EnumerateObject())
                {
                    all[int.Parse(spell.Name, CultureInfo.InvariantCulture)] = spell.Value.EnumerateObject().ToDictionary(g => int.Parse(g.Name, CultureInfo.InvariantCulture), g =>
                    {
                        int I(string n) => g.Value.GetProperty(n).GetInt32();
                        bool B(string n) => g.Value.GetProperty(n).GetBoolean();
                        return new SelfPush(I("push"), I("from"), I("to"), B("enemies"), I("ap"), I("min"), I("max"), B("boost"), B("los"), B("line"), B("diagonal"), B("freeCell"), I("perTurn"));
                    });
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                all.Clear();
            }

            _selfPushes = all;
        }

        return _selfPushes;
    }

    private async Task PushSelfIntoAsync(long boss, string name)
    {
        if (!FullyShielded(boss))
        {
            return;
        }

        var floor = WalkableNow();
        var mine = _spells.Where(s => SelfPushes().ContainsKey(s.Key) && !_stateRefused.Contains(s.Key) && _cooldownUntil.GetValueOrDefault(s.Key) <= _round && slot.SpellRules.GetValueOrDefault(s.Key) is not { Enabled: false })
            .Select(s => (Spell: s.Key, Level: SelfPushes()[s.Key] is var grades && grades.TryGetValue(s.Value, out var grade) ? grade : grades[grades.Keys.Where(g => g <= s.Value).DefaultIfEmpty(grades.Keys.Min()).Max()])).ToList();
        for (var cast = 1; cast <= 2 && _inFight && FullyShielded(boss); cast++)
        {
            if (!await GoAndCastAsync($"{name} push itself against it {cast}", Behind))
            {
                return;
            }

            Tell($"Se pousse contre l'{name}", "Les dégâts de poussée lui enlèvent son invulnérabilité");
            DrainFightEvents();
        }

        (int Spell, int Cell)? Behind(int origin)
        {
            if (!_monsters.TryGetValue(boss, out var at))
            {
                return null;
            }

            var ((bx, by), (ox, oy)) = (MapPoint(at), MapPoint(origin));
            if (origin == at || (bx != ox && by != oy))
            {
                return null;
            }

            var (dx, dy, far) = (Math.Sign(ox - bx), Math.Sign(oy - by), Distance(origin, at));
            for (var step = 1; step < far; step++)
            {
                // Nothing in between: it must end beside the boss.
                if (CellOfPoint(bx + (dx * step), by + (dy * step)) is var between && (between < 0 || !(FreeCell(between, floor) || between == _myCell)))
                {
                    return null;
                }
            }

            foreach (var (spell, level) in mine)
            {
                // Push damage needs a cell left to go when it meets him.
                if (far - 1 >= level.Push || slot.EffectiveAp(spell, level.Ap) > _apLeft || (level.PerTurn > 0 && _castCount.GetValueOrDefault(spell) >= level.PerTurn))
                {
                    continue;
                }

                for (var back = level.From; back <= level.To; back++)
                {
                    var centre = CellOfPoint(ox + (dx * back), oy + (dy * back));
                    if (centre < 0 || (floor is not null && !floor[centre]) || (level.FreeCell && !FreeCell(centre, floor))

                        // The boss in the area too: he would be pushed away before the character meets him.
                        || (level.Enemies && far + back <= level.To) || _badShots.Contains((spell, origin, centre)))
                    {
                        continue;
                    }

                    if (CanCast(origin, centre, level.Min, level.Max, level.Boost, level.Los, level.Line, level.Diagonal))
                    {
                        return (spell, centre);
                    }
                }
            }

            return null;
        }
    }
}
