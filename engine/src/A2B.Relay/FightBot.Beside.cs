using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// "beside": { "kind": K, "ripe": T, "elements": [...], "mp": M, "pushes": { "spell": cells } } — a boss opened by standing next to one of its
/// own summons (Gourlo le Terrible: from its third turn on, each turn of a Tonneau Pirate takes 200 % resistance off whoever is on the four
/// cells beside it, in the element of the barrel, for three turns). The barrels do not move and Gourlo comes far from them, so waiting is not
/// enough (22 Dec: 8 turns for nothing). Measured on the recorded fights: a character beside him keeps him where he is; else he goes by the
/// shortest way beside the nearest character. So the bot pushes him against a barrel about to act, or ends its turn where he will come to one.
///   "throws": { "spell": range } — a spell that carries a fighter from the next cell, then throws it in line on a free cell: the summon itself is
/// put beside the boss (what the player does by hand; both casts read in the fight won on 22 Dec).
///   "elements": the element of the summon by grade, read from the level of the first spell it casts;
///   "kinds": { "945": 4, ... } — instead of "kind" and "elements": several summons, each with its own element (Sphincter Cell's turtles).
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>The grade of each monster that cast a spell, by the level of that spell.</summary>
    private readonly Dictionary<long, int> _castGrade = [];

    private void TrackBeside(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name == "GameFightStartingMessage")
        {
            _castGrade.Clear();
        }
        else if (name == "GameActionFightSpellCastMessage" && ToLong(fields["sourceId"]) is < 0 and var by && _summoned.Contains(by))
        {
            _castGrade.TryAdd(by, (int)ToLong(fields.GetValueOrDefault("spellLevel") ?? 0L));
        }
    }

    private IEnumerable<(long Boss, string Name, JsonElement Rule)> BesideRules() =>
        _monsters.Keys.Where(m => ActionsOf(_ruleOf.GetValueOrDefault(m)) is { } a && a.TryGetProperty("beside", out var b) && b.ValueKind == JsonValueKind.Object)
            .Select(m => (m, _ruleOf[m].Name, ActionsOf(_ruleOf[m])!.Value.GetProperty("beside"))).ToList();

    /// <summary>What the character can do in an element, for one AP: its best spell there, by the spell's figures and its own.</summary>
    private double StrengthIn(int element)
    {
        double best = 0;
        foreach (var spell in _spells.Keys)
        {
            if (spell == CaptureSpell || slot.SpellRules.GetValueOrDefault(spell) is { Enabled: false } || LevelOf(spell) is not { HitsEnemies: true } level)
            {
                continue;
            }

            var hits = level.Effects.Where(e => (e.Element == 5 ? BestElement() : e.Element) == element).Sum(e => (e.Min + Math.Max(e.Min, e.Max)) / 2.0);
            best = Math.Max(best, hits / Math.Max(1, ApCost(spell, level)));
        }

        return best * (100 + Stat(element switch { 2 => 15, 3 => 13, 4 => 14, _ => 10 }) + Stat(25)) / 100;
    }

    /// <summary>"keep": a summon whose effect on the boss ends with its own life (Sphincter Cell's turtles): not killed by an area spell while he is open.</summary>
    private bool KeepsItOpen(long monster) =>
        BesideRules().Any(r => r.Boss != monster && Long(r.Rule, "keep") > 0 && r.Rule.TryGetProperty("kinds", out var kinds)
            && kinds.TryGetProperty(_kindOf.GetValueOrDefault(monster).ToString(System.Globalization.CultureInfo.InvariantCulture), out _));

    /// <summary>What it is worth to have the boss on each cell when its side has played: the cells beside a summon that acts then, by element.</summary>
    private Dictionary<int, double> OpeningCells(JsonElement rule)
    {
        var worth = new Dictionary<int, double>();
        foreach (var (summon, value) in OpeningSummons(rule))
        {
            foreach (var cell in Beside(_monsters[summon]))
            {
                worth[cell] = Math.Max(worth.GetValueOrDefault(cell), value);
            }
        }

        return worth;
    }

    /// <summary>The summons that act right after the boss' next turn, with what their element is worth to the character.</summary>
    private List<(long Summon, double Worth)> OpeningSummons(JsonElement rule, int early = 0)
    {
        var kinds = rule.TryGetProperty("kinds", out var listed) ? listed.EnumerateObject().ToDictionary(k => long.Parse(k.Name, System.Globalization.CultureInfo.InvariantCulture), k => k.Value.GetInt32()) : null;
        var elements = kinds?.Values.ToArray() ?? Longs(rule, "elements").Select(e => (int)e).ToArray();
        var strength = elements.Distinct().ToDictionary(e => e, StrengthIn);
        var most = Math.Max(0.01, strength.Values.DefaultIfEmpty(0).Max());
        var found = new List<(long, double)>();
        foreach (var summon in _monsters.Keys)
        {
            // Its next turn comes right after the boss' own.
            var kind = _kindOf.GetValueOrDefault(summon);
            if ((kinds is null ? kind != Long(rule, "kind") : !kinds.ContainsKey(kind)) || _monsterTurns.GetValueOrDefault(summon) + 1 + early < Long(rule, "ripe"))
            {
                continue;
            }

            var grade = _castGrade.GetValueOrDefault(summon);
            var value = kinds is not null ? strength[kinds[kind]] / most : grade >= 1 && grade <= elements.Length ? strength[elements[grade - 1]] / most : 0;
            // After some turns without the right element, a lesser one will do: it opens the boss all the same.
            if (value >= (_waitingTurns >= 6 ? 0.08 : 0.25))
            {
                found.Add((summon, value));
            }
        }

        return found;
    }

    private static IEnumerable<int> Beside(int cell)
    {
        var (x, y) = Pathfinder.Coords(cell);
        return Pathfinder.FightSteps.Select(s => Pathfinder.CellAt(x + s.Item1, y + s.Item2)).Where(c => c >= 0);
    }

    /// <summary>Carries a summon about to act and throws it beside the boss, when someone can then stay beside him so that he does not walk off.</summary>
    private async Task ThrowBesideAsync()
    {
        foreach (var (boss, name, rule) in BesideRules())
        {
            if (!_inFight || _myCell < 0 || CanHurtNow(boss) || !rule.TryGetProperty("throws", out var throws) || !_monsters.TryGetValue(boss, out var at) || OpeningCells(rule).ContainsKey(at))
            {
                continue;
            }

            foreach (var one in throws.EnumerateObject())
            {
                // One point to carry, one to throw.
                if (!int.TryParse(one.Name, out var spell) || !_spells.ContainsKey(spell) || _stateRefused.Contains(spell) || _apLeft < 2)
                {
                    continue;
                }

                var range = one.Value.GetInt32();
                var floor = WalkableNow();
                var (depth, previous) = Reach(_myCell, ChallengeMp(MpLeft));
                var mateBeside = _allies.Any(a => a.Key > 0 && a.Key != _me && Distance(a.Value, at) == 1);
                var mateNear = _allies.Any(a => a.Key > 0 && a.Key != _me && Distance(a.Value, at) <= 8);
                (double Worth, long Lifted, int From, int To)? best = null;
                foreach (var (summon, value) in OpeningSummons(rule).Where(o => CanShift(o.Summon, Shift.Carry)))
                {
                    var stands = Beside(_monsters[summon]).Where(depth.ContainsKey).ToList();
                    foreach (var from in stands)
                    {
                        var after = Reach(from, ChallengeMp(MpLeft) - depth[from]).Depth;
                        foreach (var to in Beside(at).Where(c => c != from && FreeCell(c, floor) && InLine(from, c) && Distance(from, c) <= range))
                        {
                            // He stays only beside a character: this one after the throw, or the other.
                            var stays = mateBeside || after.Keys.Any(c => c != to && Distance(c, at) == 1);
                            var worth = value * (stays ? 1 : mateNear ? 0.4 : 0.1) - (depth[from] * 0.001);
                            if (worth > 0.05 && (best is null || worth > best.Value.Worth))
                            {
                                best = (worth, summon, from, to);
                            }
                        }
                    }
                }

                if (CanShift(boss, Shift.Carry))
                {
                    // Or the other way round: the boss itself, thrown beside the summon.
                    var landings = OpeningCells(rule);
                    foreach (var from in Beside(at).Where(depth.ContainsKey))
                    {
                        var after = Reach(from, ChallengeMp(MpLeft) - depth[from]).Depth;
                        foreach (var (to, value) in landings.Where(l => l.Key != from && FreeCell(l.Key, floor) && InLine(from, l.Key) && Distance(from, l.Key) <= range))
                        {
                            var stays = _allies.Any(a => a.Key > 0 && a.Key != _me && Distance(a.Value, to) == 1) || after.Keys.Any(c => c != to && Distance(c, to) == 1);
                            var worth = value * (stays ? 1 : mateNear ? 0.4 : 0.1) - (depth[from] * 0.001);
                            if (worth > 0.05 && (best is null || worth > best.Value.Worth))
                            {
                                best = (worth, boss, from, to);
                            }
                        }
                    }
                }

                if (best is not { } plan)
                {
                    continue;
                }

                if (plan.From != _myCell)
                {
                    var path = new List<int>();
                    for (var c = plan.From; c != _myCell && previous.ContainsKey(c); c = previous[c])
                    {
                        path.Add(c);
                    }

                    path.Reverse();
                    await WalkAsync(path, (int)MpLeft);
                }

                if (!_inFight || _myCell != plan.From || !_monsters.TryGetValue(plan.Lifted, out var lifted))
                {
                    return;
                }

                log($"BOSS {name}: carrying {(plan.Lifted == boss ? "it" : "a summon")} from {lifted} to throw it at {plan.To}, so that they stand side by side ({plan.Worth:0.00})");
                if (!await CastAsync(spell, lifted))
                {
                    return;
                }

                // Never left in the hands: elsewhere when the wanted cell is refused.
                var others = Enumerable.Range(0, 560).Where(c => c != plan.To && FreeCell(c, floor) && InLine(_myCell, c) && Distance(_myCell, c) <= range).OrderBy(c => Distance(c, at)).Take(2);
                foreach (var to in others.Prepend(plan.To))
                {
                    if (!_inFight || await CastAsync(spell, to))
                    {
                        break;
                    }
                }

                DrainFightEvents();
                return;
            }
        }
    }

    /// <summary>
    /// Where to end the turn while nothing opens the boss: further than he can walk, since his blows from the next cell are the ones that kill
    /// (3 or 4 a turn), and as near as that allows to the summon of the right element that acts soonest.
    /// </summary>
    private int WaitingSpot(JsonElement rule, int bossCell, List<int> spots, HashSet<int> walls, bool[]? floor)
    {
        var steps = new Dictionary<int, int> { [bossCell] = 0 };
        var before = new Dictionary<int, int>();
        var queue = new Queue<int>([bossCell]);
        while (queue.TryDequeue(out var cell))
        {
            foreach (var next in Beside(cell))
            {
                if ((next == _myCell || !walls.Contains(next)) && (floor is null || floor[next]) && steps.TryAdd(next, steps[cell] + 1))
                {
                    before[next] = cell;
                    queue.Enqueue(next);
                }
            }
        }

        var mp = Long(rule, "mp");
        var coming = OpeningSummons(rule, (int)Long(rule, "ripe")).Select(o => (Cell: _monsters[o.Summon], Turns: Math.Max(0, (int)Long(rule, "ripe") - 1 - _monsterTurns.GetValueOrDefault(o.Summon)))).ToList();
        var ripe = coming.Where(c => c.Turns == 0).Select(c => c.Cell).ToList();
        var mates = _allies.Where(a => a.Key > 0 && a.Key != _me).Select(a => a.Value).ToList();

        // Once a summon can open him, he must be led to it: he walks beside the nearest character. Fleeing him then drew him away from it
        // turn after turn (test client: a ripe barrel never used in 14 turns).
        double Lead(int cell)
        {
            var goal = mates.Append(cell).SelectMany(Beside).Where(steps.ContainsKey).OrderBy(c => steps[c]).Cast<int?>().FirstOrDefault() ?? bossCell;
            var contact = steps[goal] <= mp && Distance(goal, cell) == 1;
            while (steps[goal] > mp)
            {
                goal = before[goal];
            }

            var life = _hp.GetValueOrDefault(_me);
            var risk = !contact ? 0 : life > 0 && life < 0.4 * Math.Max(1, _fullLife) ? 1200 : 200;
            return (60 * ripe.Min(r => Distance(goal, r))) + (15 * ripe.Min(r => Distance(cell, r))) + risk;
        }

        // Who can throw one of them waits near it, not beside it: the boss comes to the character, and both are then at hand.
        var thrower = rule.TryGetProperty("throws", out var throws) && throws.EnumerateObject().Any(t => int.TryParse(t.Name, out var spell) && _spells.ContainsKey(spell) && !_stateRefused.Contains(spell));
        double Shadow(int cell)
        {
            var near = ripe.Min(r => (40.0 * Math.Abs(Distance(cell, r) - 3)) + (Distance(cell, r) <= 1 ? 200 : 0) + (10 * Distance(r, bossCell)));
            var life = _hp.GetValueOrDefault(_me);
            var weak = life > 0 && life < 0.4 * Math.Max(1, _fullLife);
            return near + (10 * Math.Max(0, Distance(cell, bossCell) - 6)) + (weak && steps.GetValueOrDefault(cell, 30) <= mp + 1 ? 300 : 0);
        }

        double Cost(int cell)
        {
            if (ripe.Count > 0 && thrower && Long(rule, "keep") > 0)
            {
                return Shadow(cell);
            }

            if (ripe.Count > 0)
            {
                return Lead(cell);
            }

            var far = steps.GetValueOrDefault(cell, 30);
            var cost = (far <= mp + 1 ? 1500 : 0) + (25 * Math.Max(0, 12 - far));
            // A dead end: he would stand in the only way out.
            cost += Beside(cell).Count(c => floor is null || floor[c]) <= 1 ? 600 : 0;
            return cost + (coming.Count == 0 ? 0 : coming.Min(c => (60.0 / (1 + c.Turns) * Distance(cell, c.Cell)) + (120 * c.Turns)));
        }

        return spots.Count == 0 ? _myCell : spots.OrderBy(Cost).First();
    }

    private static bool InLine(int a, int b)
    {
        var ((ax, ay), (bx, by)) = (Pathfinder.Coords(a), Pathfinder.Coords(b));
        return a != b && Math.Abs(ax - bx) == Math.Abs(ay - by);
    }

    /// <summary>
    /// The boss stands in the only way out of where the character is: pushed back, else it would take his blows there for the whole fight
    /// (seen in the test client: a companion in a dead end did nothing for ten turns).
    /// </summary>
    private async Task PushOutOfTheWayAsync()
    {
        foreach (var (boss, name, rule) in BesideRules())
        {
            for (var push = 1; push <= 2 && _inFight && _myCell >= 0 && MpLeft > 0 && !CanHurtNow(boss) && CanShift(boss, Shift.Push) && _monsters.TryGetValue(boss, out var at) && Distance(_myCell, at) == 1; push++)
            {
                var floor = WalkableNow();
                if (Reach(_myCell, MpLeft).Depth.Count > 4 || !rule.TryGetProperty("pushes", out var pushes))
                {
                    return;
                }

                var spell = pushes.EnumerateObject().Where(p => int.TryParse(p.Name, out var id) && _spells.ContainsKey(id) && PushedTo(at, _myCell, p.Value.GetInt32(), floor) != at && CastableNow(id, _myCell, at))
                    .Select(p => int.Parse(p.Name, System.Globalization.CultureInfo.InvariantCulture)).FirstOrDefault();
                if (spell == 0)
                {
                    return;
                }

                log($"BOSS {name}: it closes the only way out of {_myCell}, pushed back");
                if (!await CastAsync(spell, at))
                {
                    return;
                }

                DrainFightEvents();
                if (_monsters.GetValueOrDefault(boss, -1) == at)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Pushes the boss next to one of its summons, when someone can then stay beside it so that it does not walk off.</summary>
    private async Task PushBesideAsync()
    {
        foreach (var (boss, name, rule) in BesideRules())
        {
            for (var push = 1; push <= 3 && _inFight && _monsters.ContainsKey(boss) && !CanHurtNow(boss) && CanShift(boss, Shift.Push); push++)
            {
                var worth = OpeningCells(rule);
                if (worth.ContainsKey(_monsters[boss]) || !rule.TryGetProperty("pushes", out var pushes))
                {
                    break;
                }

                var floor = WalkableNow();
                var (depth, _) = Reach(_myCell, MpLeft);
                if (!await GoAndCastAsync($"{name} push beside ({push})", origin =>
                {
                    if (!_monsters.TryGetValue(boss, out var at) || !depth.TryGetValue(origin, out var walked))
                    {
                        return null;
                    }

                    foreach (var one in pushes.EnumerateObject())
                    {
                        if (int.TryParse(one.Name, out var spell) && _spells.ContainsKey(spell) && PushedTo(at, origin, one.Value.GetInt32(), floor) is { } landing && worth.ContainsKey(landing)
                            && (_allies.Any(a => a.Key > 0 && Distance(a.Value, landing) == 1) || Reach(origin, MpLeft - walked).Depth.Keys.Any(c => Distance(c, landing) == 1))
                            && CastableNow(spell, origin, at))
                        {
                            return (spell, at);
                        }
                    }

                    return null;
                }))
                {
                    break;
                }

                DrainFightEvents();
            }
        }
    }

    private bool CastableNow(int spell, int origin, int cell) =>
        LevelOf(spell) is { } wanted && DamageSpell(origin, cell, level => ReferenceEquals(level, wanted) || level.Equals(wanted)) is { } found && found.Spell == spell;

    /// <summary>Where a push of so many cells from <paramref name="origin"/> leaves a fighter, or null when they are not in line.</summary>
    private int? PushedTo(int from, int origin, int cells, bool[]? floor)
    {
        var ((fx, fy), (ox, oy)) = (Pathfinder.Coords(from), Pathfinder.Coords(origin));
        int dx = fx - ox, dy = fy - oy;
        if (dx == 0 || Math.Abs(dx) != Math.Abs(dy))
        {
            return null;
        }

        var at = from;
        for (var i = 1; i <= cells; i++)
        {
            var next = Pathfinder.CellAt(fx + (Math.Sign(dx) * i), fy + (Math.Sign(dy) * i));
            if (next < 0 || next == origin || !(FreeCell(next, floor) || next == _myCell))
            {
                break;
            }

            at = next;
        }

        return at;
    }

    /// <summary>
    /// Before the turn ends: to the cell that brings the boss next to one of its summons, or keeps it there. True when the character is
    /// where it should be, and must not walk away for its safety.
    /// </summary>
    private async Task<bool> StandForOpeningAsync()
    {
        // Who is to be led, and onto which cells: a boss beside its summons, or a summon onto the team's own ground (FightBot.Grounds.cs).
        var led = BesideRules().Select(r => (r.Boss, r.Name, r.Rule, Worth: OpeningCells(r.Rule), Itself: true))
            .Concat(GroundRules().Where(r => FullyShielded(r.Boss)).SelectMany(r => _monsters.Keys.Where(m => _kindOf.GetValueOrDefault(m) == Long(r.Rule, "kind"))
                .Select(m => (m, r.Name, r.Rule, GroundOf(r.Rule).ToDictionary(c => c, _ => 1.0), false)))).ToList();
        foreach (var (boss, name, rule, worth, itself) in led)
        {
            if (!_inFight || _myCell < 0 || _diedThisFight || !_monsters.TryGetValue(boss, out var bossCell))
            {
                continue;
            }

            var mates = _allies.Where(a => a.Key > 0 && a.Key != _me).Select(a => a.Value).ToList();
            var walls = _monsters.Where(m => m.Key != boss).Select(m => m.Value).Concat(_fightBlocked).Concat(_allies.Values).ToHashSet();
            var floor = WalkableNow();
            var (depth, previous) = Reach(_myCell, ChallengeMp(MpLeft));

            // The boss' steps to every cell, the character left out: near enough to rule out what is too far, then checked with it in the way.
            double Chance(int me)
            {
                var team = mates.Append(me).ToList();
                if (team.Any(c => Distance(c, bossCell) == 1))
                {
                    return worth.GetValueOrDefault(bossCell);
                }

                var steps = new Dictionary<int, int> { [bossCell] = 0 };
                var queue = new Queue<int>([bossCell]);
                var (first, sum, count) = (int.MaxValue, 0.0, 0);
                while (queue.TryDequeue(out var cell) && steps[cell] <= Math.Min(first, (int)Long(rule, "mp")))
                {
                    if (team.Any(c => Distance(c, cell) == 1))
                    {
                        (first, sum, count) = (steps[cell], sum + worth.GetValueOrDefault(cell), count + 1);
                        continue;
                    }

                    foreach (var next in Beside(cell))
                    {
                        if (next != me && !walls.Contains(next) && (floor is null || floor[next]) && steps.TryAdd(next, steps[cell] + 1))
                        {
                            queue.Enqueue(next);
                        }
                    }
                }

                return count == 0 ? 0 : sum / count;
            }

            // Beside a barrel that acts, the character loses the same resistance: only when nothing else brings the boss there.
            var spots = depth.Keys.Where(c => !_hazards.Contains(c)).Select(c => (Cell: c, Worth: Chance(c) * (worth.ContainsKey(c) ? 0.5 : 1) * Math.Max(0.4, 1 - (0.1 * PulledOntoGround(c))))).ToList();
            var (spot, value) = spots.OrderByDescending(s => s.Worth).ThenBy(s => depth[s.Cell]).FirstOrDefault((_myCell, 0));
            if (value <= 0.05 && (!itself || !NothingToHurt()))
            {
                continue;
            }

            if (value <= 0.05)
            {
                // Not this turn: out of his reach, near the summon that will open him. He follows the characters, so he comes to it by himself.
                spot = WaitingSpot(rule, bossCell, spots.Select(s => s.Cell).ToList(), walls, floor);
            }

            if (spot != _myCell)
            {
                var path = new List<int>();
                for (var c = spot; c != _myCell && previous.ContainsKey(c); c = previous[c])
                {
                    path.Add(c);
                }

                path.Reverse();
                log($"BOSS {name}: to {spot} so that it comes beside {(value > 0.05 ? $"a summon that opens it ({value:0.00})" : "one of them later")}, from {_myCell}");
                await WalkAsync(path, (int)MpLeft);
            }
            else if (value > 0.05)
            {
                log($"BOSS {name}: staying at {spot}, it is brought beside a summon that opens it ({value:0.00})");
            }

            return true;
        }

        return false;
    }
}
