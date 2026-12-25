using static SpBot.Client.Link;

namespace SpBot.Client;

/// <summary>
/// The bosses that turn a character's own blows or cell against it, from the game's data and as the fights Deixa lost on 22 to 24 Dec show them:
/// Kimbo and his Disciple's checkered glyph, Servitude's return of blows, Pounicheur's shared wounds, Koumiho's two flames, Nagate at range.
/// What is guessed: the life of those that never played in a recorded fight (Pounicheur, Koumiho, the flames) and what the flames do unseen.
/// </summary>
internal static class Turning
{
    public const int Kimbo = 1045, Disciple = 1088, Servitude = 5955, Slave = 5979, Pounicheur = 4278, Koumiho = 6394, Nagate = 6256;

    public static readonly int[] Fleas = [4279, 4280, 4281], Flames = [6415, 6416];

    public static readonly int[] Bosses = [Kimbo, Servitude, Pounicheur, Koumiho, Nagate];

    /// <summary>What these bosses bring themselves, and is not set up with the fight.</summary>
    public static bool Brought(int kind) => kind is Disciple or Slave || Fleas.Contains(kind) || Flames.Contains(kind);

    /// <summary>The life in a fight where none was read: the game's own, three times over as in the Songes of those days.</summary>
    public static int Guess(int kind) => kind switch { Kimbo => 21000, Servitude => 61000, Pounicheur => 13000, Koumiho => 26000, Nagate => 18060, _ => 0 };
}

internal sealed partial class Game
{
    private readonly Dictionary<(long On, int State), (long Uid, long By, int Turns)> _states = [];
    private readonly Dictionary<long, HashSet<int>> _checkers = [];
    private readonly Dictionary<int, int> _chains = [];
    private int _markId = 500, _drop;
    private bool _next, _odd, _rolled, _awake;
    private readonly List<long> _shifts = [];

    private Fighter? Here(int kind) => _fighters.FirstOrDefault(f => f.Alive && f.Kind?.Id == kind);

    private bool Has(Fighter on, int state) => _states.ContainsKey((on.Id, state));

    private void Put(Fighter by, Fighter on, int state, int turns)
    {
        if (Has(on, state))
        {
            return;
        }

        _states[(on.Id, state)] = (++_uid, by.Id, turns);
        Tell("GameActionFightDispellableEffectMessage", ("actionId", 950L), ("sourceId", (double)by.Id), ("effect", Obj(("$type", "FightTemporaryBoostStateEffect"), ("uid", _uid), ("targetId", (double)on.Id),
            ("turnDuration", (long)turns), ("dispelable", 1L), ("spellId", 0L), ("effectId", 950L), ("parentBoostUid", 0L), ("delta", (long)state), ("stateId", (long)state))));
    }

    private void Take(Fighter on, int state)
    {
        if (_states.Remove((on.Id, state), out var old))
        {
            Tell("GameActionFightDispellEffectMessage", ("actionId", 951L), ("sourceId", (double)on.Id), ("targetId", (double)on.Id), ("verboseCast", true), ("boostUID", old.Uid));
        }
    }

    private void Mark(Fighter by, int id, int spell, IEnumerable<int> cells) =>
        Tell("GameActionFightMarkCellsMessage", ("actionId", 0L), ("sourceId", (double)by.Id), ("mark", Obj(("markAuthorId", (double)by.Id), ("markTeamId", 1L), ("markSpellId", (long)spell), ("markSpellLevel", 1L),
            ("markId", (long)id), ("markType", 1L), ("markimpactCell", (long)by.Cell), ("cells", cells.Select(c => (object?)Obj(("cellId", (long)c), ("zoneSize", 0L), ("cellColor", 0L), ("cellsType", 0L))).ToList()), ("active", true))));

    private void Unmark(Fighter by, int id) =>
        Tell("GameActionFightUnmarkCellsMessage", ("actionId", 0L), ("sourceId", (double)by.Id), ("markId", (long)id), ("active", false));

    /// <summary>What these bosses begin the fight with.</summary>
    private void Passives()
    {
        _states.Clear();
        _checkers.Clear();
        _chains.Clear();
        (_next, _odd, _rolled, _awake, _drop) = (false, false, false, false, 0);
        _shifts.Clear();
        if (Here(Turning.Pounicheur) is { } fur)
        {
            foreach (var kind in Turning.Fleas)
            {
                if (Summon(fur, kind, 12000) is { } flea)
                {
                    Put(fur, flea, 56, -1000);
                }
            }

            Mutate(fur, [0, 1, 2]);
        }

        if (Here(Turning.Koumiho) is { } fox)
        {
            Put(fox, fox, 56, -1000);
            Flare(fox);
        }

        if (Here(Turning.Nagate) is { } lady)
        {
            Put(lady, lady, 375, -1000);
        }
    }

    private void Flare(Fighter fox)
    {
        foreach (var kind in Turning.Flames.Where(k => Here(k) is null))
        {
            Summon(fox, kind, 9000);
        }
    }

    private int Mutation(Fighter flea) => Enumerable.Range(0, 3).First(i => Has(flea, 334 + i));

    /// <summary>Gives the fleas their mutations; the boss bears each of them, and stops sharing its wounds when it bears one only.</summary>
    private void Mutate(Fighter fur, int[] to)
    {
        for (var i = 0; i < 3; i++)
        {
            if (Here(Turning.Fleas[i]) is { } flea)
            {
                foreach (var state in new[] { 334, 335, 336 }.Where(s => s != 334 + to[i]))
                {
                    Take(flea, state);
                }

                Put(fur, flea, 334 + to[i], -1000);
            }
        }

        var alone = to.Distinct().Count() == 1;
        if (alone && !Has(fur, 340))
        {
            Put(fur, fur, 340, -1000);
            Note("Les trois puces ont la même mutation : Pounicheur ne partage plus ses blessures.", "good");
        }
        else if (!alone)
        {
            Take(fur, 340);
        }
    }

    /// <summary>What a character's hit is worth on these bosses; -1 when nothing changes it.</summary>
    private int Withstood(Fighter hero, Fighter hit) =>
        Has(hit, 56) || Has(hero, 218) || hit.Kind!.Id == Turning.Disciple || (Has(hit, 375) && World.Far(hero.Cell, hit.Cell) > 1) ? 0 : -1;

    /// <summary>What follows a hit.</summary>
    private void Answer(Fighter hero, Fighter hit, HashSet<int> elements, int lines, int loss)
    {
        switch (hit.Kind!.Id)
        {
            case Turning.Kimbo when hit.Alive && _awake:
                foreach (var element in elements.Where(e => e > 0))
                {
                    var (on, off) = element is 2 or 4 ? (30, 29) : (29, 30);
                    Take(hit, off);
                    Put(hit, hit, on, 1);
                }

                break;
            case Turning.Servitude:
                for (var line = 0; line < Math.Max(1, lines) && hero.Alive; line++)
                {
                    var level = Enumerable.Range(1537, 5).LastOrDefault(s => Has(hero, s));
                    if (level == 0)
                    {
                        // Measured on 23 Dec: about as much as it lost, once the character's resistances are taken off the 200 %.
                        Hurt(hit, hero, loss / Math.Max(1, lines), "Esclavagisme renvoie le coup");
                        continue;
                    }

                    Take(hero, level);
                    if (level > 1537)
                    {
                        Put(hit, hero, level - 1, -1000);
                    }
                }

                if (!hit.Alive && !_rolled)
                {
                    _rolled = true;
                    hit.Life = hit.LifeMax / 4;
                    Tell("GameFightShowFighterMessage", ("informations", Picture(hit)));
                    Note("Servitude revient avec un quart de sa vie.", "bad");
                }

                break;
            case Turning.Pounicheur when !Has(hit, 340) && loss > 0:
                foreach (var one in Heroes.ToList())
                {
                    Hurt(hit, one, loss, "Kissifrotsipik partage le coup");
                }

                break;
            case var kind when Turning.Fleas.Contains(kind) && World.Far(hero.Cell, hit.Cell) == 1 && Here(Turning.Pounicheur) is { } fur:
                var struck = Array.IndexOf(Turning.Fleas, kind);
                Mutate(fur, [.. Turning.Fleas.Select((k, i) => Here(k) is { } flea ? (Mutation(flea) + (i == struck ? 1 : 2)) % 3 : 0)]);
                Pushed(hit, hero, 3);
                break;
            case var kind when Turning.Flames.Contains(kind) && !hit.Alive && Here(Turning.Koumiho) is { } fox && Has(fox, 56):
                if (Has(fox, 2051))
                {
                    Take(fox, 2051);
                    Put(fox, fox, 2052, -1000);
                }
                else
                {
                    Put(fox, fox, 2051, -1000);
                }

                break;
        }
    }

    /// <summary>What these monsters do when their turn begins, before they walk and strike.</summary>
    private void TurningActs(Fighter foe)
    {
        switch (foe.Kind!.Id)
        {
            case Turning.Kimbo:
                if (_drop != 0)
                {
                    Shift(foe, _drop, true);
                }

                (_drop, _awake) = (0, true);
                if (Here(Turning.Disciple) is null)
                {
                    Summon(foe, Turning.Disciple, 190);
                }
                else if (_checkers.Values.Any(c => c.Contains(foe.Cell)))
                {
                    _drop = _odd ? 2 : 1;
                    Shift(foe, _drop, false);
                    Note($"Kimbo commence son tour sur le glyphe : ses résistances {(_odd ? "terre et eau" : "air et feu")} tombent.", "good");
                }

                (_next, _odd) = (Has(foe, 30) || Has(foe, 29), Has(foe, 29));
                break;
            case Turning.Disciple:
                if (_checkers.Remove(foe.Id))
                {
                    Unmark(foe, _markId);
                }

                if (_next)
                {
                    var cells = Enumerable.Range(0, World.Cells).Where(c => _floor[c] && World.Far(c, foe.Cell) % 2 == (_odd ? 1 : 0)).ToHashSet();
                    _checkers[foe.Id] = cells;
                    Mark(foe, ++_markId, _odd ? 1073 : 1072, cells);
                    Note($"Le Disciple marque les cases {(_odd ? "impaires" : "paires")}.", "foe");
                    foreach (var near in Heroes.Where(h => World.Far(h.Cell, foe.Cell) == 1).ToList())
                    {
                        Hurt(foe, near, near.Life, "Glyphe du Disciple");
                    }

                    foreach (var near in Heroes.Where(h => World.Far(h.Cell, foe.Cell) == 2).ToList())
                    {
                        Pushed(foe, near, 3);
                    }

                    // One step, as seen in every recorded fight once its glyph is down.
                    if (Reach(foe.Cell, _fighters.Where(f => f.Alive && f != foe).Select(f => f.Cell).ToHashSet()).Where(w => w.Value.Count == 1).OrderBy(_ => _dice.Next()).Select(w => w.Value).FirstOrDefault() is { } step)
                    {
                        List<int> way = [foe.Cell, .. step];
                        Step(foe, way);
                        Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)foe.Id), ("sequenceType", 5L));
                        Show("walk", new { id = foe.Id, cells = way });
                    }
                }

                CheckEnd();
                break;
            case Turning.Servitude:
                if (Heroes.OrderBy(_ => _dice.Next()).FirstOrDefault(h => !_chains.ContainsValue(h.Cell)) is { } bound)
                {
                    _chains[++_markId] = bound.Cell;
                    Mark(foe, _markId, 15105, [bound.Cell]);
                    Note($"Servitude pose un glyphe sous {bound.Name}.", "foe");
                }

                if (Here(Turning.Slave) is null)
                {
                    Summon(foe, Turning.Slave, 18000);
                }

                break;
            case Turning.Pounicheur:
                Mutate(foe, [0, 1, 2]);
                break;
            case Turning.Koumiho when Has(foe, 2052):
                foreach (var state in new[] { 2052, 56 })
                {
                    Take(foe, state);
                }

                Put(foe, foe, 2050, -1000);
                Note("Les deux flammes sont mortes ensemble : Koumiho peut être blessée.", "good");
                break;
            case Turning.Koumiho when Has(foe, 2051):
                Take(foe, 2051);
                foreach (var hero in Heroes.ToList())
                {
                    Hurt(foe, hero, hero.Life * 35 / 100, "Koumihoz tu");
                }

                Flare(foe);
                break;
        }
    }

    /// <summary>Kimbo's resistances on a glyph: 400 % off two elements and 800 % more on the others, until his next turn.</summary>
    private void Shift(Fighter kimbo, int which, bool back)
    {
        foreach (var (element, effect, delta) in which == 1 ? new[] { (4, 217, -400), (2, 218, -400), (3, 211, 800), (1, 210, 800) } : [(3, 216, -400), (1, 215, -400), (4, 212, 800), (2, 213, 800)])
        {
            kimbo.Resists[World.Slot(element)] += back ? -delta : delta;
            if (back)
            {
                Tell("GameActionFightDispellEffectMessage", ("actionId", 951L), ("sourceId", (double)kimbo.Id), ("targetId", (double)kimbo.Id), ("verboseCast", true), ("boostUID", _shifts[0]));
                _shifts.RemoveAt(0);
            }
            else
            {
                _shifts.Add(_uid + 1);
                Tell("GameActionFightDispellableEffectMessage", ("actionId", (long)effect), ("sourceId", (double)(Here(Turning.Disciple)?.Id ?? kimbo.Id)), ("effect", Obj(("$type", "FightTemporaryBoostEffect"), ("uid", _uid += 1), ("targetId", (double)kimbo.Id),
                    ("turnDuration", 1L), ("dispelable", 1L), ("spellId", 1077L), ("effectId", (long)effect), ("parentBoostUid", 0L), ("delta", (long)Math.Abs(delta)))));
            }
        }
    }

    /// <summary>Whoever begins its turn on the Disciple's glyph dies.</summary>
    private bool Doomed(Fighter hero)
    {
        if (GroundKills(hero))
        {
            return true;
        }

        if (Here(Turning.Disciple) is not { } maker || !_checkers.Values.Any(c => c.Contains(hero.Cell)))
        {
            return false;
        }

        Hurt(maker, hero, hero.Life, "Glyphe du Disciple");
        _playing = 0;
        Tell("GameFightTurnEndMessage", ("id", (double)hero.Id));
        CheckEnd();
        return true;
    }

    /// <summary>The end of any turn: the states that last until then, and Servitude's glyph under a character.</summary>
    private void TurnOver(long who)
    {
        GroundEnds(who);
        foreach (var (key, state) in _states.Where(s => s.Value.By == who && s.Value.Turns > 0).ToList())
        {
            if (state.Turns <= 1)
            {
                _states.Remove(key);
            }
            else
            {
                _states[key] = state with { Turns = state.Turns - 1 };
            }
        }

        if (Heroes.FirstOrDefault(h => h.Id == who) is { } hero && Here(Turning.Servitude) is { } boss)
        {
            foreach (var chain in _chains.Where(c => c.Value == hero.Cell).ToList())
            {
                _chains.Remove(chain.Key);
                Unmark(boss, chain.Key);
                if (!Enumerable.Range(1537, 5).Any(s => Has(hero, s)))
                {
                    Put(boss, hero, 1537, -1000);
                    Note($"{hero.Name} finit sur le glyphe de Servitude : Traître.", "good");
                }
            }
        }
    }
}
