using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Bosses that turn the character's own blows, or its own cell, against it (the fights Deixa lost on 23 and 24 Dec, read again with the game's
/// data). Keys of "actions" in data/monster-rules.json:
///   "checker": { "by": [kinds], "even": 30, "odd": 29, "marks": [spells] }
///       Kimbo's Disciple marks every cell at an even (state 30 on Kimbo) or odd (state 29) distance from where it stands, and whoever begins
///       its turn there dies. The mark in place is gone by then: the cells to leave are those of the next one, around the Disciple as it stands.
///   "elementsWhen": { "30": [2, 4], "29": [1, 3] }
///       while the boss has that state, only those elements may touch it (another one changes the mark under a character that has played);
///   "hitNeeds": [1537, ...]     Servitude gives 200 % of a hit back, except to a character with one of these states; each hit uses one up;
///   "standOn": [spells]         ends the turn on one of these marks of the boss, which gives the state above;
///   "noSplash": true            not even an area may touch the boss while its "vulnerableWhen" does not hold (Pounicheur shares its wounds);
///   "align": [kinds]            Pounicheur's three fleas, to bring to the same mutation (334, 335, 336) with blows in melee.
/// </summary>
internal sealed partial class FightBot
{
    private const int FirstMutation = 334;

    /// <summary>The turn is to end where the character stands: it is on the cell the boss calls for.</summary>
    private bool _stay;

    /// <summary>The round in which fleas were left to strike in melee: the turn does not end by walking away from them.</summary>
    private int _strikesNear = -1;

    /// <summary>A blow on a flea changed nothing: they are left alone for the rest of the fight.</summary>
    private bool _fleasFixed;

    /// <summary>Every monster left that can be hurt is hurt in melee only: the character must go beside it.</summary>
    private bool _mustClose;

    private IEnumerable<(long Boss, JsonElement Rule)> RulesWith(string key)
    {
        foreach (var boss in _monsters.Keys)
        {
            if (ActionsOf(_ruleOf.GetValueOrDefault(boss)) is { } actions && actions.TryGetProperty(key, out var value))
            {
                yield return (boss, value);
            }
        }
    }

    /// <summary>A mark that does the character no harm when its turn ends there: gone by its next turn, or wanted.</summary>
    private bool HarmlessMark(int spell) =>
        RulesWith("checker").Any(r => Longs(r.Rule, "marks").Contains(spell))
        || _monsters.Keys.Any(b => ActionsOf(_ruleOf.GetValueOrDefault(b)) is { } a && Longs(a, "standOn").Contains(spell));

    /// <summary>The cells the next checkered mark will cover, and those beside who puts it, where a character is killed or pushed.</summary>
    private IEnumerable<int> CheckeredCells()
    {
        foreach (var (boss, rule) in RulesWith("checker"))
        {
            var makers = Longs(rule, "by").ToHashSet();
            var deadly = HasState(boss, Long(rule, "odd")) && !HasState(boss, Long(rule, "even")) ? 1 : 0;
            foreach (var at in _monsters.Where(m => makers.Contains(_kindOf.GetValueOrDefault(m.Key))).Select(m => m.Value))
            {
                for (var cell = 0; cell < 560; cell++)
                {
                    if (Distance(cell, at) is var far && (far <= 2 || far % 2 == deadly))
                    {
                        yield return cell;
                    }
                }
            }
        }
    }

    private int DamageLines(SpellLevel level) => level.Effects.Count(e => e.Element >= 0 && e.HitsEnemies);

    /// <summary>Whether a spell may not touch <paramref name="monster"/> at all now, not even with the edge of its area.</summary>
    private bool TurnsAgainstUs(long monster, SpellLevel level)
    {
        if (!_ruleOf.TryGetValue(monster, out var rule) || ActionsOf(rule) is not { } actions)
        {
            return false;
        }

        if (Flag(actions, "noSplash") && !string.IsNullOrEmpty(rule.VulnerableWhen) && !WindowOpen(monster, rule))
        {
            return true;
        }

        var needs = Longs(actions, "hitNeeds").ToList();
        if (needs.Count > 0)
        {
            // One state for each hit left: the third of the list bears three of them.
            var left = needs.FindLastIndex(s => HasState(_me, s)) + 1;
            return left < DamageLines(level);
        }

        if (actions.TryGetProperty("elementsWhen", out var when) && when.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in when.EnumerateObject())
            {
                if (HasState(monster, long.Parse(entry.Name, System.Globalization.CultureInfo.InvariantCulture))
                    && level.Effects.Any(e => e.Element > 0 && e.HitsEnemies && !entry.Value.EnumerateArray().Any(v => v.GetInt32() == (e.Element == 5 ? BestElement() : e.Element))))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>"standOn": walks at once onto the boss' mark, and plays the turn from there.</summary>
    private async Task StandOnMarkAsync(string name, JsonElement actions)
    {
        var wanted = Longs(actions, "standOn").ToHashSet();
        var cells = _enemyMarks.Values.Where(m => wanted.Contains(m.Spell)).SelectMany(m => m.Cells).ToHashSet();
        if (cells.Count == 0 || _stay || ChallengeMp(MpLeft) < 0)
        {
            return;
        }

        var (depth, previous) = Reach(_myCell, ChallengeMp(MpLeft));
        var target = depth.Keys.Where(cells.Contains).OrderBy(c => depth[c]).FirstOrDefault(-1);
        if (target < 0)
        {
            log($"BOSS {name}: its mark is out of reach this turn");
            return;
        }

        if (target != _myCell)
        {
            var path = new List<int>();
            for (var c = target; c != _myCell && previous.ContainsKey(c); c = previous[c])
            {
                path.Add(c);
            }

            path.Reverse();
            if (!await WalkAsync(path, (int)MpLeft) || _myCell != target)
            {
                return;
            }
        }

        _stay = true;
        log($"BOSS {name}: on its mark at cell {target}, the turn is played from there");
    }

    /// <summary>The fewest blows that bring three mutations (0, 1, 2) to the same one, as the fleas to strike in turn; null when none is known.</summary>
    internal static List<int>? AlignBlows(int[] mutations)
    {
        var open = new Queue<(int[] At, List<int> Blows)>([(mutations, [])]);
        var seen = new HashSet<(int, int, int)>();
        while (open.TryDequeue(out var next))
        {
            var (at, blows) = next;
            if (at[0] == at[1] && at[1] == at[2])
            {
                return blows;
            }

            if (!seen.Add((at[0], at[1], at[2])))
            {
                continue;
            }

            for (var i = 0; i < 3; i++)
            {
                // The flea struck goes one mutation up, the two others one down.
                open.Enqueue(([.. at.Select((m, j) => (m + (j == i ? 1 : 2)) % 3)], [.. blows, i]));
            }
        }

        return null;
    }

    /// <summary>"align": once the other monsters are dead, blows in melee on the fleas until the boss no longer shares its wounds.</summary>
    private async Task AlignAsync(long boss, string name, JsonElement actions)
    {
        var kinds = Longs(actions, "align").ToList();
        if (kinds.Count != 3 || _fleasFixed || _monsters.Keys.Any(m => m != boss && !kinds.Contains(_kindOf.GetValueOrDefault(m)) && CanHurtNow(m)))
        {
            return;
        }

        for (var blow = 0; blow < 6 && _inFight && _ruleOf.TryGetValue(boss, out var rule) && !WindowOpen(boss, rule); blow++)
        {
            var fleas = kinds.Select(k => _monsters.Keys.FirstOrDefault(m => _kindOf.GetValueOrDefault(m) == k)).ToArray();
            var now = fleas.Select(f => Enumerable.Range(0, 3).FirstOrDefault(i => HasState(f, FirstMutation + i), -1)).ToArray();
            if (fleas.Contains(0) || now.Contains(-1) || AlignBlows(now) is not { Count: > 0 } plan)
            {
                return;
            }

            // The order of the blows does not matter: the flea nearest the character among those of the plan.
            var struck = false;
            foreach (var flea in plan.Distinct().Select(i => fleas[i]).OrderBy(f => Distance(_myCell, _monsters[f])))
            {
                struck = await GoAndCastAsync($"{name} mutation {blow} {flea}", origin =>
                    _monsters.TryGetValue(flea, out var cell) && Distance(origin, cell) == 1
                    && DamageSpell(origin, cell, level => !level.Pushes && !ReachesBoss(level, cell)) is { } spell ? (spell.Spell, cell) : null);
                if (struck)
                {
                    break;
                }
            }

            var wanted = plan.Distinct().Select(i => fleas[i]).ToList();
            if (!struck && await ClearTheWayAsync($"{name}, a flea out of reach", () =>
                Reach(_myCell, ChallengeMp(MpLeft)).Depth.Where(d => wanted.Any(f => Distance(d.Key, _monsters[f]) == 1
                    && DamageSpell(d.Key, _monsters[f], level => !level.Pushes && !ReachesBoss(level, _monsters[f])) is not null)).Select(d => 100.0 - d.Value).DefaultIfEmpty(0).Max()))
            {
                // One less in the way: the same blow again.
                continue;
            }

            if (!struck)
            {
                _strikesNear = _round;
                await ComeBesideAsync(name, wanted);
                log($"BOSS {name}: {plan.Count} blow(s) left to bring its fleas to one mutation, none in reach now");
                return;
            }

            DrainFightEvents();
            if (fleas.Select(f => Enumerable.Range(0, 3).FirstOrDefault(i => HasState(f, FirstMutation + i), -1)).SequenceEqual(now))
            {
                _fleasFixed = true;
                log($"BOSS {name}: a blow changed no mutation, its fleas are left alone");
                return;
            }
        }

        bool ReachesBoss(SpellLevel level, int cell) => _monsters.TryGetValue(boss, out var at) && Distance(at, cell) <= level.Effects.Max(e => e.Radius);
    }

    /// <summary>Whether what can still be hurt is out of harm at range, whatever the distance: Nagate, sixteen rounds two cells away from her (23 Dec).</summary>
    private bool OnlyInMelee()
    {
        var some = false;
        foreach (var monster in _monsters.Keys.Where(m => !OutOfHarm(m)))
        {
            var shield = Shield.None;
            foreach (var s in StatesOn.Where(s => s.Target == monster))
            {
                shield |= ShieldStates().TryGetValue(s.State, out var known) ? known.Shield : Shield.None;
            }

            if (shield != Shield.Range)
            {
                return false;
            }

            some = true;
        }

        return some;
    }
}
