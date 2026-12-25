namespace A2B.Relay;

/// <summary>
/// A character shut in by monsters, or with nothing in reach, used to pass its turn (24 Dec, 15:19, Pounicheur: Deixa in a corner behind his
/// flea and himself, seven turns with 16 AP and Chamrak never cast). Who stands in the way is now carried and thrown (1 AP and 1 AP), or
/// pushed by the spell of Deix-One that moves everyone beside it, when that brings a cast in reach or opens the way out.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>Cast on oneself, it pushes whoever stands beside the character.</summary>
    private const int PushAround = 368;

    /// <summary>
    /// Moves a monster beside the character when <paramref name="useful"/> finds, with the monsters as they would then stand and the AP that
    /// would be left, that the turn is worth more than nothing (0 or less: it is not). True when one was moved.
    /// </summary>
    private async Task<bool> ClearTheWayAsync(string what, Func<double> useful)
    {
        if (!_inFight || _myCell < 0 || Carrying || _stay || _diedThisFight)
        {
            return false;
        }

        var floor = WalkableNow();
        var beside = _monsters.Where(m => Distance(_myCell, m.Value) == 1 && !OwnsWantedMark(m.Key) && !KeepsItOpen(m.Key)).ToList();
        var team = _allies.Where(a => a.Key > 0 && a.Key != _me).Select(a => a.Value).ToList();
        (double Worth, long Who, int Spell, int To) best = (0, 0, 0, -1);

        double Try(Dictionary<long, int> moved, long ap)
        {
            var before = moved.Keys.ToDictionary(m => m, m => _monsters[m]);
            _apLeft -= ap;
            try
            {
                foreach (var (who, to) in moved)
                {
                    _monsters[who] = to;
                }

                return useful();
            }
            finally
            {
                _apLeft += ap;
                foreach (var (who, at) in before)
                {
                    _monsters[who] = at;
                }
            }
        }

        var thrower = ThrowSpells.Where(t => _spells.ContainsKey(t.Key) && !_stateRefused.Contains(t.Key) && _cooldownUntil.GetValueOrDefault(t.Key) <= _round
            && slot.SpellRules.GetValueOrDefault(t.Key) is not { Enabled: false }).Select(t => (Spell: t.Key, Range: t.Value)).FirstOrDefault();
        if (thrower.Spell > 0 && _apLeft >= 2)
        {
            foreach (var (who, at) in beside.Where(m => CanShift(m.Key, Shift.Carry) && !_lifted.Contains((m.Key, _round))))
            {
                foreach (var to in Enumerable.Range(0, 560).Where(c => c != at && Distance(_myCell, c) <= thrower.Range && InLine(_myCell, c) && FreeCell(c, floor)))
                {
                    var worth = Try(new() { [who] = to }, 2);
                    if (worth > 0)
                    {
                        // Among equals: far from the character, and not beside the rest of the team.
                        worth += (Distance(_myCell, to) * 0.01) - (team.Any(t => Distance(t, to) <= 1) ? 0.05 : 0);
                    }

                    if (worth > best.Worth)
                    {
                        best = (worth, who, thrower.Spell, to);
                    }
                }
            }
        }

        if (best.Worth <= 0)
        {
            foreach (var (spell, level) in MySpellsOfKind("push").Where(s => s.Spell == PushAround).ToList())
            {
                var moved = beside.Where(m => CanShift(m.Key, Shift.Push)).ToDictionary(m => m.Key, m => PushedTo(m.Value, _myCell, level.Push, floor) ?? m.Value);
                if (moved.Any(m => _monsters[m.Key] != m.Value) && moved.Values.Distinct().Count() == moved.Count && Try(moved, slot.EffectiveAp(spell, level.Ap)) is var worth and > 0)
                {
                    best = (worth, 0, spell, -1);
                }
            }
        }

        if (best.Worth <= 0)
        {
            return false;
        }

        _threat.Clear();
        if (best.Who == 0)
        {
            log($"UNBLOCK {what}: pushing away who stands beside {_myCell} with {best.Spell}");
            Tell("Se dégage", "Repousse les monstres qui le bloquent");
            if (!await CastAsync(best.Spell, _myCell))
            {
                return false;
            }
        }
        else
        {
            var from = _monsters[best.Who];
            log($"UNBLOCK {what}: carrying {best.Who} from {from} to throw it at {best.To}");
            Tell("Se dégage", $"Porte et jette {NameOf(best.Who)}");
            _lifted.Add((best.Who, _round));
            if (!await CastAsync(best.Spell, from))
            {
                return false;
            }

            if (_inFight && !await CastAsync(best.Spell, best.To))
            {
                await PutDownAsync();
            }
        }

        DrainFightEvents();
        _damageMemo.Clear();
        return _inFight;
    }

    /// <summary>
    /// Nothing was cast this turn: moves who is in the way when a monster that can be hurt then comes in reach, else when the character is
    /// held where it is. True when the turn is worth playing again.
    /// </summary>
    private async Task<bool> UnblockAsync()
    {
        // Bosses beaten by where they and their summons stand have their own moves (FightBot.Beside.cs, FightBot.Grounds.cs).
        if (!_inFight || _myCell < 0 || _monsters.Count == 0 || BesideRules().Any() || GroundRules().Any() || RulesWith("feed").Any())
        {
            return false;
        }

        var mp = ChallengeMp(MpLeft);

        // As the planner counts: each monster beside the character holds back half of its points, and it shoots from a few cells away.
        Dictionary<int, int> Ways() => Reach(_myCell, (long)Math.Round(mp * Math.Pow(0.5, _monsters.Values.Count(m => Distance(_myCell, m) == 1)))).Depth;
        bool Stands(int cell) => cell == _myCell || (!_hazards.Contains(cell) && _monsters.Values.All(m => Distance(cell, m) >= Nearest));
        var targets = _monsters.Keys.Where(m => !OutOfHarm(m) && !MustLive(m)).ToList();
        if (targets.Count > 0 && await ClearTheWayAsync("nothing in reach", () =>
            Ways().Where(d => Stands(d.Key) && targets.Any(m => DamageSpell(d.Key, _monsters[m], level => level.HitsEnemies && !TurnsAgainstUs(m, level)) is not null))
                .Select(d => 100.0 - d.Value).DefaultIfEmpty(0).Max()))
        {
            return true;
        }

        // Else at least the way out: the character then closes in on what it can hurt, or walks away from what it cannot.
        var room = Ways().Count;
        return mp > 0 && !BossWantsMeNear() && await ClearTheWayAsync($"held at {_myCell}", () => Ways().Count is var cells && cells >= (2 * room) + 1 ? cells : 0);
    }

    /// <summary>Walks as near as it can to one of these monsters, those that only a blow in melee can serve.</summary>
    private async Task ComeBesideAsync(string name, List<long> wanted)
    {
        var mp = ChallengeMp(MpLeft);
        var cells = wanted.Where(_monsters.ContainsKey).Select(m => _monsters[m]).ToList();
        if (mp <= 0 || cells.Count == 0)
        {
            return;
        }

        var (depth, previous) = Reach(_myCell, mp);
        int Far(int cell) => cells.Min(c => Distance(c, cell));
        var target = depth.Keys.Where(c => !_hazards.Contains(c)).OrderBy(Far).ThenBy(c => depth[c]).FirstOrDefault(_myCell);
        if (Far(target) >= Far(_myCell))
        {
            return;
        }

        var path = new List<int>();
        for (var c = target; c != _myCell && previous.ContainsKey(c); c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        log($"BOSS {name}: closing in on what is to be struck in melee, from {_myCell} to {target}");
        await WalkAsync(path, (int)mp);
    }
}
