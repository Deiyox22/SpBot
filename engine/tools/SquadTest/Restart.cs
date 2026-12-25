#if !BASELINE
using System.Buffers.Binary;
using A2B.Protocol;
using A2B.Relay;

/// <summary>
/// A server for what comes after a stop, an abandon or a defeat: dungeons and Songes, alone or with a companion, whose fights can be ones
/// where nothing can be hurt, and which can leave a message out or refuse a launch. What the game really leaves out is not known: these
/// are the cases the bot must get out of, not recordings.
/// </summary>
internal sealed class StubbornWorld
{
    private const long Well = 195559424;
    private readonly List<long> _left = [];
    private readonly List<Hero> _heroes = [];
    private DuoLink? _duo;
    private uint _revision = 1;
    private long _playing;
    private bool _open, _begun;
    private int _round, _inside, _fight;

    public StubbornWorld(Hero main, Hero? partner = null)
    {
        Main = main;
        Partner = partner;
        _heroes.Add(main);
        main.Server = Answer;
        main.Login();
        main.Gets("InventoryContentMessage", ("objects", new List<object?> { Key(1, DungeonWorld.First), Key(2, DungeonWorld.Second) }), ("kamas", 0L));
        if (partner is not null)
        {
            _heroes.Add(partner);
            partner.Server = Answer;
            // Below the level of a New Hand, which would take the control first.
            partner.Gets("CharacterSelectedSuccessMessage", ("infos", Hero.Obj(("id", partner.Id), ("name", partner.Name), ("level", 100L), ("breed", 9L), ("sex", false))));
            main.Whose = id => id == partner.Id ? partner : main;
            _duo = new DuoLink(main.Up, main.Bot, _ => (partner.Bot, () => { }));
            var status = new byte[38];
            (status[0], status[1], status[2], status[35]) = (1, 1, 1, 1);
            BinaryPrimitives.WriteInt64BigEndian(status.AsSpan(11), main.Id);
            BinaryPrimitives.WriteInt64BigEndian(status.AsSpan(19), partner.Id);
            _duo.OnControl(DuoState.Status, status);
            Bind(DuoState.Begin, main.Id);
            Accepted();
        }
    }

    public Hero Main { get; }

    public Hero? Partner { get; }

    public List<(DateTime At, int Dungeon)> Launches { get; } = [];

    public List<DateTime> Runs { get; } = [];

    /// <summary>In the fights: nothing can be hurt (they last until they are left), or they end by themselves.</summary>
    public bool Immune { get; set; }

    public bool Wins { get; set; }

    /// <summary>A fight that goes on until the test ends it.</summary>
    public bool Holds { get; set; }

    /// <summary>The end of a fight is not told (GameFightEndMessage), the character is just back on the map.</summary>
    public bool EndUntold { get; set; }

    /// <summary>The end of a Songe is not told; it is said when asked for.</summary>
    public bool RunEndUntold { get; set; }

    /// <summary>The launches (a dungeon's, a Songe's) refused before one works.</summary>
    public int Refuses { get; set; }

    /// <summary>Whether a Songe is under way for the server.</summary>
    public bool RunActive { get; private set; }

    /// <summary>Where the character is once out of a fight.</summary>
    public long Home { get; set; } = DungeonWorld.Outside;

    /// <summary>Soul stones: the uids used, and what is left in the pile.</summary>
    public List<long> Used { get; } = [];

    public Dictionary<long, long> Bag { get; } = [];

    public void SendBag() => Main.Gets("InventoryContentMessage", ("objects", Bag.Where(b => b.Value > 0).Select(b => (object?)Hero.Obj(("objectUID", b.Key), ("objectGID", b.Key >= 900 ? 10418L : 10417L), ("quantity", b.Value), ("position", 63L),
        ("effects", new List<object?> { Hero.Obj(("$type", "ObjectEffectDice"), ("actionId", 623L), ("diceNum", 5L), ("diceSide", 0L), ("diceConst", 3397L)) }))).ToList()), ("kamas", 0L));

    public bool Busy => _open;

    public int Fights { get; private set; }

    public int TurnsEnded { get; private set; }

    private static Dictionary<string, object?> Key(long uid, int dungeon) => Hero.Obj(("objectUID", uid), ("objectGID", (long)BotHub.KeyOf(dungeon)), ("quantity", 9L), ("position", 63L), ("effects", new List<object?>()));

    private void Say(string name, params (string Key, object? Value)[] fields)
    {
        var all = fields.ToDictionary(f => f.Key, f => f.Value);
        if (_duo is { } duo)
        {
            duo.OnServer(name, all, null);
        }
        else
        {
            Main.Bot.OnServer(name, all);
        }
    }

    private void Bind(int kind, long actor)
    {
        if (_duo is not { } duo)
        {
            return;
        }

        var body = new byte[21];
        var at = kind == DuoState.Begin ? 1 : 0;
        body[0] = kind == DuoState.Begin ? DuoState.Map : (byte)0;
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(at), actor);
        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(at + 8), actor);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(at + 16), ++_revision);
        duo.OnControl(kind, body);
    }

    /// <summary>The client accepts the binding to the map.</summary>
    private void Accepted()
    {
        if (_duo is { } duo)
        {
            Main.Up.SetDuo(Main.Up.Duo! with { Ready = true });
            duo.OnAccepted();
        }
    }

    public void Arrive(long map, params (long, int)[] groups)
    {
        if (_duo is { } duo)
        {
            duo.OnServer("CurrentMapMessage", Hero.Obj(("mapId", map)), Main.Id);
        }

        Main.Arrives(map, 281, groups);
    }

    public void Outside()
    {
        _inside = 0;
        Arrive(Home);
    }

    public void Room(int dungeon)
    {
        _inside = dungeon;
        Arrive(DungeonWorld.Room(dungeon), (-1, 281));
    }

    private void State()
    {
        var json = RunActive
            ? "{\"active\":true,\"canControl\":true,\"dreamer\":\"Test\",\"current\":1,\"fightMap\":0,\"fightDone\":true,\"points\":0,\"sandglass\":0,\"salles\":[{\"id\":1,\"d\":1,\"k\":1,\"done\":false}],\"wells\":[]}"
            : "{\"active\":false}";
        Main.Gets("SongeRunStateMessage", ("json", json));
    }

    private void Answer(Hero hero, string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "DungeonLaunchRequestMessage":
                if (Refuses > 0)
                {
                    Refuses--;
                    return;
                }

                lock (Launches)
                {
                    Launches.Add((DateTime.UtcNow, Convert.ToInt32(fields["dungeonId"])));
                }

                Room(Convert.ToInt32(fields["dungeonId"]));
                break;
            case "ObjectUseMessage":
                lock (Used)
                {
                    Used.Add(Convert.ToInt64(fields["objectUID"]));
                }

                if (Refuses > 0)
                {
                    Refuses--;
                    return;
                }

                Bag[Convert.ToInt64(fields["objectUID"])]--;
                Fight();
                SendBag();
                break;
            case "GameRolePlayAttackMonsterRequestMessage":
                Fight();
                break;
            case "BreachTeleportRequestMessage":
                Arrive(Well);
                break;
            case "SongeActionMessage" when Convert.ToInt32(fields["action"]) is 3 or 4:
                if (Convert.ToInt32(fields["action"]) == 3)
                {
                    RunActive = false;
                }

                State();
                break;
            case "ChatClientMultiMessage" when fields["content"] is string text && text.StartsWith(".sistart", StringComparison.Ordinal):
                if (Refuses > 0)
                {
                    Refuses--;
                    Say("ChatServerMessage", ("content", "Impossible de lancer les Songes maintenant."));
                    return;
                }

                lock (Runs)
                {
                    Runs.Add(DateTime.UtcNow);
                }

                RunActive = true;
                State();
                break;
            case "ChatClientMultiMessage" when fields["content"] is string text && text.StartsWith(".silaunch", StringComparison.Ordinal) && RunActive:
                Fight();
                break;
            case "GameFightReadyMessage" when _open && !_begun:
                _begun = true;
                Say("GameFightStartMessage", ("idols", new List<object?>()));
                if (Immune)
                {
                    Say("GameActionFightDispellableEffectMessage", ("actionId", 950L), ("sourceId", -1d), ("effect", Hero.Obj(("$type", "FightTemporaryBoostStateEffect"), ("uid", 1L), ("targetId", -1d), ("turnDuration", -1000L), ("dispelable", 4L), ("spellId", 0L), ("effectId", 950L), ("parentBoostUid", 0L), ("delta", 56L), ("stateId", 56L))));
                    Round();
                }
                else if (Holds)
                {
                    Round();
                }
                else
                {
                    _ = Task.Delay(500).ContinueWith(_ => End(Wins));
                }

                break;
            case "GameActionFightCastRequestMessage" when _open:
                // It hurts nothing.
                Say("SequenceStartMessage", ("sequenceType", 1L), ("authorId", (double)hero.Id));
                Say("GameActionFightSpellCastMessage", ("sourceId", (double)hero.Id), ("targetId", 0d), ("destinationCellId", fields["cellId"]), ("critical", 1L), ("spellId", fields["spellId"]), ("spellLevel", 1L));
                Say("GameActionFightPointsVariationMessage", ("sourceId", (double)hero.Id), ("targetId", (double)hero.Id), ("delta", -3L), ("actionId", 102L));
                Say("SequenceEndMessage", ("actionId", 1L), ("authorId", (double)hero.Id), ("sequenceType", 1L));
                break;
            case "GameFightTurnFinishMessage" when _open && _playing == hero.Id:
                TurnsEnded++;
                Say("GameFightTurnEndMessage", ("id", (double)hero.Id));
                _ = Task.Delay(150).ContinueWith(_ => Next(hero));
                break;
            case "GameContextQuitMessage" when _open:
                _left.Add(hero.Id);
                if (_heroes.All(h => _left.Contains(h.Id)))
                {
                    _ = Task.Delay(300).ContinueWith(_ => End(false));
                }
                else
                {
                    _ = Task.Delay(150).ContinueWith(_ => Next(hero));
                }

                break;
        }
    }

    private void Next(Hero after)
    {
        var next = _heroes.SkipWhile(h => h != after).Skip(1).FirstOrDefault(h => !_left.Contains(h.Id));
        if (next is null)
        {
            Round();
        }
        else
        {
            Turn(next);
        }
    }

    private void Round()
    {
        Say("GameFightNewRoundMessage", ("roundNumber", (long)++_round));
        Turn(_heroes.First(h => !_left.Contains(h.Id)));
    }

    private void Turn(Hero hero)
    {
        _playing = hero.Id;
        Bind(DuoState.Active, hero.Id);
        Say("GameFightTurnStartMessage", ("id", (double)hero.Id), ("waitTime", 300L));
    }

    public void Fight()
    {
        (_open, _begun, _round) = (true, false, 0);
        _left.Clear();
        Fights++;
        _fight++;
        Bind(DuoState.Active, Main.Id);
        var start = Hero.Obj(("fightType", 4L), ("fightId", (long)_fight), ("attackerId", (double)Main.Id), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
        if (_duo is { } duo)
        {
            duo.OnServer("GameFightStartingMessage", start, Main.Id);
        }
        else
        {
            Main.Bot.OnServer("GameFightStartingMessage", start);
        }

        foreach (var hero in _heroes)
        {
            Say("GameFightShowFighterMessage", ("informations", Hero.Obj(("$type", "GameFightCharacterInformations"), ("contextualId", (double)hero.Id), ("disposition", Hero.Obj(("cellId", hero == Main ? 200L : 142L))))));
            hero.Bot.OnClient("GameContextReadyMessage", new byte[8]);
        }

        Say("GameFightShowFighterMessage", ("informations", Hero.Obj(("$type", "GameFightMonsterInformations"), ("contextualId", -1d), ("creatureGenericId", 31L), ("disposition", Hero.Obj(("cellId", 400L))))));
        Say("GameFightPlacementPossiblePositionsMessage", ("positionsForChallengers", new List<object?> { 200L, 142L, 98L }), ("positionsForDefenders", new List<object?> { 400L }), ("teamNumber", 0L));
    }

    /// <summary>The fight is over: told or not, the character is back on the map (the Puits, or outside).</summary>
    public void End(bool won)
    {
        if (!_open)
        {
            return;
        }

        (_open, _playing) = (false, 0);
        var dream = RunActive;
        if (dream && !won)
        {
            RunActive = false;
        }

        if (!EndUntold)
        {
            Say("GameFightEndMessage", DungeonWorld.End(Main.Id, won));
        }

        // In the order recorded on 17 Dec.
        Bind(DuoState.Begin, Main.Id);
        Say("GameContextDestroyMessage");
        Say("GameContextCreateMessage", ("context", 1L));
        if (dream)
        {
            Arrive(Well);
            if (!RunEndUntold)
            {
                State();
            }
        }
        else
        {
            Outside();
        }

        Accepted();
    }
}

internal static class Restart
{
    private const int First = DungeonWorld.First, Second = DungeonWorld.Second;

    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data)
    {
        var id = 7001;
        await Task.WhenAll(
            OutsideAsync(false), OutsideAsync(true), WatchdogAsync(), RoomAsync(), FarmAsync(), MidFightAsync(false), MidFightAsync(true),
            AbandonAsync("", false, _ => { }), AbandonAsync(", end untold", false, w => w.EndUntold = true), AbandonAsync(", with a companion", true, _ => { }),
            AbandonAsync(", with a companion, end untold", true, w => w.EndUntold = true),
            DefeatAsync(false, false), DefeatAsync(true, false), DefeatAsync(false, true), RefusedDungeonAsync(),
            DreamAsync("a defeat", false, _ => { }), DreamAsync("an abandon", false, w => w.Immune = true),
            DreamAsync("a defeat, the fight's end untold", false, w => w.EndUntold = true),
            DreamAsync("a defeat, the run's end untold", false, w => w.RunEndUntold = true),
            DreamAsync("a defeat with a companion that stops on defeat", true, w => w.Partner!.Slot.Settings.DreamStopOnDefeat = true),
            DreamAsync("an abandon with a companion", true, w => w.Immune = true),
            DreamAsync("an abandon with a companion, the ends untold", true, w => (w.Immune, w.EndUntold, w.RunEndUntold) = (true, true, true)),
            DreamPausedAsync(), DreamRefusedAsync(), DreamLimitsAsync());

        StubbornWorld World(string tag, string mode, bool duo = false)
        {
            var main = new Hero(schemas, maps, data, "restart " + tag, Interlocked.Increment(ref id), "Reprise " + tag);
            var partner = duo ? new Hero(schemas, maps, data, "restart " + tag + "-duo", Interlocked.Increment(ref id), "Second " + tag, null, main.Up, main.Slot) : null;
            foreach (var settings in new[] { main.Slot.Settings, partner?.Slot.Settings }.OfType<BotHub.SettingsData>())
            {
                (settings.Mode, settings.HumanPace, settings.DreamProfile) = (mode, false, "paradoxe1");
                (settings.DreamRuns, settings.DreamDepth, settings.DreamStopOnDefeat) = (0, 0, false);
            }

            var world = new StubbornWorld(main, partner);
            Choose(world, First);
            return world;
        }

        static void Choose(StubbornWorld world, int dungeon) => (world.Main.Slot.Settings.DungeonId, world.Main.Slot.Settings.KeyGid) = (dungeon, BotHub.KeyOf(dungeon));

        async Task<Func<Task>> StartAsync(StubbornWorld world, bool paused = false)
        {
            var stop = new CancellationTokenSource();
            var heroes = new[] { world.Main, world.Partner }.OfType<Hero>().ToArray();
            world.Main.Slot.SetPaused(true);
            var runs = heroes.Select(h => h.Bot.RunAsync(stop.Token)).ToArray();
            await until(() => heroes.All(h => h.Slot.Name == h.Name), 3);
            if (world.Partner is { } partner)
            {
                partner.Slot.Settings.Paused = false;
            }

            if (!paused)
            {
                world.Main.Slot.SetPaused(false);
                world.Outside();
            }

            return async () =>
            {
                stop.Cancel();
                await Task.WhenAll(runs);
                check($"{world.Main.Name}: no error", !heroes.SelectMany(h => h.Lines).Any(l => l.Contains("error", StringComparison.Ordinal)));
                foreach (var hero in heroes)
                {
                    BotHub.Close(hero.Slot.Id);
                    File.WriteAllLines(Path.Combine(data, "restart-" + string.Concat(hero.Slot.Id.Where(char.IsLetterOrDigit)) + ".log"), hero.Lines);
                }

                stop.Dispose();
            };
        }

        static bool Said(StubbornWorld world, string text)
        {
            lock (world.Main.Lines)
            {
                return world.Main.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));
            }
        }

        // 17 Dec, 17:24: stopped in the boss's fight, won by hand, thrown out, another dungeon chosen, started again.
        async Task<(StubbornWorld World, Func<Task> Close)> PausedOutsideAsync(string tag, bool duo)
        {
            var world = World(tag, "dungeon", duo);
            world.Holds = true;
            var close = await StartAsync(world);
            await until(() => world.Fights == 1, 20);
            world.Main.Slot.SetPaused(true);
            await Task.Delay(500);
            world.End(true);
            await Task.Delay(1500);
            Choose(world, Second);
            world.Holds = false;
            world.Wins = true;
            return (world, close);
        }

        async Task OutsideAsync(bool duo)
        {
            var label = $"started again outside{(duo ? ", with a companion" : string.Empty)}: ";
            var (world, close) = await PausedOutsideAsync("outside" + duo, duo);
            var slot = world.Main.Slot;
            var walks = world.Main.Count("GameMapMovementRequestMessage");
            var told = slot.Doing;
            slot.SetPaused(false);
            slot.Settings.StopAfterDungeon = true;
            check(label + "the dungeon chosen now is entered at once", await until(() => world.Launches.Count == 2, 4) && world.Launches[1].Dungeon == Second);
            check(label + "without walking", world.Main.Count("GameMapMovementRequestMessage") == walks);
            check(label + "what it does is told anew", slot.Doing != told);
            check(label + "the stop asked then comes after that dungeon", await until(() => slot.Settings.Paused, 25) && world.Launches.Count == 2 && slot.StopReason == "donjon terminé");
            check(label + "the companion launches nothing", world.Partner?.Count("DungeonLaunchRequestMessage") is null or 0);
            await close();
        }

        async Task WatchdogAsync()
        {
            // The start itself is not told to the bot: only its own watch is left.
            var (world, close) = await PausedOutsideAsync("watchdog", false);
            world.Main.Slot.Settings.Paused = false;
            check("dungeon over, outside, nothing around: the watch enters the next one", await until(() => world.Launches.Count == 2, 20) && world.Launches[1].Dungeon == Second);
            await close();
        }

        async Task RoomAsync()
        {
            var world = World("room", "dungeon");
            var close = await StartAsync(world, true);
            world.Room(First);
            await Task.Delay(1000);
            world.Main.Slot.SetPaused(false);
            check("started again in a dungeon's room: attacks at once", await until(() => world.Fights == 1, 4) && world.Launches.Count == 0);
            await close();
        }

        async Task FarmAsync()
        {
            var world = World("farm", "farm");
            var close = await StartAsync(world, true);
            world.Arrive(126091545, (-1, 281));
            await Task.Delay(1000);
            world.Main.Slot.SetPaused(false);
            check("started again in front of monsters (farm): attacks at once", await until(() => world.Fights == 1, 4));
            await close();
        }

        async Task MidFightAsync(bool duo)
        {
            var world = World("fight" + duo, "dungeon", duo);
            world.Holds = true;
            var close = await StartAsync(world);
            var label = $"started again in mid-fight{(duo ? ", in the companion's turn" : string.Empty)}: ";
            await until(() => world.TurnsEnded >= (duo ? 1 : 2), 30);
            world.Main.Slot.SetPaused(true);
            await Task.Delay(2500);
            var (ended, sent) = (world.TurnsEnded, Finished());
            await Task.Delay(2000);
            check(label + "stopped, it plays nothing", world.TurnsEnded == ended);
            world.Main.Slot.SetPaused(false);
            check(label + "the open turn is played at once", await until(() => world.TurnsEnded > ended, 4));
            await Task.Delay(2000);
            check(label + "each turn ended once", Math.Abs(Finished() - sent - (world.TurnsEnded - ended)) <= 1 && world.Busy);
            await close();

            int Finished() => world.Main.Count("GameFightTurnFinishMessage") + (world.Partner?.Count("GameFightTurnFinishMessage") ?? 0);
        }

        async Task AbandonAsync(string what, bool duo, Action<StubbornWorld> set)
        {
            var world = World("abandon" + what, "dungeon", duo);
            world.Immune = true;
            set(world);
            var close = await StartAsync(world);
            var slot = world.Main.Slot;
            var label = $"a boss nothing can hurt{what}: ";
            check(label + "left, then entered again", await until(() => world.Launches.Count >= 2, 60) && world.Launches.All(l => l.Dungeon == First));
            check(label + "stops after three in a row", await until(() => slot.Settings.Paused, 90) && world.Fights == 3 && world.Launches.Count == 3);
            check(label + $"says which ({slot.StopReason})", slot.StopReason.Contains("3 abandons", StringComparison.Ordinal) && slot.StopReason.Contains("blesser ", StringComparison.Ordinal) && !slot.StopReason.EndsWith("blesser ", StringComparison.Ordinal));
            if (world.Partner is { } partner)
            {
                check(label + "both leave", world.Main.Count("GameContextQuitMessage") == 3 && partner.Count("GameContextQuitMessage") == 3);
            }

            await close();
        }

        async Task DefeatAsync(bool untold, bool duo)
        {
            var world = World($"defeat{untold}{duo}", "dungeon", duo);
            world.EndUntold = untold;
            var close = await StartAsync(world);
            check($"a boss lost{(untold ? ", end untold" : string.Empty)}{(duo ? ", with a companion" : string.Empty)}: entered again, without a limit", await until(() => world.Launches.Count >= 5, 90) && !world.Main.Slot.Settings.Paused);
            await close();
        }

        async Task RefusedDungeonAsync()
        {
            var world = World("refused dungeon", "dungeon");
            (world.Wins, world.Refuses) = (true, 7);
            var close = await StartAsync(world);
            check("a dungeon that refuses to open with keys held: the wait is told", await until(() => world.Main.Slot.Why.Contains("nouvel essai dans", StringComparison.Ordinal), 40) && Said(world, "RETRY in"));
            check("a dungeon that refuses to open with keys held: tried until it opens", await until(() => world.Launches.Count >= 1, 150) && !world.Main.Slot.Settings.Paused);
            await close();
        }

        async Task DreamAsync(string what, bool duo, Action<StubbornWorld> set)
        {
            var world = World("dream " + what, "dreams", duo);
            set(world);
            var close = await StartAsync(world);
            check($"Songes, {what}: a new run each time", await until(() => world.Runs.Count >= 4, 170) && !world.Main.Slot.Settings.Paused);
            await close();
        }

        async Task DreamPausedAsync()
        {
            // The run ends while the bot is stopped.
            var world = World("dream paused", "dreams");
            world.Holds = true;
            var close = await StartAsync(world);
            await until(() => world.Fights == 1, 30);
            world.Main.Slot.SetPaused(true);
            await Task.Delay(500);
            world.End(false);
            await Task.Delay(1000);
            world.Main.Slot.SetPaused(false);
            check("Songes, run over while stopped: a new one at once", await until(() => world.Runs.Count == 2, 6));
            await close();
        }

        async Task DreamRefusedAsync()
        {
            var world = World("dream refused", "dreams");
            world.Refuses = 4;
            var close = await StartAsync(world);
            check("Songes refused: the wait is told, with the server's words", await until(() => world.Main.Slot.Why.Contains("Impossible de lancer", StringComparison.Ordinal) && world.Main.Slot.Why.Contains("nouvel essai dans", StringComparison.Ordinal), 60));
            check("Songes refused four times: the run starts at last", await until(() => world.Runs.Count >= 1, 220) && !world.Main.Slot.Settings.Paused);
            await close();
        }

        async Task DreamLimitsAsync()
        {
            // The player's own limits still stop it.
            foreach (var runs in new[] { 2, 0 })
            {
                var world = World("dream limit" + runs, "dreams");
                (world.Main.Slot.Settings.DreamRuns, world.Main.Slot.Settings.DreamStopOnDefeat) = (runs, runs == 0);
                var close = await StartAsync(world);
                check($"Songes, {(runs > 0 ? "two runs asked for" : "stop on defeat")}: stops there ({world.Main.Slot.StopReason})", await until(() => world.Main.Slot.Settings.Paused, 90) && world.Runs.Count == Math.Max(runs, 1));
                await close();
            }
        }
    }
}
#endif
