using static SpBot.Client.Link;

namespace SpBot.Client;

/// <summary>
/// Bosses opened by where somebody stands, from the game's data and Deixa's lost fights of 22 to 24 Dec: Korriandre's deadly cells and his
/// Sporakne, Sphincter Cell's turtles, Tengu Givrefoux's two states, Shogun Tofugawa's lantern. What is guessed: how each of them walks, how
/// often Korriandre draws a character, that the turtles walk once they have acted, the weapon's damage, when a protection comes back.
/// </summary>
internal static class Grounds
{
    public const int Korriandre = 2968, Sporakne = 2969, Sphincter = 943, Tengu = 2967, Yokai = 2888, Yomi = 2891, Shogun = 6388;

    /// <summary>Each turtle, by the grade its spell was read with: its element, and the effect that takes the resistance off.</summary>
    public static readonly Dictionary<int, (int Grade, int Element, int Effect)> Turtles = new() { [945] = (1, 4, 217), [944] = (2, 3, 216), [947] = (3, 2, 218), [946] = (4, 1, 215) };

    public static readonly int[] Bosses = [Shogun, Korriandre, Sphincter, Tengu];

    public static bool Brought(int kind) => kind is Sporakne or Yokai or Yomi || Turtles.ContainsKey(kind);
}

internal sealed partial class Game
{
    private const int Lantern = 17295;

    private readonly HashSet<int> _ground = [];
    private int _beat, _openTurns;

    private bool Lines(int a, int b)
    {
        var ((ax, ay), (bx, by)) = (World.Point(a), World.Point(b));
        return a != b && (ax == bx || ay == by);
    }

    private static bool Slants(int a, int b)
    {
        var ((ax, ay), (bx, by)) = (World.Point(a), World.Point(b));
        return a != b && Math.Abs(ax - bx) == Math.Abs(ay - by);
    }

    private void GroundPassives()
    {
        _ground.Clear();
        (_beat, _openTurns) = (0, 0);
        KlimePassives();
        foreach (var kind in new[] { Grounds.Korriandre, Grounds.Shogun, Grounds.Tengu })
        {
            if (Here(kind) is { } boss)
            {
                Put(boss, boss, 56, -1000);
                if (kind == Grounds.Tengu)
                {
                    Put(boss, boss, 63, -1000);
                }

                if (kind == Grounds.Shogun)
                {
                    foreach (var hero in Heroes.ToList())
                    {
                        Put(boss, hero, 2083, -1000);
                    }
                }
            }
        }
    }

    /// <summary>A character's turn begins against Korriandre: dead on a cell of the team's ground, else its cell joins it.</summary>
    private bool GroundKills(Fighter hero)
    {
        if (Here(Grounds.Korriandre) is null)
        {
            return false;
        }

        if (_ground.Contains(hero.Cell))
        {
            Hurt(hero, hero, hero.Life, "Glyphe Daivain");
            _playing = 0;
            Tell("GameFightTurnEndMessage", ("id", (double)hero.Id));
            CheckEnd();
            return true;
        }

        _ground.Add(hero.Cell);
        Mark(hero, ++_glyphId, 2699, [hero.Cell]);
        Mark(hero, ++_glyphId, 2699, [hero.Cell]);
        return false;
    }

    /// <summary>A turn ends on that ground: a character dies of it, a Sporakne too, and opens Korriandre for good.</summary>
    private void GroundEnds(long who)
    {
        KlimeEnds(who);
        if (Here(Grounds.Korriandre) is not { } boss || _fighters.FirstOrDefault(f => f.Id == who) is not { Alive: true } one || !_ground.Contains(one.Cell))
        {
            return;
        }

        if (one.Mine)
        {
            Hurt(one, one, one.Life, "Glyphe Daidisse");
            CheckEnd();
        }
        else if (one.Kind!.Id == Grounds.Sporakne)
        {
            Put(one, one, 279, -1000);
            Take(boss, 56);
            Fall(one, one);
            Note("La Sporakne finit son tour sur un de nos glyphes : Korriandre n'est plus invulnérable.", "good");
        }
    }

    private void GroundActs(Fighter foe)
    {
        switch (foe.Kind!.Id)
        {
            case Klime.Boss:
                KlimeActs(foe);
                break;
            case Grounds.Korriandre:
                if (_beat++ % 3 == 1 && Has(foe, 56))
                {
                    _ = Summon(foe, Grounds.Sporakne, 7710);
                }

                if (_dice.Next(2) == 0 && Heroes.Where(h => Lines(h.Cell, foe.Cell) && World.Far(h.Cell, foe.Cell) is > 1 and <= 6).OrderBy(_ => _dice.Next()).FirstOrDefault() is { } drawn)
                {
                    Drag(foe, drawn, 3);
                }

                break;
            case Grounds.Sphincter:
                if (_beat++ % 2 == 0 && Summon(foe, Grounds.Turtles.Keys.ElementAt(_dice.Next(4)), 530) is { } turtle)
                {
                    var spots = Enumerable.Range(0, World.Cells).Where(c => _floor[c] && On(c) is null && World.Far(c, foe.Cell) is >= 4 and <= 14).ToList();
                    if (spots.Count > 0)
                    {
                        turtle.Cell = spots[_dice.Next(spots.Count)];
                        Tell("GameActionFightTeleportOnSameMapMessage", ("actionId", 4L), ("sourceId", (double)foe.Id), ("targetId", (double)turtle.Id), ("cellId", (long)turtle.Cell));
                    }
                }

                break;
            case Grounds.Tengu:
                _openTurns = Math.Max(0, _openTurns - 1);
                if (Has(foe, 86) && Has(foe, 87) && _openTurns == 0)
                {
                    _openTurns = 4;
                    Take(foe, 56);
                    Note("Toison givrée : Tengu Givrefoux n'est plus invulnérable.", "good");
                }
                else if (_openTurns == 0)
                {
                    Put(foe, foe, 56, -1000);
                }

                foreach (var kind in _beat++ % 3 == 0 ? new[] { Grounds.Yokai, Grounds.Yomi }.Where(k => Here(k) is null).Take(1).ToArray() : [])
                {
                    if (Summon(foe, kind, 6940) is { } one)
                    {
                        Put(one, one, 63, -1000);
                    }
                }

                break;
            case Grounds.Shogun when _openTurns > 0 && --_openTurns == 0:
                Put(foe, foe, 56, -1000);
                break;
            case var kind when Grounds.Turtles.TryGetValue(kind, out var turtles):
                Kawabunga(foe, turtles.Grade, turtles.Element, turtles.Effect);
                break;
        }
    }

    private void Kawabunga(Fighter turtle, int grade, int element, int effect)
    {
        foreach (var old in _rums.Where(r => r.From == turtle && --r.Left <= 0).ToList())
        {
            Wear(old);
        }

        Say(turtle, 1019, grade, turtle.Cell, turtle.Id);
        foreach (var near in _fighters.Where(f => f.Alive && f != turtle && World.Far(f.Cell, turtle.Cell) == 1).ToList())
        {
            foreach (var old in _rums.Where(r => r.On == near && r.Slot == World.Slot(element)).ToList())
            {
                Wear(old);
            }

            var rum = new Rum { Uid = ++_uid, From = turtle, On = near, Slot = World.Slot(element), Left = 3 };
            _rums.Add(rum);
            near.Resists[rum.Slot] -= 200;
            Tell("GameActionFightDispellableEffectMessage", ("actionId", (long)effect), ("sourceId", (double)turtle.Id), ("effect", Obj(("$type", "FightTemporaryBoostEffect"), ("uid", rum.Uid), ("targetId", (double)near.Id),
                ("turnDuration", 3L), ("dispelable", 1L), ("spellId", 1019L), ("effectId", (long)effect), ("parentBoostUid", 0L), ("delta", 200L))));
            Note($"{turtle.Name} retire 200 % de résistance à {near.Name}.", near.Mine ? "bad" : "good");
            Show("opened");
        }
    }

    /// <summary>Draws a fighter towards the boss, as far as the way is free.</summary>
    private void Drag(Fighter boss, Fighter hero, int by)
    {
        var ((ax, ay), (bx, by2)) = (World.Point(boss.Cell), World.Point(hero.Cell));
        var (sx, sy, from) = (Math.Sign(ax - bx), Math.Sign(ay - by2), hero.Cell);
        while (by-- > 0 && World.CellAt(bx + sx, by2 + sy) is >= 0 and var next && _floor[next] && On(next) is null)
        {
            (bx, by2, hero.Cell) = (bx + sx, by2 + sy, next);
        }

        if (from != hero.Cell)
        {
            Tell("GameActionFightSlideMessage", ("actionId", 6L), ("sourceId", (double)boss.Id), ("targetId", (double)hero.Id), ("startCellId", (long)from), ("endCellId", (long)hero.Cell));
            Note($"{boss.Name} attire {hero.Name}.", "foe");
            Show("slide");
        }
    }

    private void GroundMoved(Fighter hit)
    {
        if (hit.Kind!.Id == Grounds.Yokai && Here(Grounds.Tengu) is { } boss && Slants(hit.Cell, boss.Cell))
        {
            Put(hit, boss, 87, 2);
            Note("Le Yokaï est déplacé en diagonale du Tengu : premier état.", "good");
        }
    }

    /// <summary>The lantern on oneself (17295) and the weapon (spell 0), told as the game does.</summary>
    private void Special(Fighter hero, int id, int cell, bool bot)
    {
        var (cost, far) = (id == 0 ? 4 : 2, cell < 0 ? 99 : World.Far(hero.Cell, cell));
        var bad = _playing != hero.Id ? "ce n'est pas son tour" : cost > _ap ? "pas assez de PA" : _carried is not null && hero.Id == World.Leader ? "impossible en portant"
            : id == 0 ? (far != 1 ? "l'arme demande d'être à côté" : _casts.GetValueOrDefault(0) > 0 ? "arme déjà utilisée" : null)
            : !Has(hero, 2083) ? "la lanterne demande un monstre de Grobe" : far != 0 ? "lanterne posée au sol : pas reproduit ici" : _casts.GetValueOrDefault(id) > 0 ? "lanterne déjà levée" : null;
        if (bad is not null)
        {
            Refuse($"{bad} ({hero.Name})", bot);
            _links.First(l => l.Id == hero.Id).Tell("GameActionFightNoSpellCastMessage", ("spellLevelId", (long)id));
            return;
        }

        _ap -= cost;
        _casts[id] = _casts.GetValueOrDefault(id) + 1;
        Tell("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)hero.Id));
        if (id == 0)
        {
            Tell("GameActionFightCloseCombatMessage", ("actionId", 0L), ("sourceId", (double)hero.Id), ("silentCast", false), ("verboseCast", true), ("targetId", 0.0), ("destinationCellId", (long)cell), ("critical", 1L), ("weaponGenericId", 8450L));
        }
        else
        {
            Say(hero, id, 1, cell, hero.Id);
        }

        Tell("GameActionFightPointsVariationMessage", ("actionId", 0L), ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("delta", (long)-cost));
        if (id == 0 && On(cell) is { Mine: false } hit)
        {
            var shut = Has(hit, 56);
            Hurt(hero, hit, shut ? 0 : 300, "coup d'arme");
            if (hit.Alive && hit.Kind!.Id == Grounds.Yomi && Here(Grounds.Tengu) is { } boss && Lines(hit.Cell, boss.Cell))
            {
                Put(hit, boss, 86, 2);
                Note("Le Yomi est frappé à l'arme en ligne avec le Tengu : second état.", "good");
            }
        }
        else if (id != 0 && Here(Grounds.Shogun) is { } shogun && World.Far(shogun.Cell, hero.Cell) <= 3)
        {
            Take(shogun, 56);
            _openTurns = 2;
            Note("La lanterne éclaire le Shogun : il n'est plus invulnérable.", "good");
        }

        Points(hero);
        Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 1L));
        Show("cast", new { id = hero.Id, to = cell, spell = id, hits = Array.Empty<object>() });
        CheckEnd();
    }
}
