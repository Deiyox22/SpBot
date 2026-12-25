using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// "shove": { "after": T, "mark": S } — a boss whose protection goes for the turn when somebody is pushed against him (Klime: trigger PPD, asleep
/// until he has begun T turns: the pushes of rounds 1 to 3 did nothing in the fights won on 23 Dec, that of round 4 opened him). From his turn T+1
/// on everybody is made « Pacifiste » at its start, who does no damage, but for who ended its turn on his glyph S, laid under him at the start of
/// his turn: so round 4 is the turn to win, and after it the character pushes him off his glyph and ends its turn there.
/// A monster is kept alive as the body to push, when no team-mate is strong enough for it (24 Dec: all killed in round 1, nobody left to push and
/// nine fights given up after 22 rounds).
/// </summary>
internal sealed partial class FightBot
{
    private const long StrongEnough = 600;

    /// <summary>How many turns each monster began in this fight.</summary>
    private readonly Dictionary<long, int> _begun = [];

    private long _body;

    /// <summary>The monster that made the character unable to hurt anybody: until its next turn begins, as the game tells it (24 Dec, Pacifiste).</summary>
    private long _dulledBy;

    private void TrackShove(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name is "GameFightStartingMessage" or "GameFightEndMessage")
        {
            _begun.Clear();
            (_body, _dulledBy) = (0, 0);
        }
        else if (name == "GameFightTurnStartMessage" && ToLong(fields["id"]) is < 0 and var who)
        {
            _begun[who] = _begun.GetValueOrDefault(who) + 1;
            if (_dulledBy == who)
            {
                _dulledBy = 0;
            }
        }
        else if (name == "GameActionFightDispellableEffectMessage" && fields.GetValueOrDefault("effect") is IReadOnlyDictionary<string, object?> effect
            && effect.GetValueOrDefault("$type") as string == "FightTemporaryBoostStateEffect" && ToLong(effect["targetId"]) == _me && ToLong(fields["sourceId"]) is < 0 and var by
            && Meaning((int)ToLong(effect.GetValueOrDefault("stateId") ?? effect["delta"])).Is.Contains("noDamage"))
        {
            _dulledBy = by;
        }
    }

    private JsonElement? ShoveRule(long boss) => Part(ActionsOf(_ruleOf.GetValueOrDefault(boss)), "shove");

    /// <summary>The turns the boss began: by the rounds when the bot came in during the fight.</summary>
    private int Begun(long boss) => Math.Max(_begun.GetValueOrDefault(boss), _round - 1);

    /// <summary>The monster kept alive to be pushed against the boss, while he is protected.</summary>
    private bool KeptAsBody(long monster)
    {
        if (monster == _body && _monsters.Keys.Any(b => b != monster && ShoveRule(b) is not null))
        {
            // While he is open too: he may live through it, and must then be opened again (test client: 6 fights won of 6, 3 of 6 without).
            return true;
        }

        foreach (var boss in _monsters.Keys)
        {
            if (boss == monster || ShoveRule(boss) is null || !FullyShielded(boss))
            {
                continue;
            }

            if (_allies.Keys.Any(a => a > 0 && a != _me && _hp.GetValueOrDefault(a) >= StrongEnough))
            {
                return false;
            }

            if (_body == 0 || !_monsters.ContainsKey(_body))
            {
                // The one with the most life: it takes the pushes, and an area spell of another turn.
                _body = _monsters.Keys.Where(m => m != boss && CanShift(m, Shift.Push) && ShoveRule(m) is null).OrderBy(m => _summoned.Contains(m)).ThenByDescending(m => _hp.GetValueOrDefault(m)).ThenBy(m => m).FirstOrDefault();
                if (_body != 0)
                {
                    log($"BOSS {_ruleOf[boss].Name}: {_body} is kept alive, to be pushed against him from round {Long(ShoveRule(boss)!.Value, "after") + 1} on");
                }
            }

            return monster == _body;
        }

        return false;
    }

    /// <summary>Whether a push of so many cells from <paramref name="origin"/> throws who stands on <paramref name="body"/> against the boss.</summary>
    private bool HitsBoss(int body, int origin, int cells, int bossCell, bool[]? floor)
    {
        if (PushedTo(body, origin, cells, floor) is not { } end || Distance(end, bossCell) != 1)
        {
            return false;
        }

        // Stopped by him before the push is spent.
        var ((bx, by), (ox, oy), (ex, ey)) = (Pathfinder.Coords(body), Pathfinder.Coords(origin), Pathfinder.Coords(end));
        var gone = Math.Abs(ex - bx);
        return gone < cells && Pathfinder.CellAt(ex + Math.Sign(bx - ox), ey + Math.Sign(by - oy)) == bossCell;
    }

    private async Task ShoveAsync(long boss, string name)
    {
        if (ShoveRule(boss) is not { } rule || !FullyShielded(boss) || Begun(boss) < Long(rule, "after") || _dulledBy != 0)
        {
            return;
        }

        var pushes = MyPushes();
        for (var blow = 1; blow <= 2 && _inFight && FullyShielded(boss); blow++)
        {
            if (!await GoAndCastAsync($"{name} shove {blow}", origin => ShoveFrom(boss, origin, pushes)))
            {
                break;
            }

            DrainFightEvents();
        }

        if (!_inFight || !FullyShielded(boss) || !_monsters.ContainsKey(boss))
        {
            return;
        }

        // Nobody in the right place: one of them is thrown or pushed next to him, where a push can follow.
        if (await BringAsync($"{name} body", () => [.. _monsters.Keys.Where(m => m != boss).Select(m => (m, ShoveCells(boss, pushes)))]))
        {
            if (await GoAndCastAsync($"{name} shove again", origin => ShoveFrom(boss, origin, pushes)))
            {
                DrainFightEvents();
            }
        }
    }

    private (int Spell, int Cell)? ShoveFrom(long boss, int origin, List<(int Spell, int Cells)> pushes)
    {
        if (!_monsters.TryGetValue(boss, out var at))
        {
            return null;
        }

        var floor = WalkableNow();
        // A team-mate only when it has the life for it.
        var bodies = _monsters.Where(m => m.Key != boss && CanShift(m.Key, Shift.Push)).Select(m => (m.Key, m.Value))
            .Concat(_allies.Where(a => a.Key != _me && (a.Key < 0 || _hp.GetValueOrDefault(a.Key) >= StrongEnough)).Select(a => (a.Key, a.Value))).ToList();
        foreach (var (spell, cells) in pushes.OrderBy(p => ApCost(p.Spell, LevelOf(p.Spell)!)))
        {
            foreach (var (who, cell) in bodies)
            {
                if (HitsBoss(cell, origin, cells, at, floor) && CastableNow(spell, origin, cell) && !(who < 0 && _monsters.ContainsKey(who) && PushKills(spell, who)))
                {
                    return (spell, cell);
                }
            }
        }

        return null;
    }

    /// <summary>The free cells beside the boss that the character could push from, on the same line.</summary>
    private HashSet<int> ShoveCells(long boss, List<(int Spell, int Cells)> pushes)
    {
        if (!_monsters.TryGetValue(boss, out var at) || pushes.Count == 0)
        {
            return [];
        }

        var floor = WalkableNow();
        var reach = Reach(_myCell, ChallengeMp(MpLeft)).Depth;
        return [.. Beside(at).Where(c => FreeCell(c, floor) || c == _myCell || _monsters.ContainsValue(c)).Where(c => reach.Keys.Any(o => o != c && Distance(o, c) <= 8 && HitsBoss(c, o, 2, at, floor)))];
    }

    /// <summary>Before the turn ends, once the boss makes everybody « Pacifiste »: on his glyph, pushed off it if he still stands there.</summary>
    private async Task<bool> StandOnShoveMarkAsync()
    {
        foreach (var boss in _monsters.Keys.ToList())
        {
            if (!_inFight || _myCell < 0 || ShoveRule(boss) is not { } rule || Begun(boss) < Long(rule, "after") || !_monsters.TryGetValue(boss, out var at))
            {
                continue;
            }

            HashSet<int> Marks() => _enemyMarks.Values.Where(m => m.Spell == Long(rule, "mark")).SelectMany(m => m.Cells).ToHashSet();
            var marks = Marks();
            if (marks.Contains(_myCell))
            {
                return true;
            }

            var name = _ruleOf[boss].Name;
            if (marks.Contains(at) && CanShift(boss, Shift.Push) && !marks.Any(m => m != at && Reach(_myCell, MpLeft).Depth.ContainsKey(m)))
            {
                var pushes = MyPushes();
                await GoAndCastAsync($"{name} off his glyph", origin =>
                {
                    var floor = WalkableNow();
                    // From close by: the steps left must bring the character onto the glyph.
                    var left = MpLeft - Math.Max(0, Distance(_myCell, origin));
                    if (!_monsters.TryGetValue(boss, out var now) || Distance(origin, now) > left)
                    {
                        return null;
                    }

                    foreach (var (spell, cells) in pushes)
                    {
                        if (PushedTo(now, origin, cells, floor) is { } end && end != now && CastableNow(spell, origin, now))
                        {
                            return (spell, now);
                        }
                    }

                    return null;
                });
                DrainFightEvents();
            }

            var (depth, previous) = Reach(_myCell, MpLeft);
            var goal = Marks().Where(depth.ContainsKey).OrderBy(c => depth[c]).FirstOrDefault(-1);
            if (!_inFight || goal < 0)
            {
                continue;
            }

            var path = new List<int>();
            for (var c = goal; c != _myCell && previous.ContainsKey(c); c = previous[c])
            {
                path.Add(c);
            }

            path.Reverse();
            log($"BOSS {name}: ends the turn on his glyph {goal}, from {_myCell}, so as not to be made Pacifiste");
            if (path.Count > 0)
            {
                await WalkAsync(path, (int)MpLeft);
            }

            return _myCell == goal;
        }

        return false;
    }
}
