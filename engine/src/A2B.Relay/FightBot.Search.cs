namespace A2B.Relay;

/// <summary>
/// The turn search, in the manner of D3B's fight AI: a beam search over sequences of "walk, then cast", each judged by what it
/// kills and damages and by the danger of the cell it ends on. The bot plays the first step, then searches again from what the
/// server answered (so a refused cast or a monster that moved only changes the next search).
/// </summary>
internal sealed partial class FightBot
{
    private const int BeamWidth = 10;
    private const int SearchDepth = 6;
    private const int OriginsPerState = 6;
    private const int CastsPerOrigin = 3;
    private const double WinBonus = 50000;
    private const int SearchBudgetMs = 100;
    private const double WalkFirstCost = 500;
    private const double FinalWalkCost = 250;
    private const double LifeBackWorth = 1.5;

    private sealed record SearchState(int Cell, long Ap, long Mp, Dictionary<int, int> Counts, Dictionary<long, long> Hps, double Gain, IReadOnlyList<SearchStep> Steps, bool Final);

    private sealed record SearchStep(int Cell, CastPlan? Cast);

    /// <summary>The cells reachable with <paramref name="mp"/> steps (one MP per screen diagonal), with how far each is and the way there.</summary>
    private (Dictionary<int, int> Depth, Dictionary<int, int> Previous) Reach(int from, long mp)
    {
        var blocked = _monsters.Values.Concat(_fightBlocked).Concat(_allies.Values).ToHashSet();
        blocked.Remove(from);
        var floor = WalkableNow();
        var depth = new Dictionary<int, int> { [from] = 0 };
        var previous = new Dictionary<int, int> { [from] = -1 };
        var queue = new Queue<int>([from]);
        while (queue.Count > 0)
        {
            var cell = queue.Dequeue();
            if (depth[cell] >= mp)
            {
                continue;
            }

            var (x, y) = Pathfinder.Coords(cell);
            foreach (var (dx, dy) in Pathfinder.FightSteps)
            {
                var next = Pathfinder.CellAt(x + dx, y + dy);
                if (next < 0 || blocked.Contains(next) || depth.ContainsKey(next) || (floor is not null && !floor[next]))
                {
                    continue;
                }

                depth[next] = depth[cell] + 1;
                previous[next] = cell;
                queue.Enqueue(next);
            }
        }

        return (depth, previous);
    }

    private int AdjacentAlive(int cell, SearchState state) =>
        _monsters.Count(m => state.Hps.GetValueOrDefault(m.Key, long.MaxValue / 4) > 0 && Distance(cell, m.Value) <= 1);

    /// <summary>A push spell is worth more to a character stuck beside an enemy: pushed away, it can walk without being tackled.</summary>
    private double PushBonus(CastPlan plan, SearchState state)
    {
        if (AdjacentAlive(state.Cell, state) == 0 || LevelOf(plan.Spell) is not { Pushes: true })
        {
            return 0;
        }

        return plan.Score * 0.3;
    }

    /// <summary>The distance to shoot from: the farthest the character's main shooting spells reach.</summary>
    private int PreferredRange()
    {
        if (WantedRange > 0)
        {
            return WantedRange;
        }

        if (Zia)
        {
            return ZiaRange();
        }

        var reach = 0;
        var bonus = Math.Max(0, (int)Stat(19) - _rangePenalty);
        foreach (var spell in new[] { 32445, 32450 })
        {
            if (_spells.ContainsKey(spell) && LevelOf(spell) is { } level)
            {
                reach = Math.Max(reach, level.Range + (level.RangeBoostable ? bonus : 0));
            }
        }

        return reach > 0 ? Math.Clamp(reach, 4, 9) : 6;
    }

    private bool Cleared(SearchState state) => _monsters.Keys.All(m => state.Hps.GetValueOrDefault(m, long.MaxValue / 4) <= 0);

    /// <summary>
    /// Which sequences are worth continuing: the aim is to win in one turn, so damage and kills decide, with a little for the AP still to spend.
    /// The danger of the cell only matters where the turn ends (<see cref="Evaluate"/>): ranked by it, the safe cells pushed out the kills.
    /// </summary>
    private double Progress(SearchState state) => state.Gain + (200 * state.Ap) + (Cleared(state) ? WinBonus : 0) - OrderCost(state);

    /// <summary>The casts to try from a cell: the strongest ones, and the best one of each other spell.</summary>
    private static IEnumerable<CastPlan> PickCasts(IEnumerable<CastPlan> plans, Func<CastPlan, double> worth)
    {
        var ranked = plans.OrderByDescending(worth).ToList();
        return ranked.Take(CastsPerOrigin).Concat(ranked.Skip(CastsPerOrigin).DistinctBy(p => p.Spell).Take(CastsPerOrigin));
    }

    /// <summary>The character is a kiter: it shoots from as far as its spells reach and never goes to melee.</summary>
    private double Evaluate(SearchState state)
    {
        var alive = _monsters.Keys.Where(m => state.Hps.GetValueOrDefault(m, long.MaxValue / 4) > 0).ToList();
        var crowd = _monsters.Where(m => alive.Contains(m.Key)).Count(m => Distance(state.Cell, CellThen(m.Value)) <= 1);
        if (alive.Count == 0)
        {
            // The fight is won: where the character stands no longer matters, only how quickly it got there.
            return state.Gain + WinBonus - (30 * state.Steps.Count) - OrderCost(state);
        }

        var value = state.Gain - (30 * state.Steps.Count) - (Caution(alive) * Danger(state.Cell, alive) * Scale) - (Melee || WantsClose ? 0 : 300 * crowd) - OrderCost(state) - PlaceCost(state);
        if (alive.Count > 0)
        {
            var nearest = alive.Where(m => _monsters.ContainsKey(m)).Min(m => Distance(state.Cell, CellThen(_monsters[m])));
            value -= nearest > 2 || Melee || WantsClose ? 0 : Zia ? 600 : 4000;
            value -= WantedRange > 0 ? OffRange(nearest) : 60 * Math.Abs(nearest - PreferredRange());
        }

        return value;

        // A monster that swapped places with the character (Granduk, Nileza) stands where the character cast from, not under its feet:
        // counted at 0 cells, a hit on it was never worth the turn.
        int CellThen(int cell) => cell == state.Cell && state.Steps.LastOrDefault(s => s.Cast is not null) is { } last ? last.Cell : cell;
    }

    /// <summary>The cells worth casting from: where the character stands and the reachable cells best placed against the monsters.</summary>
    private List<int> PickOrigins(SearchState state, Dictionary<int, int> depth, bool wide)
    {
        var alive = _monsters.Where(m => state.Hps.GetValueOrDefault(m.Key, long.MaxValue / 4) > 0).Select(m => m.Value).ToList();
        var origins = new List<int> { state.Cell };
        if (alive.Count == 0)
        {
            return origins;
        }

        origins.AddRange(depth.Keys
            .Where(c => c != state.Cell && depth[c] <= state.Mp && alive.Min(m => Distance(c, m)) >= Nearest)
            .OrderBy(c => Math.Abs(alive.Min(m => Distance(c, m)) - PreferredRange()) + (0.4 * depth[c]))
            .Take(OriginsPerState));
        if (wide)
        {
            // While there is time every cell in reach is looked at, and those with the strongest shots join the list.
            origins.AddRange(depth.Keys
                .Where(c => c != state.Cell && depth[c] <= state.Mp && alive.Min(m => Distance(c, m)) >= Nearest && !origins.Contains(c))
                .Select(c => (Cell: c, Best: Plan(c, state.Ap, state.Counts, state.Hps).Select(p => p.Score).DefaultIfEmpty(0).Max()))
                .Where(c => c.Best > 0)
                .OrderByDescending(c => c.Best - (20 * depth[c.Cell]))
                .Take(OriginsPerState)
                .Select(c => c.Cell));
        }

        return origins;
    }

    /// <summary>The best sequence from a cell. Every reachable cell is looked at for the next cast until <paramref name="budgetMs"/> is spent.</summary>
    private SearchState FindBest(int from, long ap, long mp, int budgetMs)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var start = new SearchState(from, ap, ChallengeMp(mp), new Dictionary<int, int>(_castCount), new Dictionary<long, long>(_hp), 0, [], false);
        var best = start;
        var bestValue = Evaluate(start);
        var beam = new List<SearchState> { start };
        for (var level = 0; level < SearchDepth && beam.Count > 0; level++)
        {
            var next = new List<SearchState>();
            foreach (var state in beam)
            {
                // Leaving a cell beside enemies costs AP and MP (they tackle): measured, a character beside one enemy lost half of both
                // on its first step. So a cast from where it stands is often better than walking away.
                var beside = AdjacentAlive(state.Cell, state);
                var kept = Math.Pow(0.5, beside);
                var apMoved = state.Ap - (long)Math.Round(state.Ap * (1 - kept));
                var mpMoved = state.Mp - (long)Math.Round(state.Mp * (1 - kept));
                var (depth, previous) = Reach(state.Cell, beside > 0 ? mpMoved : state.Mp);
                foreach (var origin in PickOrigins(state with { Mp = beside > 0 ? mpMoved : state.Mp }, depth, state.Steps.Count == 0 || clock.ElapsedMilliseconds < budgetMs))
                {
                    var moving = origin != state.Cell;
                    var here = moving ? state with { Ap = apMoved, Mp = mpMoved } : state;
                    foreach (var plan in PickCasts(Plan(origin, here.Ap, state.Counts, state.Hps).Where(ChallengeAllows), p => p.Score + PushBonus(p, state)))
                    {
                        next.Add(Extend(here, origin, moving ? depth[origin] : 0, plan));
                    }
                }

                // Ending the sequence by walking to the safest cell in reach, or to the distance the player wants.
                var standing = WantedRange > 0 ? _monsters.Where(m => state.Hps.GetValueOrDefault(m.Key, long.MaxValue / 4) > 0).Select(m => m.Value).ToList() : [];
                var safest = depth.Keys.OrderBy(c => Danger(c, _monsters.Keys.Where(m => state.Hps.GetValueOrDefault(m, long.MaxValue / 4) > 0)) + (100 * depth[c]) + (WantedRange > 0 && standing.Count > 0 ? OffRange(standing.Min(m => Distance(c, m))) : 0)).First();
                if (safest != state.Cell)
                {
                    var moved = state with { Cell = safest, Ap = apMoved, Mp = mpMoved - depth[safest], Gain = state.Gain - FinalWalkCost - (40 * depth[safest]), Steps = [.. state.Steps, new SearchStep(safest, null)], Final = true };
                    var movedValue = Evaluate(moved);
                    if (movedValue > bestValue + 20)
                    {
                        best = moved;
                        bestValue = movedValue;
                    }
                }
            }

            beam = next.OrderByDescending(Progress)
                .DistinctBy(s => (s.Cell, s.Ap, string.Join(',', _monsters.Keys.Select(m => s.Hps.GetValueOrDefault(m, -1)))))
                .Take(BeamWidth)
                .ToList();
            foreach (var state in beam)
            {
                var value = Evaluate(state);
                if (value > bestValue + 20)
                {
                    best = state;
                    bestValue = value;
                }
            }
        }

        return best;
    }

    /// <summary>
    /// A monster still on the field is alive, whatever the bot counted (21 Dec, 10:57: a Dragoeuf Charbon counted at 0 life was left alone for
    /// four turns): it is given a little life back, enough to be worth a cast. The death always comes before the end of the cast's sequence.
    /// </summary>
    private void ReviveCounted()
    {
        foreach (var monster in _monsters.Keys.Where(m => _hp.TryGetValue(m, out var left) && left <= 0).ToList())
        {
            _hp[monster] = Math.Max(100, _hpFull.GetValueOrDefault(monster) / 10);
            log($"LIFE {NameOf(monster)} ({monster}) was counted dead but still stands: aiming at it again");
        }
    }

    /// <summary>Searches the turn and returns the first step of the best sequence, or null when ending the turn now is best.</summary>
    private SearchStep? SearchTurn()
    {
        _threat.Clear();
        ReviveCounted();
        _mustClose = OnlyInMelee();
        var best = FindBest(_myCell, _apLeft, MpLeft, _castCount.Count == 0 ? SearchBudgetMs : SearchBudgetMs / 4);

        // With nothing cast yet and nothing in reach, hiding would never end the fight: close in instead.
        if (best.Steps.Any(s => s.Cast is not null) || (_castCount.Count > 0 && best.Steps.Count > 0))
        {
            if (_castCount.Count == 0)
            {
                var casts = best.Steps.Count(s => s.Cast is not null);
                var left = _monsters.Keys.Count(m => best.Hps.GetValueOrDefault(m, long.MaxValue / 4) > 0);
                log(left == 0 ? $"plan: win this turn in {casts} casts" : $"plan: {casts} casts, {left} of {_monsters.Count} monsters left");
            }

            TellPlan(best);
            return best.Steps[0];
        }

        // Nothing can be cast from anywhere in reach, and standing still is no better: close in on the nearest monster as far as the MP allow.
        var hunted = _monsters.Where(m => _hp.GetValueOrDefault(m.Key, long.MaxValue / 4) > 0).Select(m => m.Value).ToList();
        if (_castCount.Count > 0 || hunted.Count == 0 || ChallengeMp(MpLeft) <= 0 || _myCell < 0)
        {
            return null;
        }

        if (!_tryAnyway && NothingToHurt() && !BossWantsMeNear())
        {
            // Walking up to monsters that cannot be hurt only brings their blows.
            log("no monster can be hurt now: not closing in");
            return null;
        }

        var (reach, _) = Reach(_myCell, MpLeft);
        if (!_tryAnyway && !BossWantsMeNear() && _monsters.Where(m => !OutOfHarm(m.Key)).Select(m => m.Value).ToList() is { Count: > 0 } open && open.Count < hunted.Count)
        {
            // Those that can be hurt, not the protected ones beside it: it stayed where it was, "one cell from the nearest enemy".
            hunted = open;
        }

        var now = hunted.Min(m => Distance(_myCell, m));

        // The way to the enemy may lead away from it (walls, crates): count the steps along the floor, not the straight distance.
        var floor = WalkableNow();
        var steps = new Dictionary<int, int>();
        var queue = new Queue<int>();
        foreach (var monsterCell in hunted)
        {
            steps[monsterCell] = 0;
            queue.Enqueue(monsterCell);
        }

        while (queue.Count > 0)
        {
            var cell = queue.Dequeue();
            var (x, y) = Pathfinder.Coords(cell);
            foreach (var (dx, dy) in Pathfinder.FightSteps)
            {
                var next = Pathfinder.CellAt(x + dx, y + dy);
                if (next < 0 || steps.ContainsKey(next) || (floor is not null && !floor[next]))
                {
                    continue;
                }

                steps[next] = steps[cell] + 1;
                queue.Enqueue(next);
            }
        }

        // Never to melee: stay at least 4 cells from every enemy.
        var fromHere = steps.GetValueOrDefault(_myCell, int.MaxValue);
        var candidate = reach.Keys
            .Where(c => steps.ContainsKey(c) && hunted.Min(m => Distance(c, m)) >= (Zia || WantsClose ? 1 : 4))
            .OrderBy(c => steps[c])
            .ThenBy(c => reach[c])
            .Cast<int?>()
            .FirstOrDefault();
        if (candidate is { } target && steps[target] < fromHere)
        {
            log($"no spell reaches from here: closing in along the way ({fromHere} steps from the enemy, {steps[target]} after this walk)");
            return new SearchStep(target, null);
        }

        log($"no spell reaches and no way closer ({now} cells from the nearest enemy, {fromHere} steps by the floor)");
        return null;
    }

    private SearchState Extend(SearchState state, int origin, int walked, CastPlan plan)
    {
        var hps = new Dictionary<long, long>(state.Hps);
        double gain = state.Gain;
        foreach (var (monster, expected) in plan.Estimates)
        {
            var before = hps.GetValueOrDefault(monster, long.MaxValue / 4);
            if (before <= 0)
            {
                continue;
            }

            // The monster's priority (monster-rules.json) and a boss's "killFirst" weigh here as in the planner: until 21 Dec the search
            // counted every point of damage alike, and the character spread its casts on Nileza's guards instead of the boss.
            var wish = SpellWish(plan.Spell);
            var weight = (_ruleOf.TryGetValue(monster, out var rule) ? rule.Priority : 1) * KillFirstFactor(monster);
            var after = Math.Max(0, before - (long)expected);
            gain += Math.Min(before, (long)expected) * Scale * weight * wish * FocusFactor(monster, before);
            if (after == 0)
            {
                gain += 3000 * weight * KillFactor;
            }

            hps[monster] = after;
        }

        // Life taken back when it runs low is worth more than the same damage.
        gain += LifeBackWorth * plan.Back * Scale;

        if (walked > 0)
        {
            // Only the cell the turn ends on is dangerous, and the character can walk there after its casts: walking before one must bring
            // clearly more damage. It never costs more than half of what the cast does, so that a far target is still worth the walk.
            // The more AP are left the more it costs: the casts that need no walk come first.
            gain -= Math.Min(WalkFirstCost + (60 * walked) + (25 * state.Ap), (gain - state.Gain) / 2);
        }

        var counts = new Dictionary<int, int>(state.Counts);
        CountCast(counts, plan);

        // Hitting a Granduk teleports the character onto its cell: that is where it stands after the cast.
        var ends = origin;
        foreach (var monster in plan.Estimates.Keys)
        {
            if (Swaps(monster) && _monsters.TryGetValue(monster, out var at))
            {
                ends = at;
                break;
            }
        }

        return new SearchState(ends, state.Ap - plan.Ap, state.Mp - walked, counts, hps, gain, [.. state.Steps, new SearchStep(origin, plan)], false);
    }

    /// <summary>Plays the turn: search, play the first step, search again, until nothing more is worth doing. Returns the casts that landed.</summary>
    private async Task<int> PlaySearchedTurnAsync()
    {
        var landed = 0;
        var refused = new HashSet<(int Spell, int Cell, int From)>();
        var failedWalks = 0;
        var vain = 0;
        // A fight that ends during the turn (the last monster killed) ends the turn too: the monsters still listed are not to be hit.
        for (var step = 0; step < 14 && _monsters.Count > 0 && _inFight && !_deadNow; step++)
        {
            var next = SearchTurn();
            if (next is null)
            {
                break;
            }

            if (next.Cell != _myCell)
            {
                var (_, previous) = Reach(_myCell, MpLeft);
                var path = new List<int>();
                for (var c = next.Cell; c != _myCell && previous.ContainsKey(c); c = previous[c])
                {
                    path.Add(c);
                }

                path.Reverse();
                if (path.Count == 0 || !await WalkAsync(path, (int)MpLeft) || _myCell != next.Cell)
                {
                    // The walk did not take: look again from where the character stands (the server's answer corrects its cell).
                    if (path.Count == 0 || ++failedWalks >= 3)
                    {
                        break;
                    }

                    continue;
                }
            }

            if (next.Cast is not { } plan)
            {
                // A walk without a cast ends the turn: to safety after the casts, or towards an enemy out of reach.
                break;
            }

            if (refused.Contains((plan.Spell, plan.Cell, _myCell)))
            {
                break;
            }

            _losses.Clear();
            _healedByMe.Clear();
            _shieldHit.Clear();
            var level = LevelOf(plan.Spell)!;
            log($"cast {plan.Spell} at cell {plan.Cell} from {_myCell} with {_apLeft} AP: expects to hit {plan.Estimates.Count} monster(s), {(long)plan.Score} damage");
            var accepted = await CastAsync(plan.Spell, plan.Cell);
            if (level.RangeBoostable && Distance(_myCell, plan.Cell) > level.Range)
            {
                // The cast relied on the range bonus: its answer says whether the bonus is real.
                var before = _rangePenalty;
                _rangePenalty = accepted ? Math.Max(0, _rangePenalty - 1) : Math.Min((int)Stat(19), _rangePenalty + 1);
                if (_rangePenalty != before)
                {
                    log($"range bonus {(int)Stat(19)} less {_rangePenalty}: a cast at {Distance(_myCell, plan.Cell)} cells was {(accepted ? "accepted" : "refused")}");
                }
            }

            if (accepted)
            {
                TellDone(next);
                NoteCast(plan, level);

                Calibrate(plan);
                landed++;
                if (_tryAnyway)
                {
                    if (plan.Estimates.Keys.Any(m => _losses.GetValueOrDefault(m) > 0 || _shieldHit.Contains(m)))
                    {
                        // One of them does lose life: the rest of the turn is played as usual.
                        _resistWrong.UnionWith(plan.Estimates.Keys.Where(m => _losses.GetValueOrDefault(m) > 0 || _shieldHit.Contains(m)));
                        _tryAnyway = false;
                        _damageMemo.Clear();
                    }
                    else if (++vain >= VainCasts)
                    {
                        break;
                    }
                }
            }
            else
            {
                refused.Add((plan.Spell, plan.Cell, _myCell));
                _badShots.Add((plan.Spell, _myCell, plan.Cell));
            }
        }

        return landed;
    }
}
