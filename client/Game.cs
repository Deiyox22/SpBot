using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using A2B.Protocol;
using A2B.Relay;
using static SpBot.Client.Link;

namespace SpBot.Client;

internal sealed class Fighter
{
    public long Id { get; init; }

    public string Name { get; init; } = string.Empty;

    public Kind? Kind { get; init; }

    public Character? Who { get; init; }

    public long Summoner { get; init; }

    public int[] Resists { get; init; } = [0, 0, 0, 0, 0];

    public int Cell { get; set; }

    public int Life { get; set; }

    public int LifeMax { get; init; }

    public bool Mine => Id > 0;

    public bool Alive => Life > 0;

    /// <summary>The turn a resting spell comes back.</summary>
    public Dictionary<int, int> Rest { get; } = [];
}

/// <summary>
/// The rules of the training ground: a recorded fight is set up again and played by the bot. The bot and the player go through the same door (<see cref="Handle"/>), and a request against the rules
/// is refused, counted and shown. Everything runs under one lock; what takes time is a task that takes it again.
/// </summary>
internal sealed partial class Game
{
    private const int SpanMs = 170;

    private readonly object _gate = new();
    private readonly Link[] _links;
    private readonly Link _link;
    private readonly HashSet<long> _ready = [];
    private readonly Random _dice;
    private readonly List<Fighter> _fighters = [];
    private readonly Dictionary<int, int> _casts = [];
    private readonly Dictionary<(int, long), int> _onTarget = [];
    private readonly ConcurrentDictionary<int, BlockingCollection<string>> _viewers = new();
    private Scene _place = World.Scenes[0];
    private bool[] _floor = [], _walls = [];
    private long _playing;
    private bool _over;
    private int _leaps;
    private int _ap, _mp, _round, _era, _viewer;
    private int[] _starts = [], _theirs = [];
    private bool _fight, _begun, _held;
    private int _steps;
    private double _speed = 1;
    private DateTime _changed;
    private int _wins, _losses, _refused, _dealt, _taken;

    public Game(Link[] links, int? seed)
    {
        (_links, _link, _dice) = (links, links[0], seed is { } s ? new Random(s) : new Random());
        foreach (var link in links)
        {
            link.Said = (name, fields) => Handle(link.Id, name, fields, true);
        }
    }

    public int Wins => _wins;

    public int Losses => _losses;

    public int Refused => _refused;

    public List<string> Wrong { get; } = [];

    private void Tell(string name, params (string Key, object? Value)[] fields)
    {
        foreach (var link in _links)
        {
            link.Tell(name, fields);
        }
    }

    public void Enter()
    {
        foreach (var link in _links)
        {
            var who = World.Team.First(t => t.Id == link.Id);
            link.Tell("CharacterSelectedSuccessMessage", ("infos", Obj(("id", who.Id), ("name", who.Name), ("level", 200L), ("breed", 9L), ("sex", false))));
            link.Tell("SpellListMessage", ("spellPrevisualization", false), ("spells", who.Spells.Select(s => (object?)Obj(("spellId", (long)s.Id), ("spellLevel", (long)s.Grade))).ToList()));

            // What the gear changes on each spell, as the server says it.
            var changes = new List<object?>();
            foreach (var spell in who.Spells.Where(s => s.Level is not null))
            {
                var plain = spell.Level!;
                foreach (var (type, value) in new[] { (5, plain.Ap - spell.Ap), (6, plain.Interval - spell.Rest), (9, plain.InLine && !spell.Line ? 1 : 0), (10, plain.Los && !spell.Sight ? 1 : 0), (11, plain.MaxPerTurn > 0 ? spell.PerTurn - plain.MaxPerTurn : 0),
                    (12, plain.MaxPerTarget > 0 && spell.PerTarget > 0 ? spell.PerTarget - plain.MaxPerTarget : 0), (13, spell.Max - plain.Range), (1, spell.Boostable && !plain.RangeBoostable ? 1 : 0) })
                {
                    if (value != 0)
                    {
                        changes.Add(Obj(("spellId", (long)spell.Id), ("modificationType", (long)type), ("value", Obj(("base", 0L), ("additional", 0L), ("objectsAndMountBonus", (long)value), ("alignGiftBonus", 0L), ("contextModif", 0L)))));
                    }
                }
            }

            link.Tell("CharacterStatsListMessage", ("stats", Obj(("experience", 0L), ("experienceLevelFloor", 0L), ("experienceNextLevelFloor", 0L), ("kamas", 0L), ("lifePoints", 1L), ("maxLifePoints", 1L), ("spellModifications", changes), ("characteristics", new List<object?>()))));
        }
    }

    /// <summary>Sets a recorded fight up again, leaving whatever was under way.</summary>
    public void Go(string key)
    {
        lock (_gate)
        {
            if (World.Scenes.FirstOrDefault(p => p.Key == key) is not { } place || World.Maps.Walkable(place.Map, true) is not { } floor)
            {
                return;
            }

            var era = ++_era;
            _changed = DateTime.UtcNow;
            if (_fight)
            {
                Note("Combat quitté.", "info");
                CloseFight(null);
            }

            (_place, _floor, _walls) = (place, floor, World.Maps.SightBlocked(place.Map)!);
            Tell("CurrentMapMessage", ("mapId", _place.Map));
            Show("place");
            _ = Task.Delay(Math.Max(300, Ms(700))).ContinueWith(_ =>
            {
                lock (_gate)
                {
                    if (era == _era)
                    {
                        OpenFight();
                    }
                }
            });
        }
    }

    private static Dictionary<string, object?> At(int cell) => Obj(("cellId", (long)cell), ("direction", 1L));

    /// <summary>What the bot or the player asks.</summary>
    public void Handle(long who, string name, IReadOnlyDictionary<string, object?> fields, bool bot)
    {
        lock (_gate)
        {
            int Int(string key) => Convert.ToInt32(fields[key], CultureInfo.InvariantCulture);
            if (!_fight || _fighters.FirstOrDefault(f => f.Id == who) is not { } hero || (bot && !_begun && _link.Slot.Settings.Paused))
            {
                // Between two fights there is nothing to do here; and when the player has taken over, the bot places nobody.
                return;
            }

            switch (name)
            {
                case "GameMapMovementRequestMessage":
                    Walk(hero, Pathfinder.Expand([.. ((List<object?>)fields["keyMovements"]!).Select(k => Convert.ToInt32(k, CultureInfo.InvariantCulture))]), bot);
                    break;
                case "GameFightPlacementPositionRequestMessage":
                    if (_begun || !_starts.Contains(Int("cellId")) || On(Int("cellId")) is not null and var there && there != hero)
                    {
                        Refuse("place de départ interdite", bot);
                        break;
                    }

                    hero.Cell = Int("cellId");
                    Tell("GameEntitiesDispositionMessage", ("dispositions", _fighters.Select(f => (object?)Obj(("id", (double)f.Id), ("cellId", (long)f.Cell), ("direction", 1L))).ToList()));
                    Show("placed");
                    break;
                case "GameFightReadyMessage" when !_begun:
                    _ready.Add(who);
                    if (bot && Heroes.Any(h => !_ready.Contains(h.Id)))
                    {
                        break;
                    }

                    _begun = true;
                    Tell("GameFightStartMessage", ("idols", new List<object?>()));
                    Tell("GameFightSynchronizeMessage", ("fighters", _fighters.Select(f => (object?)Picture(f)).ToList()));
                    Note("Le combat commence.", "info");
                    Show("begin");
                    _ = RunAsync(_era);
                    break;
                case "GameActionFightCastRequestMessage":
                    Cast(hero, Int("spellId"), Int("cellId"), bot);
                    break;
                case "GameFightTurnFinishMessage":
                    if (_playing != who)
                    {
                        Refuse("fin d'un tour qui n'est pas le sien", bot);
                        break;
                    }

                    _playing = 0;
                    Tell("GameFightTurnEndMessage", ("id", (double)who));
                    TurnOver(who);
                    Show("turnEnd");
                    break;
                case "GameContextQuitMessage":
                    Note(bot ? $"Le bot abandonne au tour {_round}." : "Combat abandonné.", "bad");
                    _era++;
                    _losses++;
                    CloseFight(false);
                    Again();
                    break;
            }
        }
    }

    private void Again()
    {
        var era = _era;
        _ = Task.Delay(Math.Max(300, Ms(1200))).ContinueWith(_ =>
        {
            lock (_gate)
            {
                if (era == _era)
                {
                    Go(_place.Key);
                }
            }
        });
    }

    private IEnumerable<Fighter> Heroes => _fighters.Where(f => f.Mine && f.Alive);

    private Fighter? On(int cell) => _fighters.FirstOrDefault(f => f.Alive && f.Cell == cell);

    private void Refuse(string why, bool bot)
    {
        if (bot && (DateTime.UtcNow - _changed < TimeSpan.FromSeconds(1.5) && !_begun || _over))
        {
            // The place was just changed by the window's button, which no game does: what the bot had under way is no fault of its own.
            return;
        }

        _refused += bot ? 1 : 0;
        if (bot)
        {
            Wrong.Add(why);
        }

        Note((bot ? "Refusé au bot : " : "Impossible : ") + why + ".", "bad");
        Show("refused");
    }

    private void Walk(Fighter hero, List<int> cells, bool bot)
    {
        var steps = cells.Count - 1;
        var bad = !_begun || _playing != hero.Id ? "ce n'est pas son tour"
            : steps < 1 || cells[0] != hero.Cell || cells.Any(c => !_floor[c]) ? "chemin impossible"
            : steps > _mp ? "pas assez de PM"
            : cells.Zip(cells.Skip(1)).Any(p => World.Far(p.First, p.Second) != 1) || cells.Skip(1).Any(c => On(c) is not null) ? "chemin bloqué" : null;
        if (bad is not null)
        {
            Refuse(bad, bot);
            var (x, y) = World.Point(hero.Cell);
            _links.First(l => l.Id == hero.Id).Tell("GameMapNoMovementMessage", ("cellX", (long)x), ("cellY", (long)y));
            return;
        }

        Step(hero, cells);
        _mp -= steps;
        Tell("GameActionFightPointsVariationMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("delta", (long)-steps), ("actionId", 129L));
        Points(hero);
        Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 5L));
        Show("walk", new { id = hero.Id, cells });
    }

    private void Step(Fighter who, List<int> cells)
    {
        who.Cell = cells[^1];
        Tell("SequenceStartMessage", ("sequenceType", 5L), ("authorId", (double)who.Id));
        Tell("GameMapMovementMessage", ("keyMovements", Pathfinder.Keys(cells[0], cells[1..]).Select(k => (object?)Convert.ToInt64(k)).ToList()), ("actorId", (double)who.Id));
    }

    private void OpenFight()
    {
        _era++;
        (_fight, _begun, _round, _playing) = (true, false, 0, 0);
        _fighters.Clear();
        _ready.Clear();
        _glyphs.Clear();
        _opened.Clear();
        _rums.Clear();
        _barrels.Clear();
        _worn.Clear();
        _carried = null;
        _nextTotem = _dice.Next(4);
        foreach (var (id, start) in _place.Mine)
        {
            _fighters.Add(new() { Id = id, Name = World.Team.First(t => t.Id == id).Name, Who = World.Team.First(t => t.Id == id), Cell = start.Cell, Life = start.Life, LifeMax = start.Life });
        }

        foreach (var one in _place.Monsters)
        {
            var kind = World.KindOf(one.Kind);
            _fighters.Add(new() { Id = one.Id, Name = kind.Name, Kind = kind, Cell = one.Cell, Life = one.Life, LifeMax = one.Life, Resists = one.Kind == Grounds.Sphincter ? [200, 200, 200, 200, 200] : [.. kind.Resists] });
        }

        // The records keep where each one stood, not the starting cells: those nearest the characters stand for them.
        _theirs = [.. _place.Monsters.Select(m => m.Cell)];
        var taken = _fighters.Select(f => f.Cell).ToHashSet();
        _starts = [.. _place.Mine.Values.Select(m => m.Cell).Concat(Enumerable.Range(0, World.Cells).Where(c => _floor[c] && !taken.Contains(c) && _theirs.All(t => World.Far(t, c) >= 3)).OrderBy(c => _place.Mine.Values.Min(m => World.Far(m.Cell, c))).Take(6)).Distinct()];
        Tell("GameFightStartingMessage", ("fightType", 4L), ("fightId", (long)_era), ("attackerId", (double)World.Leader), ("defenderId", (double)_place.Monsters[0].Id), ("containsBoss", _place.Boss), ("monsters", new List<object?>()));
        Tell("GameFightJoinMessage", ("isTeamPhase", true), ("canBeCancelled", true), ("canSayReady", true), ("isFightStarted", false), ("timeMaxBeforeFightStart", 450L), ("fightType", 4L));
        foreach (var fighter in _fighters)
        {
            Tell("GameFightShowFighterMessage", ("informations", Picture(fighter)));
        }

        foreach (var link in _links)
        {
            link.Bot.OnClient("GameContextReadyMessage", new byte[8]);
        }

        Passives();
        OpeningPassives();

        // SPBOT_ESSAI_ETAT=97: the boss begins with this state, to see that the bot knows what it means.
        if (long.TryParse(Environment.GetEnvironmentVariable("SPBOT_ESSAI_ETAT"), out var state))
        {
            var boss = (_place.Monsters.FirstOrDefault(m => m.Kind == Gourlo.Boss) ?? _place.Monsters[0]).Id;
            Tell("GameActionFightDispellableEffectMessage", ("actionId", 950L), ("sourceId", (double)boss), ("effect", Obj(("$type", "FightTemporaryBoostStateEffect"), ("uid", ++_uid), ("targetId", (double)boss),
                ("turnDuration", -1000L), ("dispelable", 1L), ("spellId", 0L), ("effectId", 950L), ("parentBoostUid", 0L), ("delta", state), ("stateId", state))));
        }

        Tell("GameFightPlacementPossiblePositionsMessage", ("positionsForChallengers", _starts.Select(c => (object?)(long)c).ToList()), ("positionsForDefenders", _theirs.Select(c => (object?)(long)c).ToList()), ("teamNumber", 0L));
        Note($"{_place.Name}.", "fight");
        Show("fight");
    }

    private static Dictionary<string, object?> Stat(int id, long value, long used = 0) => Obj(("$type", "CharacterUsableCharacteristicDetailed"), ("characteristicId", (long)id), ("base", value), ("additional", 0L), ("objectsAndMountBonus", 0L), ("alignGiftBonus", 0L), ("contextModif", 0L), ("used", used));

    private Dictionary<string, object?> Stats(Fighter f)
    {
        var playing = _playing == f.Id;
        List<object?> all = [Stat(0, f.LifeMax), Stat(1, f.Who?.Ap ?? 12, playing && f.Who is not null ? f.Who.Ap - _ap : 0), Stat(23, f.Who?.Mp ?? f.Kind!.Mp, playing && f.Who is not null ? f.Who.Mp - _mp : 0)];
        if (f.Who is { } who)
        {
            all.Add(Stat(19, _place.Range));
            all.AddRange(who.Stats.Select(s => Stat(s.Key, s.Value)));
        }
        else if (f.Kind!.Id != Moon.Boss)
        {
            // Earth, water, air, fire, neutral. Moon's are left to the game's data, as on the server: its totems change them by an effect.
            all.AddRange(new[] { 33, 35, 36, 34, 37 }.Select((id, i) => Stat(id, f.Resists[i])));
        }

        return Obj(("summoned", f.Summoner != 0), ("summoner", (double)f.Summoner), ("characteristics", Obj(("characteristics", all))));
    }

    private Dictionary<string, object?> Picture(Fighter f)
    {
        var shown = Obj(("$type", f.Mine ? "GameFightCharacterInformations" : "GameFightMonsterInformations"), ("contextualId", (double)f.Id), ("disposition", At(f.Cell)), ("wave", 0L),
            ("spawnInfo", Obj(("teamId", f.Mine ? 0L : 1L), ("alive", f.Alive))), ("stats", Stats(f)));
        if (f.Kind is { } kind)
        {
            shown["creatureGenericId"] = (long)kind.Id;
        }

        return shown;
    }

    private void Points(Fighter hero) => Tell("RefreshCharacterStatsMessage", ("fighterId", (double)hero.Id), ("stats", Stats(hero)));

    private int Reaches(Spell spell) => spell.Max + (spell.Boostable ? _place.Range : 0);

    /// <summary>Why a spell cannot be cast there now, or null.</summary>
    private string? CannotCast(Fighter hero, Spell spell, int cell)
    {
        var far = cell < 0 ? 99 : World.Far(hero.Cell, cell);
        var ((ax, ay), (bx, by)) = (World.Point(hero.Cell), World.Point(Math.Max(0, cell)));
        return _playing != hero.Id ? "ce n'est pas son tour"
            : _carried is not null && hero.Id == World.Leader ? $"{spell.Name} : impossible en portant"
            : spell.Ap > _ap ? $"pas assez de PA pour {spell.Name}"
            : far < spell.Min || far > Reaches(spell) ? $"{spell.Name} hors de portée"
            : !_floor[cell] ? "case fermée"
            : spell.Line && ax != bx && ay != by && !(spell.Diagonal && Math.Abs(ax - bx) == Math.Abs(ay - by)) ? $"{spell.Name} se lance en ligne"
            : spell.PerTurn > 0 && _casts.GetValueOrDefault(spell.Id) >= spell.PerTurn ? $"{spell.Name} déjà lancé au maximum"
            : spell.PerTarget > 0 && On(cell) is { } target && _onTarget.GetValueOrDefault((spell.Id, target.Id)) >= spell.PerTarget ? $"{spell.Name} déjà lancé au maximum sur cette cible"
            : hero.Rest.GetValueOrDefault(spell.Id) > _round ? $"{spell.Name} se recharge"
            : spell.Level?.NeedsFighter == true && On(cell) is null ? $"{spell.Name} demande une cible"
            : spell.Level?.NeedsFreeCell == true && On(cell) is not null ? $"{spell.Name} demande une case libre"
            : spell.Sight && !World.Sees(hero.Cell, cell, c => _walls[c] || On(c) is not null) ? $"{spell.Name} : vue bloquée" : null;
    }

    private void Cast(Fighter hero, int id, int cell, bool bot)
    {
        if (id == Throwing && hero.Who!.Spells.FirstOrDefault(s => s.Id == id) is { } throwing)
        {
            Throw(hero, throwing, cell, bot);
            return;
        }

        if (id is 0 or Lantern)
        {
            Special(hero, id, cell, bot);
            return;
        }

        var known = hero.Who!.Spells.FirstOrDefault(s => s.Id == id);
        if (known is not { } spell || CannotCast(hero, spell, cell) is not null)
        {
            Refuse((known is null ? $"sort {id} inconnu" : CannotCast(hero, known, cell)!) + $" ({hero.Name})", bot);
            _links.First(l => l.Id == hero.Id).Tell("GameActionFightNoSpellCastMessage", ("spellLevelId", (long)id));
            if (_carried is not null && hero.Id == World.Leader)
            {
                _links.First(l => l.Id == hero.Id).Tell("TextInformationMessage", ("msgType", 1L), ("msgId", 116L), ("parameters", new List<object?>()));
            }

            return;
        }

        _ap -= spell.Ap;
        _casts[id] = _casts.GetValueOrDefault(id) + 1;
        if (On(cell) is { } aimed)
        {
            _onTarget[(id, aimed.Id)] = _onTarget.GetValueOrDefault((id, aimed.Id)) + 1;
        }

        if (spell.Rest > 0)
        {
            hero.Rest[id] = _round + spell.Rest;
        }

        Tell("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)hero.Id));
        Tell("GameActionFightSpellCastMessage", ("sourceId", (double)hero.Id), ("targetId", (double)(On(cell)?.Id ?? 0)), ("destinationCellId", (long)cell), ("critical", 1L), ("spellId", (long)id), ("spellLevel", (long)spell.Grade));
        Tell("GameActionFightPointsVariationMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("delta", (long)-spell.Ap), ("actionId", 102L));
        var hits = new List<object>();
        if (spell.Level is { } level)
        {
            foreach (var hit in _fighters.Where(f => f.Alive && !f.Mine && World.Far(f.Cell, cell) <= spell.Radius).ToList())
            {
                Strike(hero, hit, spell, level, World.Far(hit.Cell, cell), hits);
            }
        }

        if (On(cell) is { Mine: true } friend && friend != hero && Shoves.TryGetValue(id, out var thrown) && Here(Klime.Boss) is not null)
        {
            Shoved(hero, friend, thrown);
        }

        Heal(hero, spell, cell, hits);
        if (World.Leaps.ContainsKey(id) && cell != hero.Cell && On(cell) is null)
        {
            hero.Cell = cell;
            Tell("GameActionFightTeleportOnSameMapMessage", ("actionId", 4L), ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("cellId", (long)cell));
            Note($"{hero.Name} se téléporte avec {spell.Name}.", "me");
            _leaps++;
        }
        else if (hits.Count == 0)
        {
            Note(spell.Level is null ? $"{hero.Name} lance {spell.Name} (effet pas reproduit ici)." : $"{hero.Name} lance {spell.Name} dans le vide.", "me");
        }

        Points(hero);
        Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 1L));
        Show("cast", new { id = hero.Id, to = cell, spell = id, hits });
        CheckEnd();
    }

    /// <summary>One monster hit by a character's spell: by the game's formula, then by what this spell really did in the recorded fights.</summary>
    private void Strike(Fighter hero, Fighter hit, Spell spell, SpellLevel level, int off, List<object> hits)
    {
        if (!hit.Alive)
        {
            return;
        }

        int Stat(int id) => hero.Who!.Stats.GetValueOrDefault(id);
        var elements = level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies).Select(e => e.Element == 5 ? World.Best(Stat) : e.Element).ToHashSet();
        if (hit.Kind!.Id == Moon.Shade)
        {
            // Invulnerable: whoever hits it takes its place.
            hits.Add(new { id = hit.Id, loss = 0, dead = false });
            Lose(hero, hit, 0);
            Note($"{hero.Name} : {spell.Name}, Darkli Moon est invulnérable.", "bad");
            Swap(hit, hero, 920);
            return;
        }

        var ratios = hero.Who!.Ratios.GetValueOrDefault(spell.Id) is { Length: > 0 } all ? all : [1.0];
        var amount = (int)(World.Plain(level, Stat, e => hit.Resists[World.Slot(e)]) * ratios[_dice.Next(ratios.Length)] * Math.Max(0.2, 1 - (0.1 * off)));
        var before = hit.Life;
        amount = Withstood(hero, hit) is >= 0 and var least ? least : OpeningWithstood(hero, hit, amount);
        hits.Add(Hurt(hero, hit, amount, spell.Name));
        Answer(hero, hit, elements, level.Effects.Count(e => e.Element >= 0 && e.HitsEnemies), before - hit.Life);
        OpeningAnswer(hero, hit, elements);
        Restore(hero, hero, (int)((before - hit.Life) * Stolen(level) / 2), spell.Name);
        if (hit.Alive && Moon.Totems.TryGetValue(hit.Kind.Id, out var totem) && elements.Contains(totem.Element))
        {
            Drawn(hit, hero);
        }
        else if (!hit.Alive)
        {
            Settle(null);
            foreach (var rum in _rums.Where(r => r.From == hit).ToList())
            {
                Wear(rum);
            }
        }
        else if (hit.Kind.Id is Gourlo.Boss or Gourlo.Barrel && off == 0 && Pushes.TryGetValue(spell.Id, out var by))
        {
            Pushed(hero, hit, by);
        }
        else if (off == 0 && Shoves.TryGetValue(spell.Id, out var cells) && Here(Klime.Boss) is not null)
        {
            Shoved(hero, hit, cells);
        }
        else if (off == 0 && level.Pushes && (Movable(hit) || Has(hit, Opening.Zombi)))
        {
            Nudged(hero, hit, Pushes.GetValueOrDefault(spell.Id, 1));
        }
    }

    private void Lose(Fighter from, Fighter to, int loss) =>
        Tell("GameActionFightLifePointsLostMessage", ("sourceId", (double)from.Id), ("targetId", (double)to.Id), ("loss", (long)loss), ("permanentDamages", to.Mine ? (long)(loss / 10) : 0L), ("elementId", 2L));

    private object Hurt(Fighter from, Fighter to, int amount, string with)
    {
        var loss = Math.Min(to.Life, amount);
        to.Life -= loss;
        if (to.Mine)
        {
            _taken += loss;
            _worn[to.Id] = _worn.GetValueOrDefault(to.Id) + (loss / 10);
        }
        else if (from.Mine)
        {
            _dealt += loss;
        }

        Lose(from, to, loss);
        Note($"{from.Name} : {with}, {to.Name} perd {loss} PV{(to.Alive ? string.Empty : " et tombe")}.", from.Mine ? "me" : "foe");
        if (!to.Alive)
        {
            Tell("GameActionFightDeathMessage", ("sourceId", (double)from.Id), ("targetId", (double)to.Id));
        }

        return new { id = to.Id, loss, dead = !to.Alive };
    }

    private void CheckEnd()
    {
        if (!_fight || (Heroes.Any() && _fighters.Any(f => !f.Mine && f.Alive && f.Summoner == 0)))
        {
            return;
        }

        // The summons fall with who made them, as on the server.
        foreach (var left in _fighters.Where(f => f.Alive && f.Summoner != 0).ToList())
        {
            Fall(left, left);
        }

        var won = Heroes.Any();
        (_wins, _losses) = won ? (_wins + 1, _losses) : (_wins, _losses + 1);
        Note(won ? $"Victoire au tour {_round}." : $"Défaite au tour {_round}.", won ? "good" : "bad");
        _playing = 0;
        _over = true;
        var era = ++_era;
        Show("over", new { won });
        _ = Task.Delay(Math.Max(300, Ms(1400))).ContinueWith(_ =>
        {
            lock (_gate)
            {
                if (era == _era)
                {
                    CloseFight(won);
                    Go(_place.Key);
                }
            }
        });
    }

    private void CloseFight(bool? won)
    {
        (_fight, _begun, _over, _playing) = (false, false, false, 0);
        Tell("GameFightEndMessage", ("duration", 10L), ("rewardRate", 0L), ("lootShareLimitMalus", 0L), ("namedPartyTeamsOutcomes", new List<object?>()),
            ("results", new List<object?>(won is null ? [] : [Obj(("$type", "FightResultPlayerListEntry"), ("id", (double)World.Leader), ("outcome", won.Value ? 2L : 0L), ("wave", 0L), ("alive", won.Value))])));
        _fighters.Clear();
    }

    private int Ms(double ms) => (int)Math.Max(1, ms / _speed);

    /// <summary>The turns, one after the other, until the fight of this era is over.</summary>
    private async Task RunAsync(int era)
    {
        try
        {
            while (true)
            {
                lock (_gate)
                {
                    if (era != _era)
                    {
                        return;
                    }

                    _round++;
                    Tell("GameFightNewRoundMessage", ("roundNumber", (long)_round));
                }

                var played = new HashSet<long>();
                while (true)
                {
                    Fighter? next;
                    lock (_gate)
                    {
                        if (era != _era)
                        {
                            return;
                        }

                        next = _fighters.FirstOrDefault(f => f.Alive && !played.Contains(f.Id));
                    }

                    if (next is null)
                    {
                        break;
                    }

                    played.Add(next.Id);
                    if (!await TurnAsync(era, next))
                    {
                        return;
                    }

                    if (!next.Mine)
                    {
                        if (!await FoeAsync(era, next.Id))
                        {
                            return;
                        }

                        continue;
                    }

                    while (true)
                    {
                        lock (_gate)
                        {
                            if (era != _era)
                            {
                                return;
                            }

                            if (_playing != next.Id)
                            {
                                break;
                            }
                        }

                        await Task.Delay(20);
                    }
                }
            }
        }
        catch (Exception e)
        {
            Note("Erreur du terrain d'essai : " + e.Message, "bad");
            Wrong.Add(e.ToString());
        }
    }

    private async Task<bool> TurnAsync(int era, Fighter who)
    {
        // Held: the turn waits here, one at a time with "Tour suivant".
        while (_held && _steps == 0)
        {
            await Task.Delay(40);
            if (era != _era)
            {
                return false;
            }
        }

        await Task.Delay(Ms(350));
        lock (_gate)
        {
            if (era != _era)
            {
                return false;
            }

            _steps = Math.Max(0, _steps - 1);
            _playing = who.Id;
            if (who.Who is { } mine)
            {
                (_ap, _mp) = (mine.Ap, mine.Mp);
                _casts.Clear();
                _onTarget.Clear();
                Loaded(who);
                Points(who);
            }

            Tell("GameFightTurnStartMessage", ("id", (double)who.Id), ("waitTime", 300L));
            OpeningTurn(who);
            Show("turn");
            return who.Who is null || !Doomed(who) || era == _era;
        }
    }

    /// <summary>A monster's turn: it comes within reach, strikes, or heals its worst wounded friend.</summary>
    private async Task<bool> FoeAsync(int era, long id)
    {
        List<int>? way = null;
        Fighter foe;
        lock (_gate)
        {
            if (era != _era || _fighters.FirstOrDefault(f => f.Id == id) is not { Alive: true } found)
            {
                return era == _era;
            }

            foe = found;
            // SPBOT_ESSAI_MORT=1: Deixa falls in round 2, to see what the others do then.
            if (_round >= 2 && Environment.GetEnvironmentVariable("SPBOT_ESSAI_MORT") == "1" && Heroes.FirstOrDefault(h => h.Id == World.Leader) is { } doomed && Heroes.Count() > 1)
            {
                Hurt(foe, doomed, doomed.Life, "Mort d'essai");
            }

            MoonActs(foe);
            TurningActs(foe);
            OpeningActs(foe);
            if (era != _era)
            {
                return false;
            }

            var gourlo = foe.Kind!.Id == Gourlo.Boss;
            if (gourlo)
            {
                PutBarrel(foe);
                way = GourloWay(foe);
            }
            else if (Grounds.Turtles.ContainsKey(foe.Kind.Id) && foe.Alive)
            {
                // Its spell cast, it walks to the characters and does nothing else.
                way = Reach(foe.Cell, _fighters.Where(f => f.Alive && f != foe).Select(f => f.Cell).ToHashSet()).Where(w => w.Value.Count <= 3 && w.Value.Count > 0)
                    .OrderBy(w => Heroes.Min(h => World.Far(h.Cell, w.Key))).Select(w => w.Value).FirstOrDefault();
            }
            else if (foe.Kind.Id == Gourlo.Barrel)
            {
                BarrelActs(foe);
            }
            else if (foe.Kind!.Attacks.Length > 0 && foe.Alive)
            {
                var taken = _fighters.Where(f => f.Alive && f != foe).Select(f => f.Cell).ToHashSet();
                var reach = Reach(foe.Cell, taken);
                var spots = reach.Where(r => r.Value.Count <= foe.Kind.Mp && CanHit(foe, r.Key).Count > 0);
                way = foe.Kind.Style is "range" or "heal"
                    ? spots.OrderByDescending(r => Heroes.Min(h => World.Far(r.Key, h.Cell))).ThenBy(r => r.Value.Count).Select(r => r.Value).FirstOrDefault()
                    : spots.OrderBy(r => r.Value.Count).Select(r => r.Value).FirstOrDefault();
                way ??= reach.Where(r => r.Value.Count <= foe.Kind.Mp).OrderBy(r => Heroes.Min(h => WalkFar(r.Key, h.Cell, taken))).ThenBy(r => r.Value.Count).Select(r => r.Value).FirstOrDefault();
            }

            if (way is { Count: > 0 })
            {
                List<int> cells = [foe.Cell, .. way];
                Step(foe, cells);
                Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)id), ("sequenceType", 5L));
                Show("walk", new { id, cells });
            }
        }

        await Task.Delay(Ms(250 + ((way?.Count ?? 0) * SpanMs)));
        for (var blow = 0; blow < (foe.Kind!.Attacks.Length == 0 || Grounds.Turtles.ContainsKey(foe.Kind.Id) ? 0 : foe.Kind.Id == Klime.Boss ? Math.Min(foe.Kind.Hits, _klimeTurns) : foe.Kind.Hits); blow++)
        {
            lock (_gate)
            {
                if (era != _era)
                {
                    return false;
                }

                if (!foe.Alive || CanHit(foe, foe.Cell) is not { Count: > 0 } choices)
                {
                    break;
                }

                // Its attacks come as often as they were seen.
                // Gourlo: his cannonball once, then his blows beside him.
                if (foe.Kind.Id == Gourlo.Boss)
                {
                    choices = [.. choices.Where(c => c.Item1.Spell == (blow == 0 ? 940 : 941))];
                    if (choices.Count == 0)
                    {
                        continue;
                    }
                }

                var (attack, aim) = choices[_dice.Next(choices.Count)];
                Tell("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)id));
                Tell("GameActionFightSpellCastMessage", ("sourceId", (double)id), ("targetId", (double)aim.Id), ("destinationCellId", (long)aim.Cell), ("critical", 1L), ("spellId", (long)attack.Spell), ("spellLevel", 1L));
                var hit = Hurt(foe, aim, attack.Losses[_dice.Next(attack.Losses.Length)] * (foe.Kind.Id == Gourlo.Boss ? 100 - aim.Resists[World.Slot(2)] : Rage(foe, attack.Spell)) / 100, attack.Spell == 0 ? "attaque" : BotHub.SpellName(attack.Spell));
                Tell("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)id), ("sequenceType", 1L));
                Show("cast", new { id, to = aim.Cell, spell = 0, hits = new[] { hit } });
                CheckEnd();
                if (era != _era)
                {
                    return false;
                }
            }

            await Task.Delay(Ms(520));
        }

        lock (_gate)
        {
            if (era != _era)
            {
                return false;
            }

            _playing = 0;
            Tell("GameFightTurnEndMessage", ("id", (double)id));
            TurnOver(id);
            return true;
        }
    }

    /// <summary>The attacks a monster could make from a cell, and on whom.</summary>
    private List<(Attack, Fighter)> CanHit(Fighter foe, int cell) => [.. Heroes.Where(h => World.Sees(cell, h.Cell, c => c != foe.Cell && (_walls[c] || On(c) is not null)))
        .SelectMany(h => foe.Kind!.Attacks.Where(a => World.Far(cell, h.Cell) >= a.Min && World.Far(cell, h.Cell) <= a.Max).Select(a => (a, h)))];

    private int WalkFar(int from, int to, HashSet<int> taken) => World.Far(from, to) <= 1 ? 0 : Pathfinder.Find(_floor, taken.Where(c => c != to).ToHashSet(), from, to, true)?.Count ?? 500 + World.Far(from, to);

    private Dictionary<int, List<int>> Reach(int from, HashSet<int> taken)
    {
        var ways = new Dictionary<int, List<int>> { [from] = [] };
        var open = new Queue<int>([from]);
        while (open.TryDequeue(out var cell))
        {
            var (x, y) = World.Point(cell);
            foreach (var next in new[] { World.CellAt(x + 1, y), World.CellAt(x - 1, y), World.CellAt(x, y + 1), World.CellAt(x, y - 1) })
            {
                if (next >= 0 && _floor[next] && !taken.Contains(next) && ways[cell].Count < 12 && !ways.ContainsKey(next))
                {
                    ways[next] = [.. ways[cell], next];
                    open.Enqueue(next);
                }
            }
        }

        return ways;
    }

    // ---- The player and the window ----

    /// <summary>What the window asks: a button, or a click on a cell.</summary>
    public void Command(JsonElement ask)
    {
        var what = ask.GetProperty("do").GetString();
        var cell = ask.TryGetProperty("cell", out var c) ? c.GetInt32() : -1;
        var slot = _link.Slot;
        switch (what)
        {
            case "place":
                Go(ask.GetProperty("key").GetString() ?? string.Empty);
                break;
            case "bot":
                slot.SetPaused(!ask.GetProperty("on").GetBoolean());
                slot.Wake?.Invoke();
                Show("settings");
                break;
            case "hold":
                (_held, _steps) = (ask.GetProperty("on").GetBoolean(), 0);
                Show("settings");
                break;
            case "next":
                _steps = 1;
                break;
            case "speed":
                Speed(ask.GetProperty("value").GetDouble());
                break;
            case "end" when slot.Settings.Paused:
                Handle(_playing, "GameFightTurnFinishMessage", Obj(), false);
                break;
            case "ready" when slot.Settings.Paused:
                Handle(World.Leader, "GameFightReadyMessage", Obj(), false);
                break;
            case "cast" when slot.Settings.Paused && cell is >= 0 and < World.Cells:
                Handle(_playing, "GameActionFightCastRequestMessage", Obj(("spellId", (long)ask.GetProperty("spell").GetInt32()), ("cellId", (long)cell)), false);
                break;
            case "click" when slot.Settings.Paused && cell is >= 0 and < World.Cells:
                Click(cell);
                break;
        }
    }

    public void Speed(double value)
    {
        _speed = Math.Clamp(value, 0.5, 20);
        foreach (var link in _links)
        {
            link.Slot.Settings.HumanPace = _speed < 5;
            link.Slot.Settings.PaceMs = (int)(600 / _speed);
        }

        Show("settings");
    }

    private void Click(int cell)
    {
        lock (_gate)
        {
            if (_fight && !_begun && _starts.Contains(cell))
            {
                Handle(World.Leader, "GameFightPlacementPositionRequestMessage", Obj(("cellId", (long)cell)), false);
            }
            else if (_begun && _fighters.FirstOrDefault(f => f.Id == _playing && f.Mine) is { } hero
                && Pathfinder.Find(_floor, _fighters.Where(f => f.Alive && f != hero).Select(f => f.Cell).ToHashSet(), hero.Cell, cell, true) is { Count: > 0 } way)
            {
                Walk(hero, [hero.Cell, .. way], false);
            }
        }
    }

    /// <summary>The fight told line by line, for the trials.</summary>
    public List<string> Story { get; } = [];

    private void Note(string text, string tone)
    {
        lock (_gate)
        {
            Story.Add($"t{_round} {text}");
            if (Story.Count > 4000)
            {
                Story.RemoveRange(0, 1000);
            }
        }

        Send(new { t = "log", text, tone, round = _round });
    }

    private void Show(string what, object? fx = null)
    {
        lock (_gate)
        {
            Send(new { t = "state", what, fx, state = State() });
        }
    }

    private object State()
    {
        var acting = _fighters.FirstOrDefault(f => f.Id == _playing && f.Who is not null) ?? Heroes.FirstOrDefault();
        return new
        {
            place = _place.Key, fight = _fight, begun = _begun, round = _round, playing = _playing, ap = _ap, mp = _mp, apMax = acting?.Who?.Ap ?? 0, mpMax = acting?.Who?.Mp ?? 0, range = _place.Range,
            bot = !_link.Slot.Settings.Paused, held = _held, speed = _speed, hero = acting?.Id ?? World.Leader,
            starts = _fight && !_begun ? _starts : [], theirs = _fight && !_begun ? _theirs : [],
            fighters = _fighters.Select(f => new { id = f.Id, name = f.Name, kind = f.Kind?.Style ?? (f.Id == World.Leader ? "me" : "mate"), look = f.Kind?.Id ?? 0, cell = f.Cell, life = f.Life, max = f.LifeMax }),
            glyphs = _glyphs.Select(g => new { g.Cell, g.Kind }).Concat(_checkers.Values.SelectMany(c => c).Select(c => new { Cell = c, Kind = 2815 })).Concat(_chains.Values.Select(c => new { Cell = c, Kind = 2816 })),
            spells = acting?.Who?.Spells.Where(s => s.Level is not null).Select(s => new { s.Id, left = s.PerTurn > 0 ? s.PerTurn - _casts.GetValueOrDefault(s.Id) : 99, rest = Math.Max(0, acting.Rest.GetValueOrDefault(s.Id) - _round) }) ?? [],
            score = new { wins = _wins, losses = _losses, refused = _refused, dealt = _dealt, taken = _taken },
        };
    }

    /// <summary>What never changes: the fights and the characters' spells.</summary>
    public object Book() => new
    {
        t = "book",
        places = World.Scenes.Select(p =>
        {
            var (floor, walls) = (World.Maps.Walkable(p.Map, true)!, World.Maps.SightBlocked(p.Map)!);
            return new { p.Key, p.Name, p.Text, p.Boss, p.Map, ground = Enumerable.Range(0, World.Cells).Where(c => floor[c]), walls = Enumerable.Range(0, World.Cells).Where(c => walls[c] && !floor[c]) };
        }),
        heroes = World.Team.Select(t => new { t.Id, t.Name, spells = t.Spells.Where(s => s.Level is not null).Select(s => new { s.Id, s.Name, s.Ap, s.Min, s.Max, s.Boostable, s.Sight, s.Line, s.Diagonal, s.Radius }) }),
    };

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    private string _mind = string.Empty;

    /// <summary>What the bot is thinking, sent when it changes.</summary>
    public void Mind()
    {
        var slot = (_playing == World.Mate ? _links[^1] : _link).Slot;
        var mind = JsonSerializer.Serialize(new { t = "mind", doing = slot.Doing, why = slot.Why, plan = slot.Plan, aim = slot.Aim }, Json);
        if (mind != _mind)
        {
            Raw(_mind = mind);
        }
    }

    private void Send(object message) => Raw(JsonSerializer.Serialize(message, Json));

    private void Raw(string line)
    {
        foreach (var viewer in _viewers.Values)
        {
            viewer.TryAdd(line);
        }
    }

    public (int Id, BlockingCollection<string> Lines) Watch()
    {
        lock (_gate)
        {
            var lines = new BlockingCollection<string>(2000)
            {
                JsonSerializer.Serialize(Book(), Json),
                JsonSerializer.Serialize(new { t = "state", what = "hello", state = State() }, Json),
            };
            if (_mind.Length > 0)
            {
                lines.Add(_mind);
            }

            var id = ++_viewer;
            _viewers[id] = lines;
            return (id, lines);
        }
    }

    public void Unwatch(int id) => _viewers.TryRemove(id, out _);
}
