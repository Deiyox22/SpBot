#if !BASELINE
using System.Buffers.Binary;
using A2B.Protocol;
using A2B.Relay;

/// <summary>
/// The dungeon loop against a made-up server: each launch takes the character into the dungeon's boss room, whose fight ends at once, and
/// its end takes the character outside or leaves it in the room. What is looked at is which dungeon is launched, and when no one is.
/// </summary>
internal sealed class DungeonWorld
{
    public const int First = 70, Second = 75;
    public const long Outside = 108794630;

    public static long Room(int dungeon) => dungeon == First ? 109576707 : 125831683;

    public DungeonWorld(Hero hero, int keysFirst = 9, int keysSecond = 9)
    {
        Hero = hero;
        hero.Server = Answer;
        hero.Login();
        hero.Gets("InventoryContentMessage", ("objects", new List<object?> { Key(1, First, keysFirst), Key(2, Second, keysSecond) }), ("kamas", 0L));
    }

    public Hero Hero { get; }

    /// <summary>The dungeons launched, with the name of the message.</summary>
    public List<(int Dungeon, string Name)> Launches { get; } = [];

    /// <summary>Whether the boss's end takes the character straight outside (17 Dec, Laboratoire de Nileza).</summary>
    public bool ThrownOut { get; set; } = true;

    public bool Wins { get; set; } = true;

    /// <summary>The boss's group comes back in the room after a defeat, the character still inside (20 Dec, Laboratoire de Nileza).</summary>
    public bool Back { get; set; }

    public bool Boss { get; set; } = true;

    /// <summary>The monsters of the map outside.</summary>
    public (long, int)[] Around { get; set; } = [];

    /// <summary>Called in the fight, before its end.</summary>
    public Action<int>? InFight { get; set; }

    /// <summary>Instead of a fight: what happens in the room.</summary>
    public Func<int, bool>? InRoom { get; set; }

    public int Fights { get; private set; }

    private static Dictionary<string, object?> Key(long uid, int dungeon, int quantity) => Hero.Obj(("objectUID", uid), ("objectGID", (long)BotHub.KeyOf(dungeon)), ("quantity", (long)quantity), ("position", 63L), ("effects", new List<object?>()));

    private void Answer(Hero hero, string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "DungeonLaunchRequestMessage" or "TourmentLaunchRequestMessage":
                var dungeon = Convert.ToInt32(fields["dungeonId"]);
                lock (Launches)
                {
                    Launches.Add((dungeon, name));
                }

                Enter(dungeon);
                break;
            case "GameRolePlayAttackMonsterRequestMessage" when Inside != 0:
                _ = FightAsync();
                break;
        }
    }

    public int Inside { get; private set; }

    public void Enter(int dungeon)
    {
        Inside = dungeon;
        if (InRoom?.Invoke(dungeon) is true)
        {
            return;
        }

        Hero.Arrives(Room(dungeon), 281, (-1, 281));
    }

    public void Leave()
    {
        Inside = 0;
        Hero.Arrives(Outside, 281, Around);
    }

    private async Task FightAsync()
    {
        Fights++;
        Hero.Gets("GameFightStartingMessage", ("fightType", 4L), ("fightId", (long)Fights), ("attackerId", (double)Hero.Id), ("defenderId", -1d), ("containsBoss", Boss), ("monsters", new List<object?>()));
        await Task.Delay(300);
        InFight?.Invoke(Fights);
        await Task.Delay(100);
        Hero.Gets("GameFightEndMessage", End(Hero.Id, Wins));
        if (ThrownOut)
        {
            Leave();
        }
        else
        {
            Hero.Arrives(Room(Inside), 281);
            if (Back && !Wins)
            {
                await Task.Delay(1200);
                Hero.Arrives(Room(Inside), 281, (-10 - Fights, 281));
            }
        }
    }

    public static (string, object?)[] End(long id, bool won) => [("duration", 10L), ("rewardRate", 0L), ("lootShareLimitMalus", 0L), ("results", new List<object?> { Hero.Obj(("$type", "FightResultPlayerListEntry"), ("id", (double)id), ("outcome", won ? 2L : 0L), ("wave", 0L), ("alive", won)) }), ("namedPartyTeamsOutcomes", new List<object?>())];
}

internal static class Loop
{
    private const string Plain = "DungeonLaunchRequestMessage", Tourment = "TourmentLaunchRequestMessage";
    private const int First = DungeonWorld.First, Second = DungeonWorld.Second;

    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data)
    {
        var id = 6001;
        await Task.WhenAll(StopsAsync("outside after the boss", w => { }, false),
            StopsAsync("inside after the boss", w => w.ThrownOut = false, true),
            StopsAsync("boss lost, outside", w => w.Wins = false, false),
            StopsAsync("boss lost, inside, nothing comes back", w => (w.Wins, w.ThrownOut) = (false, false), true),
            AgainAsync("dungeon"), AgainAsync("auto"), GivesUpAsync(), TableLostAsync(false, true), TableLostAsync(true, true), TableLostAsync(false, false),
            StopsAsync("monsters around outside", w => w.Around = [(-7, 281)], false),
            StopsAsync("auto", w => (w.Hero.Slot.Settings.Mode, w.Hero.Slot.Settings.KeysWanted) = ("auto", 1), false),
            StopsAsync("route", w => (w.Hero.Slot.Settings.Mode, w.Hero.Slot.Settings.Route) = ("route", [First, Second]), false),
            StopsAsync("table", w =>
            {
                w.Hero.Slot.Settings.Mode = "table";
                w.Hero.Gets(TableName(), ("targetRank", 1L), ("requiredTourment", 1L), ("ready", false), ("ladders", new List<object?> { Ladder(First), Ladder(Second) }));
            }, false),
            StopsAsync("asked while waiting to enter again", w => w.InFight = null, false, late: true),
            ChangesAsync(), ChangedOutsideAsync(), ByHandAsync(), ModesAsync(), NoKeyAsync(), FollowerAsync(), CompanionAsync());

        static Dictionary<string, object?> Ladder(int dungeon) => Hero.Obj(("dungeonId", (long)dungeon), ("mode", 0L), ("bestTourment", 0L), ("done", false));

        string TableName() => "Alea12166";

        Hero New(string tag, string name, int? at = null) => new(schemas, maps, data, "loop " + tag, at ?? Interlocked.Increment(ref id), name);

        DungeonWorld World(string tag, int keysSecond = 9)
        {
            var world = new DungeonWorld(New(tag, "Boucle " + tag), 9, keysSecond);
            Choose(world, First);
            world.Hero.Slot.Settings.Mode = "dungeon";
            world.Hero.Slot.Settings.HumanPace = false;
            return world;
        }

        // As the interface does it.
        static void Choose(DungeonWorld world, int dungeon) => (world.Hero.Slot.Settings.DungeonId, world.Hero.Slot.Settings.KeyGid) = (dungeon, BotHub.KeyOf(dungeon));

        async Task<Func<Task>> StartAsync(DungeonWorld world, bool outside = true)
        {
            var stop = new CancellationTokenSource();
            var run = world.Hero.Bot.RunAsync(stop.Token);
            await until(() => world.Hero.Slot.Name == world.Hero.Name, 3);
            world.Hero.Slot.SetPaused(false);
            if (outside)
            {
                world.Leave();
            }

            return async () =>
            {
                stop.Cancel();
                await run;
                BotHub.Close(world.Hero.Slot.Id);
                File.WriteAllLines(Path.Combine(data, "loop-" + string.Concat(world.Hero.Slot.Id.Where(char.IsLetterOrDigit)) + ".log"), world.Hero.Lines);
                stop.Dispose();
            };
        }

        bool Said(DungeonWorld world, string text)
        {
            lock (world.Hero.Lines)
            {
                return world.Hero.Lines.Any(l => l.Contains(text, StringComparison.Ordinal));
            }
        }

        async Task StopsAsync(string what, Action<DungeonWorld> set, bool exits, bool late = false)
        {
            var world = World(what);
            var slot = world.Hero.Slot;
            world.InFight = _ => slot.Settings.StopAfterDungeon = true;
            set(world);
            var close = await StartAsync(world);
            if (late)
            {
                await until(() => world.Fights == 1 && slot.Current.Map == DungeonWorld.Outside && !slot.Current.InFight, 20);
                await Task.Delay(2000);
                slot.Settings.StopAfterDungeon = true;
            }

            check($"stop after the dungeon, {what}: stops", await until(() => slot.Settings.Paused, 80) && slot.StopReason == "donjon terminé");
            await Task.Delay(5000);
            check($"stop after the dungeon, {what}: one entry only ({world.Launches.Count})", world.Launches.Count == 1 && !slot.Current.Looping);
            check($"stop after the dungeon, {what}: {(exits ? "leaves" : "looks for no exit door")}", Said(world, "exit door") == exits);

            // Started again: the dungeon chosen now.
            if (!exits && slot.Settings.Mode == "dungeon")
            {
                Choose(world, Second);
                slot.SetPaused(false);
                world.Leave();
                check($"stop after the dungeon, {what}: started again in the dungeon chosen then", await until(() => world.Launches.Count >= 2, 25) && world.Launches[1].Dungeon == Second);
            }

            await close();
        }

        async Task AgainAsync(string mode)
        {
            // Lost twice with the character left inside, then won: one entry paid, then the next one.
            var world = World("again " + mode);
            (world.Hero.Slot.Settings.Mode, world.Hero.Slot.Settings.KeysWanted) = (mode, 1);
            (world.Wins, world.ThrownOut, world.Back) = (false, false, true);
            var entries = 0;
            world.InFight = n =>
            {
                if (n == 3)
                {
                    (world.Wins, world.ThrownOut, entries) = (true, true, world.Launches.Count);
                }
            };
            var close = await StartAsync(world);
            check($"boss lost inside ({mode}): fought again without a new entry", await until(() => entries > 0, 40) && entries == 1);
            check($"boss lost inside ({mode}): once won, the next dungeon", await until(() => world.Launches.Count == 2, 20));
            await close();
        }

        async Task GivesUpAsync()
        {
            var world = World("route lost");
            (world.Hero.Slot.Settings.Mode, world.Hero.Slot.Settings.Route) = ("route", [First, Second]);
            world.Hero.Slot.Settings.RouteStep = 0;
            (world.Wins, world.ThrownOut, world.Back) = (false, false, true);
            var close = await StartAsync(world);
            check("boss lost inside (route): the next dungeon after two defeats", await until(() => world.Launches.Count >= 2, 50) && world.Fights == 2 && world.Launches[1].Dungeon == Second);
            await close();
        }

        async Task TableLostAsync(bool thrownOut, bool boss)
        {
            var label = $"table, {(boss ? "boss" : "room")} lost, {(thrownOut ? "thrown out" : "left inside")}";
            var world = World(label);
            world.Hero.Slot.Settings.Mode = "table";
            world.Hero.Gets(TableName(), ("targetRank", 1L), ("requiredTourment", 0L), ("ready", false), ("ladders", new List<object?> { Ladder(First), Ladder(Second) }));
            (world.Wins, world.ThrownOut, world.Back, world.Boss) = (false, thrownOut, !thrownOut, boss);
            var (first, second) = (0, 0);
            var one = 0;
            world.InFight = _ => (first, second) = world.Inside == (one = one == 0 ? world.Inside : one) ? (first + 1, second) : (first, second + 1);
            var close = await StartAsync(world);
            check($"{label}: the next dungeon after two tries ({first})", await until(() => second > 0, 50) && first == 2 && world.Launches.Count(l => l.Dungeon == one) == (thrownOut ? 2 : 1));
            check($"{label}: shown as not handled", await until(() => world.Hero.Slot.TableSheet?.Steps.Any(s => s.Id == one && s.State == "lost" && s.Why.Contains("essais", StringComparison.Ordinal)) == true, 5));
            check($"{label}: both lost, stops and says so", await until(() => world.Hero.Slot.Settings.Paused, 50) && second == 2 && world.Hero.Slot.StopReason.Contains("non géré", StringComparison.Ordinal));
            await close();
        }

        async Task ChangesAsync()
        {
            foreach (var inside in new[] { false, true })
            {
                var world = World("changed" + inside);
                world.ThrownOut = !inside;
                world.InFight = n =>
                {
                    if (n == 2)
                    {
                        Choose(world, Second);
                    }
                };
                var close = await StartAsync(world);
                var label = $"dungeon changed in mid-dungeon ({(inside ? "entering from inside" : "entering from outside")}): ";
                check(label + "the current one is finished, then the new one", await until(() => world.Launches.Count >= 4, 60) && world.Launches.Take(4).Select(l => l.Dungeon).SequenceEqual([First, First, Second, Second]));
                check(label + $"the runs and the keys gained start again ({world.Hero.Slot.Current.KeysGained})", Said(world, "entering the dungeon again (run 1, keys held 9)") && world.Hero.Slot.Current.KeysGained == 0 && world.Hero.Slot.Current.Runs <= 2);
                check(label + "no error", !Said(world, "error while"));
                await close();
            }
        }

        async Task ChangedOutsideAsync()
        {
            foreach (var mode in new[] { "dungeon", "auto" })
            {
                // Thrown out of the first one without its boss: the loop is under way, no dungeon is over.
                var world = World("changed outside " + mode);
                (world.Hero.Slot.Settings.Mode, world.Hero.Slot.Settings.KeysWanted) = (mode, 1);
                var thrown = false;
                world.InRoom = dungeon =>
                {
                    if (dungeon != First)
                    {
                        return false;
                    }

                    thrown = true;
                    world.Hero.Arrives(DungeonWorld.Room(First), 281);
                    Choose(world, Second);
                    world.Leave();
                    return true;
                };
                var close = await StartAsync(world);
                check($"dungeon changed outside, loop under way ({mode}): the new one is entered", await until(() => world.Launches.Count >= 2, 40) && thrown && world.Launches[1].Dungeon == Second);
                await close();
            }
        }

        async Task ByHandAsync()
        {
            var world = World("by hand");
            var close = await StartAsync(world, false);
            byte[] body = [First, 3, 0, 0];
            world.Hero.Bot.OnClient(Tourment, body);
            world.InFight = n =>
            {
                if (n == 2)
                {
                    Choose(world, Second);
                }
            };
            world.Enter(First);
            check("the player's own Tourment launch is kept for that dungeon, not for another", await until(() => world.Launches.Count >= 2, 40) && world.Launches[0] == (First, Tourment) && world.Launches[1] == (Second, Plain));
            check("the player's own Tourment launch keeps its tier", world.Hero.Sent.First(s => s.Name == Tourment).Fields is var sent && Convert.ToInt32(sent["tourment"]) == 3);
            await close();
        }

        async Task ModesAsync()
        {
            var world = World("modes");
            world.InFight = n =>
            {
                if (n == 1)
                {
                    world.Hero.Slot.Settings.Mode = "farm";
                }
            };
            var close = await StartAsync(world);
            await until(() => world.Fights == 1, 20);
            await Task.Delay(6000);
            check("mode changed to farm in mid-dungeon: no other entry", world.Launches.Count == 1 && !world.Hero.Slot.Current.Looping);
            world.Hero.Slot.Settings.Mode = "dungeon";
            Choose(world, Second);
            world.Leave();
            check("back to the dungeon mode: the dungeon chosen now", await until(() => world.Launches.Count >= 2, 20) && world.Launches[1].Dungeon == Second);
            await close();
        }

        async Task NoKeyAsync()
        {
            var world = World("no key", 0);
            world.InFight = _ => Choose(world, Second);
            var close = await StartAsync(world);
            check("changed to a dungeon without its key: stops, and spends no key of the old one", await until(() => world.Hero.Slot.Settings.Paused, 30) && world.Launches.Count == 1 && world.Hero.Slot.StopReason.Contains("plus de clé", StringComparison.Ordinal));
            await close();
        }

        async Task FollowerAsync()
        {
            // The leader is told to stop after the dungeon; then a follower of its own.
            var chief = World("leader");
            var other = World("follower");
            var ends = new[] { await StartAsync(chief, false), await StartAsync(other, false) };
            other.Hero.Slot.Settings.Follow = chief.Hero.Name;
            other.Hero.Slot.Settings.StopAfterDungeon = true;
            chief.Hero.Slot.Settings.StopAfterDungeon = true;
            foreach (var world in new[] { chief, other })
            {
                world.Enter(First);
                if (world == other)
                {
                    other.Hero.Gets("GameFightStartingMessage", ("fightType", 4L), ("fightId", 1L), ("attackerId", (double)chief.Hero.Id), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
                    await Task.Delay(300);
                    other.Hero.Gets("GameFightEndMessage", DungeonWorld.End(other.Hero.Id, true));
                    other.Leave();
                }
            }

            // The leader's own fight waits for its follower's group: ended here the same way.
            chief.Hero.Gets("GameFightStartingMessage", ("fightType", 4L), ("fightId", 1L), ("attackerId", (double)chief.Hero.Id), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
            await Task.Delay(300);
            chief.Hero.Gets("GameFightEndMessage", DungeonWorld.End(chief.Hero.Id, true));
            chief.Leave();
            check("leader told to stop after the dungeon: stops", await until(() => chief.Hero.Slot.Settings.Paused, 20) && chief.Hero.Slot.StopReason == "donjon terminé");
            check("follower told to stop after the dungeon: stops", await until(() => other.Hero.Slot.Settings.Paused, 20) && other.Hero.Slot.StopReason == "donjon terminé");
            await Task.Delay(3000);
            check("leader and follower: no other entry", chief.Launches.Count == 0 && other.Launches.Count == 0);
            foreach (var end in ends)
            {
                await end();
            }
        }

        async Task CompanionAsync()
        {
            foreach (var stops in new[] { true, false })
            {
                var world = World("duo" + stops);
                var main = world.Hero;
                using var stop = new CancellationTokenSource();
                var partnerId = Interlocked.Increment(ref id);
                var partner = new Hero(schemas, maps, data, "loop duo" + stops + "-duo", partnerId, "Second " + stops, null, main.Up, main.Slot);
                main.Whose = who => who == partnerId ? partner : main;
                var duo = new DuoLink(main.Up, main.Bot, _ => (partner.Bot, () => { }));
                var revision = 1u;
                void Bind(int kind, bool ready = false)
                {
                    var body = new byte[21];
                    if (kind == DuoState.Begin)
                    {
                        body[0] = DuoState.Map;
                        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(1), main.Id);
                        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(9), main.Id);
                        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(17), ++revision);
                    }
                    else
                    {
                        BinaryPrimitives.WriteInt64BigEndian(body, main.Id);
                        BinaryPrimitives.WriteInt64BigEndian(body.AsSpan(8), main.Id);
                        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), ++revision);
                    }

                    duo.OnControl(kind, body);
                    if (kind == DuoState.Begin)
                    {
                        // The client accepts the binding; the bot is then told so (Program.cs).
                        main.Up.SetDuo(main.Up.Duo! with { Ready = true });
                        main.Bot.OnServer("duo:bound", new Dictionary<string, object?>());
                    }
                }

                var status = new byte[38];
                (status[0], status[1], status[2], status[35]) = (1, 1, 1, 1);
                BinaryPrimitives.WriteInt64BigEndian(status.AsSpan(11), main.Id);
                BinaryPrimitives.WriteInt64BigEndian(status.AsSpan(19), partnerId);
                var close = await StartAsync(world, false);
                var partnerRun = partner.Bot.RunAsync(stop.Token);
                duo.OnControl(DuoState.Status, status);
                Bind(DuoState.Begin);
                world.Enter(First);
                await Task.Delay(300);
                Bind(DuoState.Active);
                duo.OnServer("GameFightStartingMessage", Hero.Obj(("fightType", 4L), ("fightId", 1L), ("attackerId", (double)main.Id), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>())), main.Id);
                await Task.Delay(300);
                main.Slot.Settings.StopAfterDungeon = stops;
                main.Bot.OnClient(Plain, new byte[] { First });
                duo.OnServer("GameFightEndMessage", Hero.Obj(DungeonWorld.End(main.Id, true)), null);
                Bind(DuoState.Begin);
                world.Leave();
                if (stops)
                {
                    check("companion mode, stop after the dungeon: stops", await until(() => main.Slot.Settings.Paused, 20) && main.Slot.StopReason == "donjon terminé");
                    await Task.Delay(3000);
                    check("companion mode, stop after the dungeon: no other entry", world.Launches.Count == 0 && partner.Count(Plain) == 0);
                }
                else
                {
                    Choose(world, Second);
                    check("companion mode: the dungeon chosen now is entered, by the main character", await until(() => world.Launches.Count >= 1, 20) && world.Launches[0].Dungeon == Second && partner.Count(Plain) == 0);
                }

                check("companion mode: no error", !main.Lines.Concat(partner.Lines).Any(l => l.Contains("error while", StringComparison.Ordinal)));
                stop.Cancel();
                await partnerRun;
                BotHub.Close(partner.Slot.Id);
                await close();
            }
        }
    }
}
#endif
