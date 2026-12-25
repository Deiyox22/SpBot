using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Bosses opened by blows that take no life, or by a death at the right place (Deixa's lost fights of 22 to 24 Dec, read again with the game's data).
/// Keys of "actions" in data/monster-rules.json:
///   "fill": { "below": 21, "done": 2699, "by": [ { "kind": K, "melee": true, "first": S, "last": S+9 }, ... ] }
///       L'Éternel Conflit cannot go under 20 % of its life until its two counters are full: a hit from afar on Bonraphin and a hit in melee
///       on Brâklotin add one each (no life lost is needed). Once that low, its two diablotins are struck and not killed;
///   "finishBeside": { "state": 74 }
///       Grolloum: a Zombi that dies on one of the 4 cells beside him takes his invulnerability off for a turn;
///   "throwOnto": { "mark": 8145, "need": 3 }
///       Tal Kasha: a monster killed comes back and leaves a glyph (8145) under it; after three of her turns begun on the glyphs of three
///       monsters she loses her invulnerability for good. Karcham throws her there;
///   "phases": { "child": K, "steps": [ { "state": S, "armed": A, "element": E }, ... ] }
///       Croqueleur: struck in the element of its state, then moved, it brings a Pépite; the fourth Pépite's death kills it.
/// </summary>
internal sealed partial class FightBot
{
    private static JsonElement? Part(JsonElement? actions, string key) =>
        actions is { } a && a.TryGetProperty(key, out var part) && part.ValueKind == JsonValueKind.Object ? part : null;

    private static IEnumerable<JsonElement> Parts(JsonElement rule, string key) =>
        rule.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    /// <summary>The "fill" rule of <paramref name="boss"/> while it applies: at the bottom of its life, its counters not full yet.</summary>
    private JsonElement? Filling(long boss) =>
        Part(ActionsOf(_ruleOf.GetValueOrDefault(boss)), "fill") is { } fill && !HasState(boss, Long(fill, "done")) && FullLife(boss) is var full and > 0
            && _hp.TryGetValue(boss, out var life) && life * 100 <= full * Long(fill, "below") ? fill : null;

    private int Count(long boss, JsonElement by)
    {
        var first = Long(by, "first");
        return StatesOn.Where(s => s.Target == boss && s.State >= first && s.State <= Long(by, "last")).Select(s => (int)(s.State - first) + 1).DefaultIfEmpty(0).Max();
    }

    /// <summary>A monster the planner leaves alone because of these rules: a diablotin that fills the boss, the boss that can lose no more life.</summary>
    private bool KeptForFilling(long monster)
    {
        foreach (var boss in _monsters.Keys)
        {
            if (Filling(boss) is { } fill && (boss == monster || Parts(fill, "by").Any(b => Long(b, "kind") == _kindOf.GetValueOrDefault(monster))))
            {
                return true;
            }
        }

        return false;
    }

    private async Task FillAsync(long boss, string name)
    {
        for (var blow = 0; blow < 12 && _inFight && _myCell >= 0 && _apLeft > 1 && Filling(boss) is { } fill; blow++)
        {
            var struck = false;
            foreach (var by in Parts(fill, "by").Where(b => Count(boss, b) < Long(b, "last") - Long(b, "first") + 1).OrderBy(b => Count(boss, b)).ToList())
            {
                var melee = Flag(by, "melee");
                foreach (var one in _monsters.Keys.Where(m => _kindOf.GetValueOrDefault(m) == Long(by, "kind")).ToList())
                {
                    struck = await GoAndCastAsync($"{name} counter {(melee ? "melee" : "range")} {blow}", origin =>
                        _monsters.TryGetValue(one, out var at) && (Distance(origin, at) <= 1) == melee && DamageSpell(origin, at, level => !level.Pushes) is { } spell ? (spell.Spell, at) : null);
                    if (struck)
                    {
                        break;
                    }
                }

                if (struck)
                {
                    break;
                }
            }

            if (!struck)
            {
                log($"BOSS {name}: counters at {string.Join(" and ", Parts(fill, "by").Select(b => Count(boss, b)))}, no more blow for them this turn");
                return;
            }

            DrainFightEvents();
        }
    }

    /// <summary>Whether <paramref name="monster"/> must not die where it stands: it would open the boss beside it.</summary>
    private bool DiesElsewhere(long monster)
    {
        foreach (var (boss, at) in _monsters)
        {
            if (boss != monster && Part(ActionsOf(_ruleOf.GetValueOrDefault(boss)), "finishBeside") is { } rule && FullyShielded(boss) && HasState(monster, Long(rule, "state")))
            {
                return Distance(at, _monsters[monster]) != 1;
            }
        }

        return false;
    }

    /// <summary>The damage spells of the character that push what they are cast on, with how many cells.</summary>
    private List<(int Spell, int Cells)> MyPushes()
    {
        var found = new List<(int, int)>();
        foreach (var (spell, grade) in _spells)
        {
            // An area spell pushes from its centre: cast on the fighter itself it does not move it.
            if (LevelOf(spell) is { Pushes: true, HitsEnemies: true } level && level.Effects.All(e => e.Radius == 0)
                && Utility().TryGetValue(spell, out var grades) && (grades.GetValueOrDefault(grade) ?? grades.Values.Last()) is { Push: > 0 } utility)
            {
                found.Add((spell, utility.Push));
            }
        }

        return found;
    }

    /// <summary>Who was carried in which round: the game allows it once a turn for each target.</summary>
    private readonly HashSet<(long Who, int Round)> _lifted = [];

    /// <summary>Whether a push from this spell would kill the fighter before it moves it.</summary>
    private bool PushKills(int spell, long who) =>
        !FullyShielded(who) && _hp.TryGetValue(who, out var life) && LevelOf(spell) is { } level && Damage(spell, level, who, 0) * 1.4 >= life;

    /// <summary>
    /// Brings one of these fighters onto one of its cells: carried and thrown (Karcham: 1 AP and 1 AP, four cells in line, over anything), else
    /// pushed; when no cast gets it there, as near as one can. True once one of them is there.
    /// </summary>
    private async Task<bool> BringAsync(string what, Func<List<(long Who, HashSet<int> Goals)>> wants)
    {
        var pushes = MyPushes();
        for (var step = 1; step <= 4 && _inFight && _myCell >= 0; step++)
        {
            var want = wants().Where(w => w.Goals.Count > 0 && _monsters.ContainsKey(w.Who)).ToList();
            if (want.Count == 0)
            {
                return false;
            }

            if (want.Any(w => w.Goals.Contains(_monsters[w.Who])))
            {
                return true;
            }

            var floor = WalkableNow();
            var (depth, previous) = Reach(_myCell, ChallengeMp(MpLeft));
            var thrower = ThrowSpells.Where(t => _spells.ContainsKey(t.Key) && !_stateRefused.Contains(t.Key) && slot.SpellRules.GetValueOrDefault(t.Key) is not { Enabled: false }).Select(t => (Spell: t.Key, Range: t.Value)).FirstOrDefault();
            (int Far, int Cost, long Who, int Spell, int From, int To)? best = null;
            void Offer(int far, int cost, long who, int spell, int from, int to)
            {
                if (best is not { } b || far < b.Far || (far == b.Far && cost < b.Cost))
                {
                    best = (far, cost, who, spell, from, to);
                }
            }

            foreach (var (who, goals) in want)
            {
                var at = _monsters[who];
                var now = goals.Min(g => Distance(g, at));
                if (thrower.Spell > 0 && _apLeft >= 2 && !Carrying && CanShift(who, Shift.Carry) && !_lifted.Contains((who, _round)))
                {
                    foreach (var from in Beside(at).Where(depth.ContainsKey))
                    {
                        for (var to = 0; to < 560; to++)
                        {
                            if (to != from && Distance(from, to) <= thrower.Range && InLine(from, to) && (FreeCell(to, floor) || to == _myCell || to == at) && goals.Min(g => Distance(g, to)) is var far && far < now)
                            {
                                Offer(far, depth[from], who, thrower.Spell, from, to);
                            }
                        }
                    }
                }

                foreach (var (spell, cells) in CanShift(who, Shift.Push) ? pushes : [])
                {
                    foreach (var from in depth.Keys)
                    {
                        if (PushedTo(at, from, cells, floor) is { } to && to != at && goals.Min(g => Distance(g, to)) is var far && far < now && CastableNow(spell, from, at) && !PushKills(spell, who))
                        {
                            Offer(far, 100 + depth[from], who, spell, from, -1);
                        }
                    }
                }
            }

            if (best is { Far: > 0, To: >= 0 } && ThenPushed(want, thrower.Spell, thrower.Range, pushes, floor, depth) is { } better)
            {
                best = better;
            }

            if (best is not { } plan)
            {
                return false;
            }

            if (plan.From != _myCell)
            {
                var path = new List<int>();
                for (var c = plan.From; c != _myCell && previous.ContainsKey(c); c = previous[c])
                {
                    path.Add(c);
                }

                path.Reverse();
                if (!await WalkAsync(path, (int)MpLeft) || _myCell != plan.From)
                {
                    return false;
                }
            }

            if (!_inFight || !_monsters.TryGetValue(plan.Who, out var cell))
            {
                return false;
            }

            log($"BOSS {what}: {(plan.To >= 0 ? $"carrying {plan.Who} from {cell} to throw it at {plan.To}" : $"pushing {plan.Who} from {cell} with {plan.Spell}")}, {plan.Far} cell(s) from where it is wanted");
            if (plan.To < 0)
            {
                if (!await CastAsync(plan.Spell, cell))
                {
                    _badShots.Add((plan.Spell, _myCell, cell));
                    return false;
                }

                NoteCast(new CastPlan(plan.Spell, cell, ApCost(plan.Spell, LevelOf(plan.Spell)!), 0, [], plan.Who), LevelOf(plan.Spell)!);
            }
            else
            {
                _lifted.Add((plan.Who, _round));
                if (!await CastAsync(plan.Spell, cell))
                {
                    return false;
                }

                if (_inFight && !await CastAsync(plan.Spell, plan.To))
                {
                    await PutDownAsync();
                }
            }

            _lastBossAction = _round;
            DrainFightEvents();
        }

        return false;
    }

    /// <summary>The throw after which a push puts the fighter on the wanted cell, when no throw does it alone: counted as there.</summary>
    private (int Far, int Cost, long Who, int Spell, int From, int To)? ThenPushed(List<(long Who, HashSet<int> Goals)> want, int spell, int range, List<(int Spell, int Cells)> pushes, bool[]? floor, Dictionary<int, int> depth)
    {
        (int Far, int Cost, long Who, int Spell, int From, int To)? best = null;
        var walked = new Dictionary<int, List<(int Cell, int Steps)>>();
        foreach (var (who, goals) in want.Where(w => CanShift(w.Who, Shift.Carry) && CanShift(w.Who, Shift.Push) && !_lifted.Contains((w.Who, _round))))
        {
            foreach (var from in Beside(_monsters[who]).Where(depth.ContainsKey))
            {
                for (var to = 0; to < 560; to++)
                {
                    if (to == from || Distance(from, to) > range || !InLine(from, to) || !FreeCell(to, floor) || goals.Min(g => Distance(g, to)) > 4)
                    {
                        continue;
                    }

                    if (!walked.TryGetValue(from, out var next))
                    {
                        walked[from] = next = [.. Reach(from, ChallengeMp(MpLeft) - depth[from]).Depth.Select(d => (d.Key, d.Value))];
                    }

                    foreach (var (cell, steps) in next)
                    {
                        var cost = depth[from] + steps;
                        if (cell == to || (best is { } b && b.Cost <= cost))
                        {
                            continue;
                        }

                        foreach (var (push, cells) in pushes)
                        {
                            // Two AP go to the throw.
                            if (ApCost(push, LevelOf(push)!) + 2 <= _apLeft && PushedTo(to, cell, cells, floor) is { } end && goals.Contains(end) && CastableNow(push, cell, to) && !PushKills(push, who))
                            {
                                best = (0, cost, who, spell, from, to);
                                break;
                            }
                        }
                    }
                }
            }
        }

        return best;
    }

    /// <summary>The monsters whose mark of this spell waits for the boss, with its cell: each serves once.</summary>
    private List<(long Owner, int Cell)> MarksWaiting(long spell) =>
        [.. _enemyMarks.Where(m => m.Value.Spell == spell && m.Value.Cells.Count > 0 && _markOwner.ContainsKey(m.Key)).Select(m => (_markOwner[m.Key], m.Value.Cells.First()))];

    /// <summary>A monster not to kill: its glyph, which goes with it, is still to be used on the boss.</summary>
    private bool OwnsWantedMark(long monster)
    {
        foreach (var boss in _monsters.Keys)
        {
            if (boss != monster && Part(ActionsOf(_ruleOf.GetValueOrDefault(boss)), "throwOnto") is { } rule && FullyShielded(boss) && MarksWaiting(Long(rule, "mark")).Any(m => m.Owner == monster))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// A monster whose death brings nothing while the boss is shielded: it already gave its glyph, one each, and comes back every turn.
    /// </summary>
    private bool GaveItsMark(long monster) => _marked.Count > 0
        && _monsters.Keys.Any(b => b != monster && Part(ActionsOf(_ruleOf.GetValueOrDefault(b)), "throwOnto") is { } rule && _marked.Contains((monster, Long(rule, "mark"))) && FullyShielded(b));

    /// <summary>A monster that must not die now, not even at the edge of an area: its glyph is still to serve, or it is to die beside the boss.</summary>
    private bool MustLive(long monster) => OwnsWantedMark(monster) || DiesElsewhere(monster) || DiesOnGround(monster) || KeepsItOpen(monster) || KeptAsBody(monster);

    /// <summary>"finishBeside" and "throwOnto": puts the boss where its protection goes.</summary>
    private async Task PlaceBossesAsync()
    {
        await GroundsAsync();
        await TwoStatesAsync();
        foreach (var boss in _monsters.Keys.ToList())
        {
            if (!_inFight || _myCell < 0 || !_monsters.ContainsKey(boss) || !FullyShielded(boss) || ActionsOf(_ruleOf.GetValueOrDefault(boss)) is not { } actions)
            {
                continue;
            }

            var name = _ruleOf[boss].Name;
            if (Part(actions, "finishBeside") is { } beside)
            {
                List<(long, HashSet<int>)> Pairs()
                {
                    var pairs = new List<(long, HashSet<int>)>();
                    if (_monsters.TryGetValue(boss, out var at))
                    {
                        foreach (var zombi in _monsters.Where(m => m.Key != boss && HasState(m.Key, Long(beside, "state"))).ToList())
                        {
                            pairs.Add((zombi.Key, [.. Beside(at)]));
                            pairs.Add((boss, [.. Beside(zombi.Value)]));
                        }
                    }

                    return pairs;
                }

                await BringAsync($"{name} side by side", Pairs);
            }

            if (Part(actions, "throwOnto") is { } onto)
            {
                await BringAsync($"{name} onto a glyph", () => [(boss, MarksWaiting(Long(onto, "mark")).Select(m => m.Cell).ToHashSet())]);
            }
        }
    }

    /// <summary>"phases": once the others are dead, strikes the boss in the element of its state and moves it, until its Pépite comes out.</summary>
    private async Task PhasesAsync(long boss, string name, JsonElement actions)
    {
        if (Part(actions, "phases") is not { } rule || _monsters.Keys.Any(m => m != boss && _kindOf.GetValueOrDefault(m) != Long(rule, "child") && CanHurtNow(m)))
        {
            return;
        }

        for (var blow = 1; blow <= 5 && _inFight && _monsters.TryGetValue(boss, out _) && !_monsters.Keys.Any(m => _kindOf.GetValueOrDefault(m) == Long(rule, "child")); blow++)
        {
            if (Parts(rule, "steps").Where(s => HasState(boss, Long(s, "state"))).Cast<JsonElement?>().FirstOrDefault() is not { } step)
            {
                log($"BOSS {name}: its state is not known, nothing to strike it with");
                return;
            }

            var armed = HasState(boss, Long(step, "armed"));
            var elements = new HashSet<int> { (int)Long(step, "element") };
            var floor = WalkableNow();
            var pushes = MyPushes().Select(p => p.Spell).ToHashSet();
            bool Moves(int origin, int at) => PushedTo(at, origin, 1, floor) is { } to && to != at;
            var landed = await GoAndCastAsync($"{name} {(armed ? "push" : "element")} {blow}", origin =>
                _monsters.TryGetValue(boss, out var at) && (!armed || Moves(origin, at))
                && DamageSpell(origin, at, level => armed ? pushes.Any(p => LevelOf(p) is { } mine && mine.Equals(level)) : ElementsFit(level, elements)) is { } spell ? (spell.Spell, at) : null);
            if (!landed)
            {
                log($"BOSS {name}: no {(armed ? "push" : "blow in its element")} possible this turn");
                return;
            }

            DrainFightEvents();
        }
    }
}
