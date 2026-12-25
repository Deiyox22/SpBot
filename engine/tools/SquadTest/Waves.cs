#if !BASELINE
using System.Buffers.Binary;
using A2B.Protocol;
using A2B.Relay;

/// <summary>
/// Fights in waves, alone and with a companion, against a made-up server: the wave comes as the game's client reads it (GameFightNewWaveMessage,
/// then the list of all the fighters in GameFightSynchronizeMessage). No wave fight was ever recorded: the order is the client's code.
/// </summary>
internal sealed class WaveFight
{
    private readonly List<List<long>> _waves;
    private readonly Dictionary<long, int> _cells = [];
    private readonly HashSet<long> _dead = [];
    private readonly List<(string Name, (string, object?)[] Fields)> _script = [];
    private readonly Hero[] _heroes;
    private readonly Action<string, IReadOnlyDictionary<string, object?>> _toAll;
    private int _at;

    /// <param name="heroes">The characters of the fight.</param>
    /// <param name="waves">The monsters of each wave.</param>
    /// <param name="toAll">How a message reaches the bots.</param>
    public WaveFight(Hero[] heroes, List<List<long>> waves, Action<string, IReadOnlyDictionary<string, object?>> toAll)
    {
        (_heroes, _waves, _toAll) = (heroes, waves, toAll);
        var cells = new Queue<int>(Ground.Enemies);
        foreach (var monster in waves.SelectMany(w => w))
        {
            _cells[monster] = cells.Dequeue();
        }

        for (var i = 0; i < heroes.Length; i++)
        {
            _cells[heroes[i].Id] = Ground.Mine[i];
        }
    }

    /// <summary>Whether the next wave comes as soon as the field is empty; else only when the test says so.</summary>
    public bool AtOnce { get; init; } = true;

    /// <summary>As recorded on 17 Dec: the wave's two messages come twice, then each monster is invulnerable until its first turn begins.</summary>
    public bool Invulnerable { get; init; }

    /// <summary>The casts aimed at a monster that could not be hurt.</summary>
    public int Wasted { get; private set; }

    private readonly HashSet<long> _shielded = [];

    public bool Over { get; private set; }

    public int Turns { get; private set; }

    public int Finished { get; private set; }

    /// <summary>The turn ends received while no turn was open.</summary>
    public int Strays { get; private set; }

    public long Playing { get; private set; }

    public List<long> Kills { get; } = [];

    public void Say(string name, params (string Key, object? Value)[] fields) => _toAll(name, fields.ToDictionary(f => f.Key, f => f.Value));

    /// <summary>Where the fights take place: the most open ground of the map, the enemies 5 cells away.</summary>
    public static (int[] Mine, int[] Enemies) Ground { get; private set; }

    public static void ChooseGround(MapStore maps, long map)
    {
        var floor = maps.Walkable(map, true)!;
        var free = Enumerable.Range(0, 560).Where(c => floor[c]).ToList();
        var middle = free.OrderByDescending(c => Enumerable.Range(0, 560).Where(o => Pathfinder.MapDistance(c, o) <= 7).Average(o => floor[o] ? 1.0 : 0)).First();
        var enemies = free.Where(c => Pathfinder.MapDistance(middle, c) == 5).OrderBy(c => Pathfinder.MapDistance(c, free.First(o => Pathfinder.MapDistance(middle, o) == 5))).Take(4).ToArray();
        Ground = ([middle, free.First(c => Pathfinder.MapDistance(middle, c) == 1 && Pathfinder.MapDistance(c, enemies[0]) <= 6)], enemies);
    }

    private static Dictionary<string, object?> Stat(int id, long value) => Hero.Obj(("$type", "CharacterUsableCharacteristicDetailed"), ("characteristicId", (long)id), ("base", value), ("additional", 0L), ("objectsAndMountBonus", 0L), ("alignGiftBonus", 0L), ("contextModif", 0L), ("used", 0L));

    private Dictionary<string, object?> Fighter(long id) => Hero.Obj(
        ("$type", id > 0 ? "GameFightCharacterInformations" : "GameFightMonsterInformations"), ("contextualId", (double)id),
        ("disposition", Hero.Obj(("cellId", (long)(_dead.Contains(id) ? -1 : _cells[id])), ("direction", 1L))),
        ("creatureGenericId", 31L), ("wave", (long)(_waves.FindIndex(w => w.Contains(id)) + 1)),
        ("spawnInfo", Hero.Obj(("teamId", id > 0 ? 0L : 1L), ("alive", !_dead.Contains(id)))),
        ("stats", Hero.Obj(("summoned", false), ("summoner", 0d), ("characteristics", Hero.Obj(("characteristics", new List<object?> { Stat(0, id > 0 ? 5000 : 60), Stat(1, 12), Stat(23, 6) }))))));

    private Dictionary<string, object?> Show(long id)
    {
        var fighter = Fighter(id);
        if (id > 0)
        {
            fighter.Remove("creatureGenericId");
        }

        return fighter;
    }

    public void Open()
    {
        foreach (var id in _heroes.Select(h => h.Id).Concat(_waves[0]))
        {
            Say("GameFightShowFighterMessage", ("informations", Show(id)));
        }

        foreach (var hero in _heroes)
        {
            hero.Bot.OnClient("GameContextReadyMessage", new byte[8]);
        }

        Say("GameFightPlacementPossiblePositionsMessage", ("positionsForChallengers", new List<object?> { (long)Ground.Mine[0], (long)Ground.Mine[1] }), ("positionsForDefenders", new List<object?> { 400L }), ("teamNumber", 0L));
    }

    public void Begin()
    {
        Say("GameFightStartMessage", ("idols", new List<object?>()));
        Synchronize();
        Say("GameFightNewRoundMessage", ("roundNumber", 1L));
    }

    public void Turn(long id)
    {
        Turns++;
        Playing = id;
        Say("GameFightTurnStartMessage", ("id", (double)id), ("waitTime", 300L));
    }

    public void NextWave()
    {
        _at++;
        Say("GameFightNewWaveMessage", ("id", (long)(_at + 1)), ("teamId", 1L), ("nbTurnBeforeNextWave", _at + 1 < _waves.Count ? 3L : -1L));
        Synchronize();
        if (!Invulnerable)
        {
            return;
        }

        Say("GameFightNewWaveMessage", ("id", (long)(_at + 1)), ("teamId", 1L), ("nbTurnBeforeNextWave", 3L));
        Synchronize();
        Say("GameFightTurnListMessage", ("ids", _waves[_at].Select(m => (object?)(double)m).ToList()), ("deadsIds", new List<object?>()));
        Say("SequenceStartMessage", ("sequenceType", 4L), ("authorId", (double)_heroes[0].Id));
        foreach (var monster in _waves[_at])
        {
            _shielded.Add(monster);
            Say("GameActionFightDispellableEffectMessage", ("actionId", 950L), ("sourceId", (double)monster), ("effect", Hero.Obj(("$type", "FightTemporaryBoostStateEffect"), ("uid", 1L), ("targetId", (double)monster), ("turnDuration", -1000L), ("dispelable", 4L), ("spellId", 0L), ("effectId", 950L), ("parentBoostUid", 0L), ("delta", 56L), ("stateId", 56L))));
        }

        Say("SequenceEndMessage", ("actionId", 17L), ("authorId", (double)_heroes[0].Id), ("sequenceType", 4L));
    }

    /// <summary>The monsters' turns: each one loses its protection as its own begins.</summary>
    public void MonstersPlay()
    {
        foreach (var monster in _waves[_at].Where(m => !_dead.Contains(m)))
        {
            Say("GameFightTurnStartMessage", ("id", (double)monster), ("waitTime", 300L));
            if (_shielded.Remove(monster))
            {
                Say("GameActionFightDispellEffectMessage", ("actionId", 0L), ("sourceId", (double)monster), ("targetId", (double)monster), ("verboseCast", true), ("boostUID", 1L));
            }

            Say("GameFightTurnEndMessage", ("id", (double)monster));
        }

        Say("GameFightNewRoundMessage", ("roundNumber", (long)Turns + 1));
    }

    private void Synchronize() => Say("GameFightSynchronizeMessage", ("fighters", _heroes.Select(h => h.Id).Concat(_waves.Take(_at + 1).SelectMany(w => w)).Select(i => (object?)Show(i)).Append(OurSummon()).ToList()));

    /// <summary>A creature of our side: a negative id too, which the bot must not take for an enemy.</summary>
    private Dictionary<string, object?> OurSummon()
    {
        var creature = Show(_waves[0][0]);
        (creature["contextualId"], creature["spawnInfo"]) = (-50d, Hero.Obj(("teamId", 0L), ("alive", true)));
        creature["disposition"] = Hero.Obj(("cellId", (long)Ground.Enemies[3]), ("direction", 1L));
        return creature;
    }

    public void Answer(Hero hero, string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightPlacementPositionRequestMessage":
                _cells[hero.Id] = Convert.ToInt32(fields["cellId"]);
                Say("GameEntitiesDispositionMessage", ("dispositions", new List<object?> { Hero.Obj(("id", (double)hero.Id), ("cellId", fields["cellId"])) }));
                break;
            case "GameActionFightCastRequestMessage" when Playing == hero.Id:
                // Each cast kills one monster: the nearest to the cell aimed at.
                Say("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)hero.Id));
                Say("GameActionFightSpellCastMessage", ("sourceId", (double)hero.Id), ("targetId", 0d), ("destinationCellId", fields["cellId"]), ("critical", 1L), ("spellId", fields["spellId"]), ("spellLevel", 1L));
                Say("GameActionFightPointsVariationMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("delta", -3L), ("actionId", 102L));
                var alive = _waves.Take(_at + 1).SelectMany(w => w).Where(m => !_dead.Contains(m)).ToList();
                if (_shielded.Count > 0 && alive.Count > 0)
                {
                    Wasted++;
                    alive = [];
                }

                if (alive.Count > 0)
                {
                    var hit = alive.OrderBy(m => Pathfinder.MapDistance(_cells[m], Convert.ToInt32(fields["cellId"]))).First();
                    _dead.Add(hit);
                    Kills.Add(hit);
                    Say("GameActionFightLifePointsLostMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hit), ("loss", 60L), ("permanentDamages", 0L), ("elementId", 1L));
                    Say("GameActionFightDeathMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hit));
                }

                Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 1L));
                if (alive.Count == 1)
                {
                    if (_at + 1 >= _waves.Count)
                    {
                        // As recorded: the end comes about a second after the last death.
                        _ = Task.Delay(1100).ContinueWith(_ => End());
                    }
                    else if (AtOnce)
                    {
                        _ = Task.Delay(400).ContinueWith(_ => NextWave());
                    }
                }

                break;
            case "GameMapMovementRequestMessage":
                _cells[hero.Id] = (int)(Convert.ToInt64(((List<object?>)fields["keyMovements"]!)[^1]) & 4095);
                hero.Gets("GameMapMovementMessage", ("keyMovements", fields["keyMovements"]), ("actorId", (double)hero.Id));
                hero.Gets("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 5L));
                break;
            case "GameFightTurnFinishMessage":
                Finished++;
                if (Over || Playing != hero.Id)
                {
                    Strays++;
                    break;
                }

                Playing = 0;
                Say("GameFightTurnEndMessage", ("id", (double)hero.Id));
                break;
        }
    }

    private void End()
    {
        Over = true;
        Playing = 0;
        Say("GameFightEndMessage", ("duration", 10L), ("rewardRate", 0L), ("lootShareLimitMalus", 0L), ("results", new List<object?>()), ("namedPartyTeamsOutcomes", new List<object?>()));
    }
}

internal static class Waves
{
    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data, long _)
    {
        const long farm = 109576705;
        WaveFight.ChooseGround(maps, farm);
        Console.WriteLine($"ground: {string.Join(' ', WaveFight.Ground.Mine)} against {string.Join(' ', WaveFight.Ground.Enemies)}");
        var book = SpellBook.Load(Path.Combine(data, "alea-spells.json"));

        void Ready(Hero hero, bool withBook)
        {
            hero.Slot.Settings.HumanPace = false;
            hero.Slot.Settings.Mode = "farm";
            hero.Gets("CurrentMapMessage", ("mapId", farm));
            if (withBook)
            {
                hero.Gets("SpellListMessage", ("spellPrevisualization", false), ("spells", new List<object?> { Hero.Obj(("spellId", 3386L), ("spellLevel", 1L)) }));
            }
        }

        async Task Solo(string label, bool withBook, List<List<long>> waves, bool between, int turns)
        {
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, "wave" + label + withBook, 3001, "Vague", withBook ? book : null);
            var fight = new WaveFight([hero], waves, (name, fields) => hero.Bot.OnServer(name, fields)) { AtOnce = !between };
            hero.Server = fight.Answer;
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            await until(() => hero.Slot.Name == "Vague", 3);
            Ready(hero, withBook);
            hero.Slot.Settings.Paused = false;
            fight.Say("GameFightStartingMessage", ("fightType", 4L), ("fightId", 5L), ("attackerId", 3001d), ("defenderId", -1d), ("containsBoss", false), ("monsters", new List<object?>()));
            fight.Open();
            label = $"{label}{(withBook ? string.Empty : " (no spell data)")}: ";
            check(label + "ready", await until(() => hero.Count("GameFightReadyMessage") == 1, 8));
            fight.Begin();
            for (var turn = 1; turn <= turns && !fight.Over; turn++)
            {
                fight.Turn(hero.Id);
                var done = turn;
                await until(() => fight.Over || fight.Finished >= done, 20);
                if (between && !fight.Over && turn < turns)
                {
                    // The wave comes while the monsters would play.
                    fight.NextWave();
                    fight.Say("GameFightNewRoundMessage", ("roundNumber", (long)turn + 1));
                    await Task.Delay(300);
                }
            }

            await until(() => fight.Over, 4);
            await Task.Delay(400);
            check(label + $"every monster killed ({fight.Kills.Count}), in {fight.Turns} turn(s)", fight.Over && fight.Kills.Count == waves.Sum(w => w.Count) && fight.Turns == turns);
            check(label + "no turn ended twice or after the fight", fight.Strays == 0 && fight.Finished <= fight.Turns);
            check(label + "our own summon is no enemy", !hero.Lines.Any(l => l.Contains("-50@", StringComparison.Ordinal)));
            check(label + "no error", !hero.Lines.Any(l => l.Contains("error", StringComparison.Ordinal)));
            stop.Cancel();
            await run;
            BotHub.Close(hero.Slot.Id);
            File.WriteAllLines(Path.Combine(data, "waves-" + string.Concat(label.Where(char.IsLetter)) + ".log"), hero.Lines);
        }

        foreach (var withBook in new[] { true, false })
        {
            await Solo("ordinary fight", withBook, [[-1, -2]], false, 1);
            await Solo("wave during the turn", withBook, [[-1], [-2]], false, 1);
            await Solo("wave between turns", withBook, [[-1], [-2]], true, 2);
        }

        await Solo("three waves between turns", true, [[-1], [-2, -3], [-4]], true, 3);

        await InvulnerableAsync();
        foreach (var between in new[] { false, true })
        {
            await DuoAsync(between);
        }

        await DuoAsync(false, true);

        await FollowerAsync();

        // The fight recorded on 17 Dec (Fabrique de Malléfisk): the wave lands in the character's turn, and no monster can be hurt before it plays.
        async Task InvulnerableAsync()
        {
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, "waveshield", 3002, "Vague", book);
            var fight = new WaveFight([hero], [[-1], [-5, -6]], (name, fields) => hero.Bot.OnServer(name, fields)) { Invulnerable = true };
            hero.Server = fight.Answer;
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            await until(() => hero.Slot.Name == "Vague", 3);
            Ready(hero, true);
            hero.Slot.Settings.Paused = false;
            fight.Say("GameFightStartingMessage", ("fightType", 4L), ("fightId", 5L), ("attackerId", 3002d), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
            fight.Open();
            await until(() => hero.Count("GameFightReadyMessage") == 1, 8);
            fight.Begin();
            const string label = "invulnerable wave: ";
            fight.Turn(hero.Id);
            check(label + "the turn ends", await until(() => fight.Finished == 1, 20));
            check(label + $"no cast at monsters that cannot be hurt ({fight.Wasted})", fight.Wasted == 0 && fight.Kills.Count == 1);
            check(label + "a wave received twice comes in once", hero.Lines.Count(l => l.Contains("new monster(s) on the field", StringComparison.Ordinal)) == 1);
            fight.MonstersPlay();
            await Task.Delay(200);
            check(label + "each one is open again after its own turn", new[] { -5, -6 }.All(m => hero.Lines.Count(l => l.Contains($"(56) gone from {m}", StringComparison.Ordinal)) == 1));
            fight.Turn(hero.Id);
            await until(() => fight.Over || fight.Finished >= 2, 20);
            await Task.Delay(1500);
            check(label + $"all killed at the next turn ({fight.Kills.Count})", fight.Over && fight.Kills.Count == 3 && fight.Wasted == 0 && fight.Strays == 0);
            check(label + "the fight is not left, no error", hero.Count("GameContextQuitMessage") == 0 && !hero.Lines.Any(l => l.Contains("error", StringComparison.Ordinal)));
            stop.Cancel();
            await run;
            BotHub.Close(hero.Slot.Id);
            File.WriteAllLines(Path.Combine(data, "waves-shield.log"), hero.Lines);
        }

        // A leader and its follower, each with its own game, in one fight whose wave comes between their turns.
        async Task FollowerAsync()
        {
            using var stop = new CancellationTokenSource();
            var heroes = new[] { new Hero(schemas, maps, data, "wavelead", 5001, "Chef", book), new Hero(schemas, maps, data, "wavefollow", 5002, "Suiveur", book) };
            var fight = new WaveFight(heroes, [[-1], [-2, -3]], (name, fields) => Array.ForEach(heroes, h => h.Bot.OnServer(name, fields))) { AtOnce = false };
            var runs = heroes.Select(h => h.Bot.RunAsync(stop.Token)).ToArray();
            foreach (var hero in heroes)
            {
                hero.Server = fight.Answer;
                hero.Login();
            }

            await until(() => heroes.All(h => h.Slot.Name is "Chef" or "Suiveur"), 3);
            heroes[1].Slot.Settings.Follow = "Chef";
            foreach (var hero in heroes)
            {
                Ready(hero, true);
                hero.Slot.Settings.Paused = false;
            }

            fight.Say("GameFightStartingMessage", ("fightType", 4L), ("fightId", 9L), ("attackerId", 5001d), ("defenderId", -1d), ("containsBoss", false), ("monsters", new List<object?>()));
            fight.Open();
            check("follower in waves: both ready", await until(() => heroes.All(h => h.Count("GameFightReadyMessage") == 1), 8));
            fight.Begin();
            foreach (var hero in heroes)
            {
                fight.Turn(hero.Id);
                var done = fight.Turns;
                await until(() => fight.Over || fight.Finished >= done, 20);
                if (hero == heroes[0])
                {
                    fight.NextWave();
                    await Task.Delay(300);
                }
            }

            await until(() => fight.Over, 4);
            await Task.Delay(400);
            check($"follower in waves: every monster killed ({fight.Kills.Count})", fight.Over && fight.Kills.Count == 3);
            check("follower in waves: no turn ended twice or after the fight", fight.Strays == 0 && fight.Finished <= fight.Turns);
            check("follower in waves: no error", !heroes.SelectMany(h => h.Lines).Any(l => l.Contains("error", StringComparison.Ordinal)));
            stop.Cancel();
            await Task.WhenAll(runs);
            Array.ForEach(heroes, h => BotHub.Close(h.Slot.Id));
        }

        async Task DuoAsync(bool between, bool ordinary = false)
        {
            const long Main = 4001, Partner = 4002;
            using var stop = new CancellationTokenSource();
            var main = new Hero(schemas, maps, data, "duo" + between, Main, "Meneur", book);
            Hero? partner = new Hero(schemas, maps, data, "duo" + between + "-duo", Partner, "Compagnon", book, main.Up, main.Slot);
            main.Whose = id => id == Partner ? partner : main;
            Task partnerRun = Task.CompletedTask;
            var duo = new DuoLink(main.Up, main.Bot, _ => (partner.Bot, () => { }));
            uint revision = 1;

            void Control(int id, long actor)
            {
                var body = new byte[21];
                if (id == DuoState.Begin)
                {
                    body[0] = DuoState.Map;
                    BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(1), actor);
                    BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(9), actor);
                    BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(17), ++revision);
                }
                else
                {
                    BinaryPrimitives.WriteInt64BigEndian(body, actor);
                    BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(8), actor);
                    BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), ++revision);
                }

                duo.OnControl(id, body);
            }

            var status = new byte[38];
            (status[0], status[1], status[2], status[35]) = (1, 1, 1, 1);
            BinaryPrimitives.WriteInt64BigEndian(status.AsSpan(11), Main);
            BinaryPrimitives.WriteInt64BigEndian(status.AsSpan(19), Partner);
            var fight = new WaveFight([main, partner], ordinary ? [[-1, -2, -3]] : [[-1], [-2, -3]], (name, fields) => duo.OnServer(name, fields, null)) { AtOnce = !between };
            main.Server = partner.Server = fight.Answer;
            var runs = new[] { main.Bot.RunAsync(stop.Token), partner.Bot.RunAsync(stop.Token) };
            main.Login();
            partner.Login();
            await until(() => main.Slot.Name == "Meneur" && partner.Slot.Name == "Compagnon", 3);
            main.Slot.Settings.Mode = "farm";
            duo.OnControl(DuoState.Status, status);
            Ready(main, true);
            Ready(partner, true);
            (main.Slot.Settings.Paused, partner.Slot.Settings.Paused) = (false, false);

            // As recorded on 7 Dec: the binding to the fight, the server's own start in an envelope, the cells in one envelope each.
            Control(DuoState.Active, Main);
            duo.OnServer("GameFightStartingMessage", Hero.Obj(("fightType", 4L), ("fightId", 8L), ("attackerId", (double)Main), ("defenderId", -1d), ("containsBoss", false), ("monsters", new List<object?>())), Main);
            await Task.Delay(50);
            fight.Open();
            duo.OnServer("GameFightPlacementPossiblePositionsMessage", Hero.Obj(("positionsForChallengers", new List<object?> { (long)WaveFight.Ground.Mine[0], (long)WaveFight.Ground.Mine[1] }), ("positionsForDefenders", new List<object?>()), ("teamNumber", 0L)), Partner);
            var label = ordinary ? "duo, ordinary fight: " : between ? "duo, wave between turns: " : "duo, wave during the turn: ";
            check(label + "the fight's number is known", await until(() => main.Slot.Squad.FightId == 8, 5));
            check(label + "the main character is ready", await until(() => main.Count("GameFightReadyMessage") == 1, 8));
            Control(DuoState.Active, Partner);
            check(label + "the companion is ready", await until(() => partner.Count("GameFightReadyMessage") == 1, 8));
            fight.Begin();
            foreach (var hero in new[] { main, partner })
            {
                if (fight.Over)
                {
                    break;
                }

                Control(DuoState.Active, hero.Id);
                if (hero == main)
                {
                    // What the fight of 17 Dec refused: a message for the map (5347) while the fight has the hand.
                    check(label + "nothing for the map goes out in a fight", !main.Up.CanAct(Main, false));
                }

                fight.Turn(hero.Id);
                var done = fight.Turns;
                await until(() => fight.Over || fight.Finished >= done, 20);
                if (between && hero == main)
                {
                    fight.NextWave();
                    await Task.Delay(300);
                }
            }

            await until(() => fight.Over, 4);
            await Task.Delay(400);
            check(label + $"every monster killed ({fight.Kills.Count})", fight.Over && fight.Kills.Count == 3);
            check(label + "no turn ended twice or after the fight", fight.Strays == 0 && fight.Finished <= fight.Turns);
            check(label + "placed, not just ready where it stands", !main.Lines.Concat(partner.Lines).Any(l => l.Contains("placement late", StringComparison.Ordinal)));
            check(label + "no error", !main.Lines.Concat(partner.Lines).Any(l => l.Contains("error", StringComparison.Ordinal)));
            stop.Cancel();
            await Task.WhenAll(runs);
            BotHub.Close(main.Slot.Id);
            BotHub.Close(partner.Slot.Id);
            File.WriteAllLines(Path.Combine(data, $"waves-duo-{(between ? "between" : "during")}.log"), main.Lines.Concat(partner.Lines).Order());
        }
    }
}
#endif
