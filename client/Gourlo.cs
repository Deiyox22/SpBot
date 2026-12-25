using A2B.Relay;
using static SpBot.Client.Link;

namespace SpBot.Client;

/// <summary>
/// Gourlo le Terrible's own rules, from the game's data and measured on the recorded fights (20 to 22 Dec): 200 % resistances; a barrel put
/// down each turn, 6 to 12 cells away, with 7 % of his life. A barrel does not move; from its third turn on, each of its turns takes 200 % off
/// one element (its grade says which) for whoever stands on the four cells beside it, characters included, for three turns.
/// Gourlo stays where he is when a character is beside him (17 times out of 17), else he goes by the shortest way beside the nearest one.
/// </summary>
internal static class Gourlo
{
    public const int Boss = 1051, Barrel = 1080, Ripe = 3, Lasts = 3;

    /// <summary>By grade: the element of the barrel, and the effect that lowers it.</summary>
    public static readonly (int Element, int Effect)[] Grades = [(0, 219), (4, 217), (3, 216), (2, 218), (1, 215)];
}

internal sealed partial class Game
{
    private sealed class Rum
    {
        public long Uid { get; init; }

        public required Fighter From { get; init; }

        public required Fighter On { get; init; }

        public int Slot { get; init; }

        public int Left { get; set; }
    }

    private readonly List<Rum> _rums = [];
    private readonly Dictionary<long, (int Grade, int Turns)> _barrels = [];

    private void PutBarrel(Fighter boss)
    {
        var spots = Enumerable.Range(0, World.Cells).Where(c => _floor[c] && On(c) is null && World.Far(c, boss.Cell) is >= 6 and <= 12).ToList();
        if (spots.Count == 0)
        {
            return;
        }

        var (kind, grade, life) = (World.KindOf(Gourlo.Barrel), _dice.Next(5), Math.Max(1, boss.LifeMax * 190 / 2700));
        var resists = new int[5];
        resists[World.Slot(Gourlo.Grades[grade].Element)] = 100;
        var born = new Fighter { Id = _fighters.Min(f => f.Id) - 1, Name = kind.Name, Kind = kind, Cell = spots[_dice.Next(spots.Count)], Life = life, LifeMax = life, Resists = resists, Summoner = boss.Id };
        _barrels[born.Id] = (grade, 0);
        _fighters.Insert(_fighters.IndexOf(boss) + 1, born);
        Say(boss, 939, 5, born.Cell, 0);
        Tell("GameActionFightSummonMessage", ("actionId", 181L), ("sourceId", (double)boss.Id), ("summons", new List<object?> { Picture(born) }));
        Tell("GameFightShowFighterMessage", ("informations", Picture(born)));
        Note($"{boss.Name} pose un tonneau ({Named(grade)}).", "foe");
        Show("summon");
    }

    private static string Named(int grade) => new[] { "neutre", "air", "eau", "feu", "terre" }[grade];

    private void Say(Fighter by, int spell, int grade, int cell, long target) =>
        Tell("GameActionFightSpellCastMessage", ("sourceId", (double)by.Id), ("targetId", (double)target), ("destinationCellId", (long)cell), ("critical", 1L), ("spellId", (long)spell), ("spellLevel", (long)grade));

    private void BarrelActs(Fighter barrel)
    {
        var (grade, turns) = _barrels[barrel.Id];
        _barrels[barrel.Id] = (grade, ++turns);
        foreach (var old in _rums.Where(r => r.From == barrel && --r.Left <= 0).ToList())
        {
            Wear(old);
        }

        Say(barrel, 261, grade + 1, barrel.Cell, barrel.Id);
        if (turns < Gourlo.Ripe)
        {
            return;
        }

        Say(barrel, 938, grade + 1, barrel.Cell, barrel.Id);
        var (element, effect) = Gourlo.Grades[grade];
        foreach (var near in _fighters.Where(f => f.Alive && f != barrel && World.Far(f.Cell, barrel.Cell) == 1).ToList())
        {
            // Not known to add up from one turn to the next: played without, the harder way.
            foreach (var old in _rums.Where(r => r.On == near && r.Slot == World.Slot(element)).ToList())
            {
                Wear(old);
            }

            var rum = new Rum { Uid = ++_uid, From = barrel, On = near, Slot = World.Slot(element), Left = Gourlo.Lasts };
            _rums.Add(rum);
            near.Resists[rum.Slot] -= 200;
            Tell("GameActionFightDispellableEffectMessage", ("actionId", (long)effect), ("sourceId", (double)barrel.Id), ("effect", Obj(("$type", "FightTemporaryBoostEffect"), ("uid", rum.Uid), ("targetId", (double)near.Id),
                ("turnDuration", (long)Gourlo.Lasts), ("dispelable", 1L), ("spellId", 938L), ("effectId", (long)effect), ("parentBoostUid", 0L), ("delta", 200L))));
            Note($"Le tonneau {Named(grade)} retire 200 % de résistance {Named(grade)} à {near.Name}.", near.Mine ? "bad" : "good");
            Show("opened");
        }
    }

    private void Wear(Rum rum)
    {
        _rums.Remove(rum);
        rum.On.Resists[rum.Slot] += 200;
        Tell("GameActionFightDispellEffectMessage", ("actionId", 951L), ("sourceId", (double)rum.From.Id), ("targetId", (double)rum.On.Id), ("verboseCast", true), ("boostUID", rum.Uid));
    }

    /// <summary>Where Gourlo walks: nowhere beside a character; else the free cell beside one that he reaches first; else as near as he can.</summary>
    private List<int>? GourloWay(Fighter boss)
    {
        if (Heroes.Any(h => World.Far(h.Cell, boss.Cell) == 1))
        {
            return null;
        }

        var ways = Reach(boss.Cell, _fighters.Where(f => f.Alive && f != boss).Select(f => f.Cell).ToHashSet()).Where(w => w.Value.Count <= boss.Kind!.Mp).ToList();
        return ways.Where(w => Heroes.Any(h => World.Far(h.Cell, w.Key) == 1)).OrderBy(w => w.Value.Count).ThenBy(_ => _dice.Next()).Select(w => w.Value).FirstOrDefault()
            ?? ways.OrderBy(w => Heroes.Min(h => World.Far(h.Cell, w.Key))).ThenBy(w => w.Value.Count).Select(w => w.Value).FirstOrDefault();
    }

    /// <summary>Carries a fighter from the next cell, then throws it up to four cells away in line, whatever stands between: read in the fight won on 22 Dec.</summary>
    private const int Throwing = 12810;

    private Fighter? _carried;
    private long _carryState;

    /// <summary>The state Porteur (3), put on the character that carries and taken off when it throws, as in the game.</summary>
    private void Carrier(Fighter hero, bool on)
    {
        if (on)
        {
            _carryState = ++_uid;
            Tell("GameActionFightDispellableEffectMessage", ("actionId", 950L), ("sourceId", (double)hero.Id), ("effect", Obj(("$type", "FightTemporaryBoostStateEffect"), ("uid", _carryState), ("targetId", (double)hero.Id),
                ("turnDuration", -1000L), ("dispelable", 1L), ("spellId", (long)Throwing), ("effectId", 950L), ("parentBoostUid", 0L), ("delta", 3L), ("stateId", 3L))));
        }
        else
        {
            Tell("GameActionFightDispellEffectMessage", ("actionId", 514L), ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("verboseCast", true), ("boostUID", _carryState));
        }
    }

    /// <summary>SPBOT_ESSAI_PORTE=1: every second round the nearest monster is in Deixa's arms when its turn begins (Maître des Pantins, 22 Dec, 12:31).</summary>
    private void Loaded(Fighter hero)
    {
        if (Environment.GetEnvironmentVariable("SPBOT_ESSAI_PORTE") != "1" || hero.Id != World.Leader || _carried is not null || _round % 2 != 0
            || _fighters.Where(f => f.Alive && !f.Mine && f.Kind!.Id != Gourlo.Boss).OrderBy(f => World.Far(f.Cell, hero.Cell)).FirstOrDefault() is not { } load)
        {
            return;
        }

        (_carried, load.Cell) = (load, hero.Cell);
        Tell("GameActionFightCarryCharacterMessage", ("actionId", 50L), ("sourceId", (double)hero.Id), ("targetId", (double)load.Id), ("cellId", (long)load.Cell));
        Carrier(hero, true);
        Note($"{load.Name} est dans les bras de {hero.Name}.", "bad");
    }

    private void Throw(Fighter hero, Spell spell, int cell, bool bot)
    {
        var far = cell < 0 ? 99 : World.Far(hero.Cell, cell);
        var ((ax, ay), (bx, by)) = (World.Point(hero.Cell), World.Point(Math.Max(0, cell)));
        var load = _carried is null && far < 99 ? On(cell) : _carried;
        var bad = _playing != hero.Id ? "ce n'est pas son tour"
            : spell.Ap > _ap ? "pas assez de PA pour porter ou jeter"
            : _carried is null ? far != 1 ? "porter : la cible n'est pas à côté"
                : load is null ? "porter demande une cible"
                : Has(load, 63) ? "trop lourd pour être porté"
                : _onTarget.GetValueOrDefault((spell.Id, load.Id)) > 0 ? "déjà portée ce tour-ci" : null
            : far is < 1 or > 4 ? "jeter hors de portée"
            : ax != bx && ay != by ? "jeter se lance en ligne"
            : !_floor[cell] || On(cell) is not null ? "jeter demande une case libre" : null;
        if (bad is not null)
        {
            Refuse($"{bad} ({hero.Name})", bot);
            _links.First(l => l.Id == hero.Id).Tell("GameActionFightNoSpellCastMessage", ("spellLevelId", (long)spell.Id));
            return;
        }

        var lifts = _carried is null;
        _ap -= spell.Ap;
        Tell("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)hero.Id));
        Say(hero, spell.Id, spell.Grade, cell, lifts ? load!.Id : 0);
        Tell("GameActionFightPointsVariationMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("delta", (long)-spell.Ap), ("actionId", 102L));
        load!.Cell = lifts ? hero.Cell : cell;
        if (lifts)
        {
            _onTarget[(spell.Id, load.Id)] = 1;
        }

        _carried = lifts ? load : null;
        Carrier(hero, lifts);
        Tell(lifts ? "GameActionFightCarryCharacterMessage" : "GameActionFightThrowCharacterMessage", ("actionId", lifts ? 50L : 51L), ("sourceId", (double)hero.Id), ("targetId", (double)load.Id), ("cellId", (long)load.Cell));
        Note(lifts ? $"{hero.Name} porte {load.Name}." : $"{hero.Name} jette {load.Name}.", "me");
        Points(hero);
        Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 1L));
        Show("slide");
    }

    /// <summary>The spells that push one target in line, played on Gourlo and his barrels: by how many cells.</summary>
    private static readonly Dictionary<int, int> Pushes = new() { [12904] = 3, [12756] = 2 };

    private void Pushed(Fighter hero, Fighter hit, int by)
    {
        var ((ax, ay), (bx, by2)) = (World.Point(hero.Cell), World.Point(hit.Cell));
        if (ax != bx && ay != by2)
        {
            return;
        }

        var (sx, sy, from) = (Math.Sign(bx - ax), Math.Sign(by2 - ay), hit.Cell);
        while (by-- > 0 && World.CellAt(bx + sx, by2 + sy) is >= 0 and var next && _floor[next] && On(next) is null)
        {
            (bx, by2, hit.Cell) = (bx + sx, by2 + sy, next);
        }

        if (from != hit.Cell)
        {
            Tell("GameActionFightSlideMessage", ("actionId", 5L), ("sourceId", (double)hero.Id), ("targetId", (double)hit.Id), ("startCellId", (long)from), ("endCellId", (long)hit.Cell));
            Note($"{hit.Name} est poussé par {hero.Name}.", "me");
            Show("slide");
        }
    }
}
