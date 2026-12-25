using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Bosses opened by where somebody stands (Deixa's lost fights of 22 to 24 Dec, read again with the game's data). Keys of "actions":
///   "endOnGround": { "kind": 2969, "mark": 2699, "mp": 5, "pull": 3 }
///       Korriandre: each cell where a character begins a turn keeps a glyph that kills whoever of the team begins or ends a turn there, for the
///       whole fight. A Sporakne that ends its turn on one dies of it, and Korriandre loses his invulnerability for good (seen by chance on
///       24 Dec, round 10). It is thrown there, and a character stays beside it so that it does not walk off. "pull": how far the boss draws a
///       character, which is how they died on their own glyphs;
///   "twoStates": { "moved": { "kind": 2888, "state": 87 }, "struck": { "kind": 2891, "state": 86 } }
///       Tengu Givrefoux: the Yokaï pushed onto a cell in diagonal of him, the Yomi struck with the weapon while in line with him, both
///       within two turns, take his invulnerability off for four.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>The marks put in the name of a character of the team, by their id: whose spell, and the cells.</summary>
    private readonly Dictionary<int, (int Spell, List<int> Cells)> _ourGround = [];

    private void TrackGrounds(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _ourGround.Clear();
                break;
            case "GameActionFightMarkCellsMessage" when fields.GetValueOrDefault("mark") is IReadOnlyDictionary<string, object?> mark
                && ToLong(mark["markAuthorId"]) > 0 && mark.GetValueOrDefault("cells") is List<object?> cells:
                _ourGround[(int)ToLong(mark["markId"])] = ((int)ToLong(mark["markSpellId"]), [.. cells.OfType<IReadOnlyDictionary<string, object?>>().Select(c => (int)ToLong(c["cellId"]))]);
                break;
            case "GameActionFightUnmarkCellsMessage":
                _ourGround.Remove((int)ToLong(fields["markId"]));
                break;
        }
    }

    private IEnumerable<(long Boss, string Name, JsonElement Rule)> GroundRules() =>
        _monsters.Keys.Where(m => Part(ActionsOf(_ruleOf.GetValueOrDefault(m)), "endOnGround") is not null)
            .Select(m => (m, _ruleOf[m].Name, Part(ActionsOf(_ruleOf[m]), "endOnGround")!.Value)).ToList();

    private HashSet<int> GroundOf(JsonElement rule) => [.. _ourGround.Values.Where(g => g.Spell == Long(rule, "mark")).SelectMany(g => g.Cells)];

    /// <summary>A monster that must die on the ground of the team, nowhere else.</summary>
    private bool DiesOnGround(long monster) =>
        GroundRules().Any(r => r.Boss != monster && FullyShielded(r.Boss) && _kindOf.GetValueOrDefault(monster) == Long(r.Rule, "kind"));

    /// <summary>The cells of the team's ground where such a monster can be put, with room beside it for a character that is not to die there itself.</summary>
    private HashSet<int> GroundFor(long who, JsonElement rule, bool[]? floor)
    {
        var ground = GroundOf(rule);
        return [.. ground.Where(c => (c == _myCell || c == _monsters.GetValueOrDefault(who, -1) || FreeCell(c, floor))
            && Beside(c).Any(n => !_hazards.Contains(n) && (n == _myCell || FreeCell(n, floor) || _allies.ContainsValue(n))))];
    }

    /// <summary>
    /// How likely the boss is to draw a character standing there onto a deadly cell: those in line within his pull. Weighed like blows, so that
    /// the bot stands clear of them when it has the choice.
    /// </summary>
    private double PulledOntoGround(int cell)
    {
        if (_ourGround.Count == 0)
        {
            return 0;
        }

        double risk = 0;
        foreach (var (_, _, rule) in GroundRules())
        {
            var pull = (int)Long(rule, "pull");
            risk += GroundOf(rule).Count(g => g != cell && InLine(g, cell) && Distance(g, cell) <= pull);
        }

        return risk;
    }

    private async Task GroundsAsync()
    {
        foreach (var (boss, name, rule) in GroundRules())
        {
            if (FullyShielded(boss))
            {
                await BringAsync($"{name} summon onto a glyph", () =>
                {
                    var floor = WalkableNow();
                    return [.. _monsters.Keys.Where(m => _kindOf.GetValueOrDefault(m) == Long(rule, "kind")).Select(m => (m, GroundFor(m, rule, floor)))];
                });
            }
        }
    }

    /// <summary>In diagonal of the map's lines: what the game's data write #63.</summary>
    private static bool Slanted(int a, int b)
    {
        var ((ax, ay), (bx, by)) = (Pathfinder.Coords(a), Pathfinder.Coords(b));
        return a != b && (ax == bx || ay == by);
    }

    /// <summary>The spells that push, the ones that hurt this fighter least first: it is to serve again.</summary>
    private List<(int Spell, int Cells)> Gentlest(long who) => [.. MyPushes().OrderBy(p => LevelOf(p.Spell) is { } level ? Damage(p.Spell, level, who, 0) : 0)];

    /// <summary>"twoStates": the push that puts the first state on the boss, then the weapon's blow that puts the second.</summary>
    private async Task TwoStatesAsync()
    {
        foreach (var boss in _monsters.Keys.ToList())
        {
            if (!_inFight || _myCell < 0 || !_monsters.ContainsKey(boss) || !FullyShielded(boss) || Part(ActionsOf(_ruleOf.GetValueOrDefault(boss)), "twoStates") is not { } rule
                || !rule.TryGetProperty("moved", out var moved) || !rule.TryGetProperty("struck", out var struck))
            {
                continue;
            }

            var name = _ruleOf[boss].Name;
            List<long> Of(JsonElement part) => [.. _monsters.Keys.Where(m => _kindOf.GetValueOrDefault(m) == Long(part, "kind"))];
            foreach (var one in HasState(boss, Long(struck, "state")) || Of(moved).Count == 0 ? [] : Of(struck))
            {
                var pushes = Gentlest(one);
                var floor = WalkableNow();
                // Not in line with him: pushed there first, when the blow can follow.
                if (_monsters.TryGetValue(one, out var there) && _monsters.TryGetValue(boss, out var him) && !InLine(there, him))
                {
                    await GoAndCastAsync($"{name} align {one}", origin =>
                    {
                        foreach (var (spell, cells) in pushes)
                        {
                            if (PushedTo(there, origin, cells, floor) is { } to && to != there && InLine(to, him) && CastableNow(spell, origin, there) && !PushKills(spell, one))
                            {
                                return (spell, there);
                            }
                        }

                        return null;
                    });
                    DrainFightEvents();
                }

                if (await GoAndCastAsync($"{name} weapon {one}", origin =>
                    _spells.ContainsKey(0) && _monsters.TryGetValue(one, out var at) && _monsters.TryGetValue(boss, out var his) && InLine(at, his) && Distance(origin, at) == 1 ? (0, at) : null))
                {
                    DrainFightEvents();
                    break;
                }
            }

            // Its turn comes second: a push takes much of the Yokaï's life, and the state it gives lasts only two turns.
            foreach (var one in HasState(boss, Long(moved, "state")) || (!HasState(boss, Long(struck, "state")) && Of(struck).Count == 0) ? [] : Of(moved))
            {
                var pushes = Gentlest(one);
                var floor = WalkableNow();
                if (await GoAndCastAsync($"{name} move {one}", origin =>
                {
                    if (!_monsters.TryGetValue(one, out var at) || !_monsters.TryGetValue(boss, out var his))
                    {
                        return null;
                    }

                    foreach (var (spell, cells) in pushes)
                    {
                        if (PushedTo(at, origin, cells, floor) is { } to && to != at && Slanted(to, his) && CastableNow(spell, origin, at) && !PushKills(spell, one))
                        {
                            return (spell, at);
                        }
                    }

                    return null;
                }))
                {
                    DrainFightEvents();
                    break;
                }
            }
        }
    }

    /// <summary>
    /// "twoStates", before the turn ends: within reach of both summons once they are there, since the two states must come within two turns.
    /// Not when the character has little life left. True when it is where it should be.
    /// </summary>
    private async Task<bool> StandForStatesAsync()
    {
        var boss = _monsters.Keys.Where(m => FullyShielded(m) && Part(ActionsOf(_ruleOf.GetValueOrDefault(m)), "twoStates") is not null).Cast<long?>().FirstOrDefault();
        if (!_inFight || _myCell < 0 || _diedThisFight || boss is not { } him || Part(ActionsOf(_ruleOf[him]), "twoStates") is not { } rule
            || (_hp.GetValueOrDefault(_me) is > 0 and var life && life < 0.3 * Math.Max(1, _fullLife)))
        {
            return false;
        }

        var helpers = new[] { "moved", "struck" }.Select(p => Part(rule, p) is { } part
            ? _monsters.Where(m => _kindOf.GetValueOrDefault(m.Key) == Long(part, "kind")).Select(m => (int?)m.Value).FirstOrDefault() : null).ToList();
        if (helpers.Any(h => h is null))
        {
            return false;
        }

        _threat.Clear();
        var (depth, previous) = Reach(_myCell, ChallengeMp(MpLeft));
        var spot = depth.Keys.Where(c => !_hazards.Contains(c)).OrderBy(c => Danger(c, _monsters.Keys) + (15 * depth[c]) + helpers.Sum(h => 200.0 * Math.Max(0, Distance(c, h!.Value) - 5)))
            .FirstOrDefault(_myCell);
        var path = new List<int>();
        for (var c = spot; c != _myCell && previous.ContainsKey(c); c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        if (path.Count > 0)
        {
            log($"BOSS {_ruleOf[him].Name}: to {spot}, within reach of both its summons, from {_myCell}");
            await WalkAsync(path, (int)MpLeft);
        }

        return !_hazards.Contains(_myCell);
    }

    /// <summary>Nearer to a boss opened from close by, when this turn's steps did not bring the character within reach.</summary>
    private async Task ComeWithinAsync(long boss, string name, int range)
    {
        if (!_inFight || _myCell < 0 || !_monsters.TryGetValue(boss, out var at) || Distance(_myCell, at) <= range || !_actionsTried.Add($"{name} come"))
        {
            return;
        }

        var (depth, previous) = Reach(_myCell, ChallengeMp(MpLeft));
        var goal = depth.Keys.Where(c => !_hazards.Contains(c)).OrderBy(c => Distance(c, at)).ThenBy(c => depth[c]).FirstOrDefault(_myCell);
        var path = new List<int>();
        for (var c = goal; c != _myCell && previous.ContainsKey(c); c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        if (path.Count > 0 && Distance(goal, at) < Distance(_myCell, at))
        {
            log($"BOSS {name}: coming within {range} cell(s) of it, from {Distance(_myCell, at)} to {Distance(goal, at)}");
            await WalkAsync(path, (int)MpLeft);
        }
    }
}
