using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// "stack": { "floor": 20, "on": [ { "kind": K, "full": STATE, "melee": true|false } ] } — a boss that cannot go below that share of its life until
/// its summons gave it their charges (L'Éternel Conflit; guide of Dofus pour les Noobs, seen on 21 Dec: hits for nothing at 9,300 of 46,500).
/// Each hit on a summon at the distance where it is invulnerable gives the boss a charge and costs the summon no life; at ten of each kind
/// (state "full" on the boss) the floor goes for good and the boss is open for two turns. While that is under way the usual turn leaves
/// the summons and the boss alone: a summon that dies takes its charges with it.
/// Also "standWithinByRound": [[round, R]...], the distance to keep to a boss as the rounds go (Nileza makes those farther away harmless).
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>The most hits for charges in one turn.</summary>
    private const int MostStackHits = 12;

    /// <summary>Whether <paramref name="boss"/> stands at the floor of its life and its charges are not complete.</summary>
    private bool Stacking(long boss, out JsonElement stack)
    {
        stack = default;
        if (ActionsOf(_ruleOf.GetValueOrDefault(boss)) is not { } actions || !actions.TryGetProperty("stack", out stack) || stack.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var full = _hpFull.GetValueOrDefault(boss);
        var share = full > 0 ? 100.0 * _hp.GetValueOrDefault(boss, full) / full : 100;
        var floor = Long(stack, "floor");

        // Under the floor: it was taken off already. Shielded in no way: open for its two turns.
        return share <= floor + 0.5 && share >= floor - 0.5 && StatesOn.Any(s => s.Target == boss && ShieldStates().TryGetValue(s.State, out var known) && known.Shield != Shield.None)
            && StackEntries(stack).Any(e => !HasState(boss, Long(e, "full")));
    }

    private static IEnumerable<JsonElement> StackEntries(JsonElement stack) =>
        stack.TryGetProperty("on", out var on) && on.ValueKind == JsonValueKind.Array ? on.EnumerateArray() : [];

    /// <summary>Whether the usual turn must leave <paramref name="monster"/> alone: a boss at its floor, or a summon giving it its charges.</summary>
    private bool StackingOn(long monster)
    {
        if (!_kindOf.TryGetValue(monster, out var kind))
        {
            return false;
        }

        foreach (var boss in _monsters.Keys)
        {
            if (Stacking(boss, out var stack) && (boss == monster || StackEntries(stack).Any(e => Long(e, "kind") == kind)))
            {
                return true;
            }
        }

        return false;
    }

    private async Task StackAsync(long boss, string name, JsonElement actions)
    {
        if (!actions.TryGetProperty("stack", out _))
        {
            return;
        }

        var hits = 0;
        while (hits < MostStackHits && _inFight && Stacking(boss, out var stack))
        {
            var landed = false;
            foreach (var entry in StackEntries(stack))
            {
                var kind = Long(entry, "kind");
                var melee = Flag(entry, "melee");
                var target = _monsters.Keys.Where(m => _kindOf.GetValueOrDefault(m) == kind).DefaultIfEmpty(0).First();
                if (target == 0 || HasState(boss, Long(entry, "full")))
                {
                    continue;
                }

                hits++;
                landed = await GoAndCastAsync($"{name} charge {kind} {hits}", origin =>
                {
                    if (!_monsters.TryGetValue(target, out var at) || (Distance(origin, at) <= 1) != melee || !Shielded(target, origin, at))
                    {
                        // Only where the summon loses no life: killed, it would take its charges away.
                        return null;
                    }

                    var found = DamageSpell(origin, at, level => !level.Pushes);
                    return found is { } f ? (f.Spell, at) : null;
                });
                if (landed)
                {
                    DrainFightEvents();
                    break;
                }
            }

            if (!landed)
            {
                return;
            }
        }
    }

    /// <summary>How close to the boss the turn must end ("standWithin", or "standWithinByRound" for the round to come), 0 when it does not matter.</summary>
    private int WithinOf(JsonElement actions)
    {
        var within = (int)Long(actions, "standWithin");
        if (actions.TryGetProperty("standWithinByRound", out var steps) && steps.ValueKind == JsonValueKind.Array)
        {
            foreach (var step in steps.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Array && s.GetArrayLength() == 2 && s[0].GetInt32() <= _round + 1))
            {
                within = step[1].GetInt32();
            }
        }

        return within;
    }
}
