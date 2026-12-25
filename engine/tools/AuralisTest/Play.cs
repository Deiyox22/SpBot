using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using A2B.Auralis;
using A2B.Protocol;
using A2B.Relay;
using Dofus.Connection;
using Dofus.Game;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Actor = Dofus.Game.ActorPositionInformation;
using Info = Dofus.Game.ActorPositionInformation.Types.ActorInformation;

/// <summary>
/// A whole farm out of the game: a made-up Dofus 3 server and client on this computer, SpBot between the two. The server keeps the rules
/// (paths cell by cell, ranges, points) and says what it says in the notes on the real one; whatever the bot asks wrongly is counted.
/// </summary>
internal static class Play
{
    private const long Me = 7001, Group = -20001, Beast = -1;
    private const int Punch = 33553;

    public static async Task RunAsync(Action<string, bool> check, string home, string what)
    {
        var far = what == "far";
        var dungeon = what.StartsWith("dungeon", StringComparison.Ordinal);
        var label = what + ": ";
        var data = Path.Combine(home, "auralis");
        BotHub.DataDir = data;
        var schemas = SchemaDecoder.Load(Path.Combine(home, "alea-schema.json"));
        var maps = new MapStore();
        var players = new Players(schemas, maps, SpellBook.Load(Path.Combine(data, "alea-spells.json")));

        // An open map of the world, the character and a group a few steps apart.
        var map = ZoneBook.Zones.Values.Where(z => z.Level is > 0 and < 60 && z.Maps.Length > 10).SelectMany(z => z.Maps)
            .First(m => maps.Walkable(m, false) is { } w && w.Count(c => c) > 330 && maps.Walkable(m, true) is { } f && f.Count(c => c) > 330);
        // Fought on a map of its own, as most fights of the real game are.
        var fightMap = ZoneBook.Zones.Values.SelectMany(z => z.Maps).First(m => m != map && maps.Walkable(m, true) is { } f && f.Count(c => c) > 340);
        var script = dungeon ? Dungeon.Read(data) : null;
        map = script?.Start ?? map;
        var floor = maps.Walkable(map, false)!;
        var fightFloor = maps.Walkable(fightMap, true)!;
        int Next(bool[] on, int from, int least) => Enumerable.Range(0, 560).Where(c => on[c] && c != from && Pathfinder.Find(on, new HashSet<int>(), from, c, false) is { } way && way.Count >= least && way.Count <= least + 4).First();
        var mine = Enumerable.Range(200, 100).First(c => floor[c] && (dungeon || Enumerable.Range(0, 560).Count(o => fightFloor[o] && Pathfinder.MapDistance(o, c) < 6) > 45));
        var groupAt = Next(floor, mine, 4);
        var least = far ? 7 : 2;
        var (fightStart, beastAt) = Enumerable.Range(150, 260).Where(c => fightFloor[c]).SelectMany(a => Enumerable.Range(150, 260).Where(b => b != a && fightFloor[b] && Pathfinder.MapDistance(a, b) == least).Select(b => (a, b)))
            .First(p => Pathfinder.Find(fightFloor, new HashSet<int>(), p.a, p.b, true) is { } w && w.Count >= least && w.Count <= least + 3);
        var entries = 0;
        var outs = 0;
        var talking = 0;
        var doors = 0;
        bool HasGroup() => script is null || script.Rooms.Contains(map);


        int login = Program2.Free(), gate = Program2.Free(), farLogin = Program2.Free(), farGame = Program2.Free();
        using var stop = new CancellationTokenSource();
        _ = new A2B.Auralis.Relay(_ => { }, (_, _, _) => { }) { Resolve = (_, _) => Task.FromResult(IPAddress.Loopback), LoginPort = login, GamePort = gate, FarLoginPort = farLogin, Follow = players }.RunAsync(stop.Token);
        using var serverLogin = new TcpListener(IPAddress.Loopback, farLogin);
        using var serverGame = new TcpListener(IPAddress.Loopback, farGame);
        serverLogin.Start();
        serverGame.Start();
        await Task.Delay(150);
        using (var first = new TcpClient())
        {
            await first.ConnectAsync(IPAddress.Loopback, login);
            await first.GetStream().WriteAsync(Program2.Framed(new LoginMessage { Request = new Request { Uuid = "a" } }));
            using var there = await serverLogin.AcceptTcpClientAsync();
            await there.GetStream().WriteAsync(Program2.Framed(new LoginMessage { Response = new Response { Uuid = "b", SelectServer = new SelectServerResponse { Success = new SelectServerResponse.Types.Success { Token = "t" + far, Host = "127.0.0.1", Ports = { farGame } } } } }));
            LoginMessage.Parser.ParseDelimitedFrom(first.GetStream());
        }

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, gate);
        var near = client.GetStream();
        var clientGate = new SemaphoreSlim(1, 1);
        async Task Client(IMessage m)
        {
            var bytes = Program2.Game(m, true, 77);
            await clientGate.WaitAsync();
            try
            {
                // In two pieces, with a wait: the bot must never write in the middle.
                await near.WriteAsync(bytes.AsMemory(0, bytes.Length / 2));
                await Task.Delay(15);
                await near.WriteAsync(bytes.AsMemory(bytes.Length / 2));
            }
            finally
            {
                clientGate.Release();
            }
        }

        await Client(new GameIdentificationRequest { LanguageCode = "fr", TicketKey = "t" + far });
        using var server = await serverGame.AcceptTcpClientAsync();
        var wire = server.GetStream();
        var asked = new ConcurrentQueue<(int Uid, IMessage Body)>();
        var wrong = new ConcurrentQueue<string>();
        var (inFight, myTurn, ap, mp, life, round, fights, clientSent, hits, unread) = (false, false, 6, 3, 60, 0, 0, 1, 0, 0);
        var walking = -1;

        void Say(IMessage m) => wire.Write(Program2.Game(m, false));
        var myInfo = new Character { Id = Me, CharacterBasicInformation = new() { Name = "Sacri", Level = 30, CharacterInformation = new() { Breed = 11 } } };
        CharacterCharacteristic Points(int id, int own, int used) => new() { CharacteristicId = id, Usable = new() { BaseValue = own, UsedValue = used } };
        CharacterCharacteristic Plain(int id, long total) => new() { CharacteristicId = id, Value = new() { Total = total } };
        FightCharacteristics MyStats() => new() { InvisibilityState = FightInvisibilityState.Visible, Characteristics = { Points(1, 6, 6 - ap), Points(23, 3, 3 - mp), new CharacterCharacteristic { CharacteristicId = 0, Detailed = new() { BaseValue = 200 } }, new CharacterCharacteristic { CharacteristicId = 11, Detailed = new() { BaseValue = 100 } } } };
        (int Element, int Cell)[] trees = [(500001, Next(floor, mine, 3)), (500002, Next(floor, mine, 6))];
        var cut = new List<int>();
        void ShowMap()
        {
            Say(new MapCurrentEvent { MapId = map });
            var info = new MapComplementaryInformationEvent { MapId = map };
            info.Actors.Add(new Actor { ActorId = Me, Disposition = new() { EntityId = Me, CellId = mine }, ActorInformationValue = new() { RolePlayActor = new() { NamedActor = new() { Name = "Sacri" } } } });
            if (script is not null)
            {
                foreach (var (actor, npc, on) in script.Npcs.Where(n => n.On == map))
                {
                    info.Actors.Add(new Actor { ActorId = actor, Disposition = new() { EntityId = actor, CellId = groupAt }, ActorInformationValue = new() { RolePlayActor = new() { NpcActor = new() { NpcId = npc } } } });
                }

                if (map == script.Start && script.Door > 0)
                {
                    info.InteractiveElements.Add(new InteractiveElement { ElementId = script.Door, OnCurrentMap = true, EnabledSkills = { new InteractiveElement.Types.InteractiveElementSkill { SkillId = 184, SkillInstanceUid = 900 } } });
                    info.StatedElements.Add(new StatedElement { ElementId = script.Door, CellId = script.DoorCell, OnCurrentMap = true });
                }
            }

            if (what == "harvest")
            {
                // Two ash trees (skill 6), one of them cut until it grows again.
                foreach (var (tree, on) in trees)
                {
                    var skill = new InteractiveElement.Types.InteractiveElementSkill { SkillId = 6, SkillInstanceUid = tree + 1000 };
                    info.InteractiveElements.Add(new InteractiveElement { ElementId = tree, ElementTypeId = 1, OnCurrentMap = true, EnabledSkills = { skill } });
                    info.StatedElements.Add(new StatedElement { ElementId = tree, CellId = on, OnCurrentMap = true });
                }
            }

            if (HasGroup()) info.Actors.Add(new Actor { ActorId = Group, Disposition = new() { EntityId = Group, CellId = groupAt }, ActorInformationValue = new() { RolePlayActor = new() { MonsterGroupActor = new() { Identification = new() { MainCreature = new() { MonsterId = 31, Grade = 1, Level = 16 } } } } } });
            Say(info);
        }

        // The character arrives on a map: somewhere it can walk from, its group a few steps away.
        void Enter(long to)
        {
            map = to;
            floor = maps.Walkable(map, false)!;
            mine = Enumerable.Range(100, 400).First(c => floor[c] && Enumerable.Range(0, 560).Any(o => floor[o] && o != c && Pathfinder.Find(floor, new HashSet<int>(), c, o, false) is { Count: >= 3 and <= 8 }));
            groupAt = Next(floor, mine, 3);
            ShowMap();
        }

        void Ask(int question, params int[] replies) => Say(new NpcDialogQuestionEvent { MessageId = talking = question, VisibleReplies = { replies.Select(r => new NpcDialogQuestionEvent.Types.VisibleReply { ReplyId = r }) } });

        Actor Fighter(long id, int cell, Team team, Info.Types.FightFighterInformation info)
        {
            info.SpawnInformation = new() { Alive = true, Team = team };
            return new Actor { ActorId = id, Disposition = new() { EntityId = id, CellId = cell }, ActorInformationValue = new() { Fighter = info } };
        }

        void Turn(long who)
        {
            myTurn = who == Me;
            (ap, mp) = (6, 3);
            Say(new FightTurnEvent { CharacterId = who, RemainingTime = 300, BaseTime = 300 });
            if (myTurn)
            {
                Say(new FightRefreshCharacterStatsEvent { FighterId = Me, Stats = MyStats() });
                Say(new FightTurnStartPlayingEvent());
            }
        }

        bool Steps(IReadOnlyList<int> cells, bool[] on) => cells.All(c => on[c]) && cells.Zip(cells.Skip(1)).All(p => Pathfinder.MapDistance(p.First, p.Second) <= 2);

        List<int>? Expand(IReadOnlyList<int> keys)
        {
            // From one key to the next, straight on in the key's direction.
            var cells = new List<int> { keys[0] & 4095 };
            for (var i = 1; i < keys.Count; i++)
            {
                var (direction, goal) = (keys[i - 1] >> 12, keys[i] & 4095);
                for (var n = 0; cells[^1] != goal; n++)
                {
                    var (row, odd) = (cells[^1] / 14, (cells[^1] / 14) & 1);
                    var step = cells[^1] + direction switch { 0 => 1, 1 => 14 + odd, 2 => 28, 3 => 13 + odd, 4 => -1, 5 => -15 + odd, 6 => -28, _ => -14 + odd };
                    if (n > 40 || step is < 0 or >= 560 || row is < 0 or > 39)
                    {
                        return null;
                    }

                    cells.Add(step);
                }
            }

            return cells;
        }

        void Answer(IMessage m)
        {
            switch (m)
            {
                case MapMovementRequest walk:
                    var path = Expand(walk.KeyCells);
                    if (walk.MapId != (inFight ? fightMap : map) || path is null || path[0] != mine || !Steps(path, inFight ? fightFloor : floor) || (inFight && (!myTurn || path.Count - 1 > mp || path.Contains(beastAt))))
                    {
                        wrong.Enqueue($"walk from {mine} by {string.Join(' ', walk.KeyCells.Select(k => $"{k & 4095}/{k >> 12}"))}, {mp} MP");
                        var row = mine / 14;
                        var x = (mine % 14) + ((row + 1) / 2);
                        Say(new MapMovementRefusedEvent { CellX = x, CellY = x - row });
                        break;
                    }

                    var seen = new MapMovementEvent { CharacterId = Me, Cells = { path } };
                    if (inFight)
                    {
                        Say(new SequenceStartEvent());
                        Say(seen);
                        (mine, mp) = (path[^1], mp - path.Count + 1);
                        Say(new GameActionFightEvent { ActionId = 129, SourceId = Me, PointsVariation = new() { TargetId = Me, Delta = 1 - path.Count } });
                        Say(new FightRefreshCharacterStatsEvent { FighterId = Me, Stats = MyStats() });
                        Say(new SequenceEndEvent { AuthorId = Me, ActionId = 129 });
                    }
                    else
                    {
                        walking = path[^1];
                        Say(seen);
                    }

                    break;
                case MapMovementConfirmRequest when walking >= 0:
                    (mine, walking) = (walking, -1);
                    Say(new MapMovementConfirmResponse());
                    break;
                case AttackMonsterRequest attack:
                    if (attack.MonsterGroupId != Group || !HasGroup() || inFight || Pathfinder.MapDistance(mine, groupAt) > 1)
                    {
                        wrong.Enqueue($"attack of {attack.MonsterGroupId} from {mine}, group at {groupAt}");
                        break;
                    }

                    (inFight, life, round) = (true, dungeon ? 30 : 60, 0);
                    fights++;
                    Say(new ContextRemoveElementEvent { ElementId = Group });
                    Say(new ContextCreationEvent { Context = ContextCreationEvent.Types.GameContext.Fight });
                    Say(new MapCurrentEvent { MapId = fightMap });
                    Say(new FightStartingEvent { FightId = fights });
                    Say(new FightJoinEvent { CanSayReady = true });
                    var start = mine = fightStart;
                    Say(new FightPlacementPossiblePositionsEvent { Team = Team.TeamChallenger, StartingPositions = new() { Unknown1 = { beastAt }, Unknown2 = { start } } });
                    Say(new FightFighterShowEvent { Information = Fighter(Me, mine, Team.TeamChallenger, new() { NamedFighter = new() { Name = "Sacri" }, Stats = MyStats() }) });
                    Say(new FightFighterShowEvent { Information = Fighter(Beast, beastAt, Team.TeamDefender, new() { AiFighter = new() { MonsterFighterInformation = new() { MonsterId = 31, Grade = 1, Level = 16 } }, Stats = new() { Characteristics = { Plain(0, 60), Plain(1, 5), Plain(23, 2) } } }) });
                    break;
                case FightPlacementPositionRequest place:
                    if (place.EntityId != Me)
                    {
                        wrong.Enqueue("placement of " + place.EntityId);
                    }

                    Say(new EntitiesDispositionEvent { Dispositions = { new EntityDisposition { EntityId = Me, CellId = place.CellId } } });
                    mine = place.CellId;
                    break;
                case FightReadyRequest { IsReady: true } when inFight && round == 0:
                    Say(new FightStartEvent());
                    Say(new FightNewRoundEvent { Round = round = 1 });
                    Turn(Me);
                    break;
                case GameActionFightCastRequest cast:
                    if (!myTurn || cast.SpellId != Punch || ap < 3 || cast.CellId != beastAt || Pathfinder.MapDistance(mine, beastAt) != 1)
                    {
                        wrong.Enqueue($"cast of {cast.SpellId} from {mine} on {cast.CellId}, beast at {beastAt}, {ap} AP, my turn {myTurn}");
                        break;
                    }

                    ap -= 3;
                    hits++;
                    life -= 18;
                    Say(new SequenceStartEvent());
                    Say(new GameActionFightEvent { ActionId = 300, SourceId = Me, TargetedAbility = new() { TargetId = Beast, DestinationCell = beastAt, SpellCast = new() { SpellId = Punch } } });
                    Say(new GameActionFightEvent { ActionId = 102, SourceId = Me, PointsVariation = new() { TargetId = Me, Delta = -3 } });
                    Say(new FightRefreshCharacterStatsEvent { FighterId = Me, Stats = MyStats() });
                    Say(new GameActionFightEvent { ActionId = 97, SourceId = Me, LifePointsLost = new() { TargetId = Beast, Loss = 18, Element = 1 } });
                    if (life <= 0)
                    {
                        Say(new GameActionFightEvent { ActionId = 103, SourceId = Me, Death = new() { TargetId = Beast } });
                    }

                    Say(new SequenceEndEvent { AuthorId = Me, ActionId = 300 });
                    if (life <= 0)
                    {
                        (inFight, myTurn) = (false, false);
                        Say(new FightEndEvent { Duration = 30, Results = { new FightResultListEntry { Outcome = FightOutcome.ResultVictory, FighterListEntryValue = new() { FighterId = Me, Alive = true, PlayerListEntry = new() { Level = 30 } }, Rewards = new() { Kamas = 12 } } } });
                        Say(new ContextCreationEvent { Context = ContextCreationEvent.Types.GameContext.RolePlay });
                        if (script is null)
                        {
                            Enter(map);
                        }
                        else
                        {
                            // The next room, unasked; after the last one, the map of the way out.
                            var room = Array.IndexOf(script.Rooms, map);
                            Enter(room + 1 < script.Rooms.Length ? script.Rooms[room + 1] : script.Exit);
                        }
                    }

                    break;
                case FightTurnFinishRequest when myTurn:
                    Turn(Beast);
                    _ = Task.Delay(300).ContinueWith(_ =>
                    {
                        lock (wrong)
                        {
                            Say(new FightNewRoundEvent { Round = ++round });
                            Turn(Me);
                        }
                    });
                    break;
                case FightTurnFinishRequest:
                    wrong.Enqueue("end of a turn that is not its own");
                    break;
                case InteractiveUseRequest use when what == "harvest":
                    var at = trees.FirstOrDefault(t => t.Element == use.ElementId);
                    if (at.Element == 0 || use.SkillInstanceUid != at.Element + 1000 || cut.Contains(at.Element) || Pathfinder.MapDistance(mine, at.Cell) > 2)
                    {
                        wrong.Enqueue($"harvest of {use.ElementId} from {mine}");
                        break;
                    }

                    cut.Add(at.Element);
                    Say(new InteractiveUsedEvent { ElementId = at.Element, EntityId = Me, SkillId = 6, Duration = 15 });
                    Thread.Sleep(300);
                    Say(new StatedElementUpdatedEvent { StatedElement = new() { ElementId = at.Element, CellId = at.Cell, State = 1, OnCurrentMap = true } });
                    Say(new InteractiveUseEndedEvent { Unknown1 = 6, Unknown2 = at.Element });
                    Say(new ObjectAddedEvent { Object = new() { Position = 63, Item = new() { ItemId = 303, Uid = 9, Quantity = 4 } } });
                    break;
                case InteractiveUseRequest use:
                    if (script is null || use.ElementId != script.Door || use.SkillInstanceUid != 900 || map != script.Start || inFight)
                    {
                        wrong.Enqueue($"use of element {use.ElementId} on map {map}");
                        break;
                    }

                    doors++;
                    Say(new InteractiveUsedEvent { ElementId = use.ElementId, EntityId = Me, SkillId = 184 });
                    Enter(script.Keeper);
                    break;
                case NpcGenericActionRequest talk:
                    if (script is null || talk.NpcMapId != map || talk.NpcActionId != 3 || talking != 0 || !script.Npcs.Any(n => n.On == map && n.Actor == talk.NpcActorId))
                    {
                        wrong.Enqueue($"word with {talk.NpcActorId} on {talk.NpcMapId}, on map {map}, dialog {talking}");
                        break;
                    }

                    Say(new NpcDialogCreationEvent { MapId = map, NpcId = talk.NpcActorId });
                    if (talk.NpcActorId == Dungeon.Stranger)
                    {
                        Ask(1, 111, 112);
                    }
                    else if (talk.NpcActorId == Dungeon.Gate)
                    {
                        Ask(2, 113, script.Key, script.Ring);
                    }
                    else
                    {
                        Ask(4, script.Leave, 114);
                    }

                    break;
                case NpcDialogReplyRequest said:
                    if (script is not null && talking == 2 && (said.ReplyId == script.Ring || (what == "dungeonold" && said.ReplyId == script.Key)))
                    {
                        Ask(3, 115, script.Yes);
                    }
                    else if (script is not null && talking == 3 && said.ReplyId == script.Yes)
                    {
                        talking = 0;
                        entries++;
                        Say(new DialogLeaveEvent());
                        Enter(script.Rooms[0]);
                    }
                    else if (script is not null && talking == 4 && said.ReplyId == script.Leave)
                    {
                        talking = 0;
                        outs++;
                        Say(new DialogLeaveEvent());
                        Enter(script.Outside);
                    }
                    else
                    {
                        wrong.Enqueue($"reply {said.ReplyId} to question {talking}");
                    }

                    break;
                case DialogLeaveRequest:
                    talking = 0;
                    Say(new DialogLeaveEvent());
                    break;
                case ContextQuitRequest:
                    wrong.Enqueue("left the fight");
                    break;
                default:
                    break;
            }
        }

        var reading = Task.Run(() =>
        {
            try
            {
                while (GameMessage.Parser.ParseDelimitedFrom(wire) is { GameRequest: { } request })
                {
                    if (Messages.Read(new GameMessage { GameRequest = request }.ToByteArray()) is not { } message)
                    {
                        unread++;
                        continue;
                    }

                    if (request.Uid == -1 && message.Body is not null)
                    {
                        asked.Enqueue((request.Uid, message.Body));
                    }
                    else
                    {
                        clientSent++;
                    }

                    if (message.Body is { } body)
                    {
                        lock (wrong)
                        {
                            Answer(body);
                        }
                    }
                }
            }
            catch (Exception e)
            {
                if (e is not (InvalidProtocolBufferException or IOException or ObjectDisposedException))
                {
                    wrong.Enqueue("the made-up server failed: " + e);
                }

                unread += e is InvalidProtocolBufferException && !stop.IsCancellationRequested ? 1 : 0;
            }
        });

        // The client: it confirms each walk of its character on arriving, and talks all the time.
        var clientSays = 1;
        var drawing = Task.Run(async () =>
        {
            try
            {
                while (GameMessage.Parser.ParseDelimitedFrom(near) is { GameEvent: { } heard })
                {
                    if (Messages.Read(new GameMessage { GameEvent = heard }.ToByteArray()) is { Body: MapMovementEvent { CharacterId: Me } walk } && !inFight)
                    {
                        _ = Task.Delay(120 * walk.Cells.Count).ContinueWith(async _ =>
                        {
                            Interlocked.Increment(ref clientSays);
                            await Client(new MapMovementConfirmRequest());
                        });
                    }
                }
            }
            catch (Exception e) when (e is InvalidProtocolBufferException or IOException or ObjectDisposedException)
            {
            }

            await Task.CompletedTask;
        });
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                Interlocked.Increment(ref clientSays);
                await Client(new FightTurnReadyRequest { IsReady = true });
                await Task.Delay(700);
            }
        });

        await Program2.Until(() => BotHub.Slots.Values.Any(x => x.Id.StartsWith("auralis", StringComparison.Ordinal)), 10);
        var slot = BotHub.Slots.Values.Last(s => s.Id.StartsWith("auralis", StringComparison.Ordinal));
        lock (wrong)
        {
            Say(new CharacterSelectionEvent { Success = new() { Character = myInfo } });
            Say(new SpellsEvent { HumanSpells = { new SpellItem { SpellId = Punch, Grade = 1, Available = true } } });
            Say(new CharacterCharacteristicsEvent { Stats = new() { Kamas = 500, Characteristics = { new CharacterCharacteristic { CharacteristicId = 0, Detailed = new() { BaseValue = 200 } }, new CharacterCharacteristic { CharacteristicId = 11, Detailed = new() { BaseValue = 100 } }, new CharacterCharacteristic { CharacteristicId = 97, Detailed = new() } } } });
            Say(new ContextCreationEvent());
            ShowMap();
        }

        await Program2.Until(() => slot.Name == "Sacri", 5);
        await Task.Delay(2500);
        check(label + "the character is known, the bot stopped", slot is { Name: "Sacri", Settings.Paused: true });
        check(label + "stopped, it sends nothing", asked.IsEmpty);
        if (what == "harvest")
        {
            slot.Settings.Mode = "harvest";
            slot.Settings.HarvestJobs.Add(2);
            slot.Settings.Paused = false;
            slot.Wake?.Invoke();
            await Program2.Until(() => cut.Count == 2, 40);
            await Task.Delay(1500);
            check(label + "it gathers both trees", cut.Count == 2);
            check(label + "it leaves the monsters alone", fights == 0 && !asked.Any(a => a.Body is AttackMonsterRequest));
            check(label + "nothing asked wrongly", wrong.IsEmpty && unread == 0);
            foreach (var w in wrong.Take(5)) Console.WriteLine("      WRONG " + w);
            stop.Cancel();
            client.Close();
            return;
        }

        if (script is not null)
        {
            // "dungeonany": stops after one dungeon, as asked ("Après ce donjon"); the others go on and enter again.
            slot.Settings.Mode = "dungeon";
            slot.Settings.DungeonId = Dungeon.Id;
            slot.Settings.StopAfterDungeon = what == "dungeonany";
            slot.Settings.Paused = false;
            slot.Wake?.Invoke();
            await Program2.Until(() => what == "dungeonany" ? slot.Settings.Paused : entries >= 2, 75);
            await Task.Delay(1500);
            check(label + "it takes the door to the keeper", script.Door == 0 || doors >= 1);
            check(label + "it enters the dungeon", entries >= 1);
            check(label + "it wins every room", fights >= script.Rooms.Length);
            check(label + "it leaves through the last map's NPC", script.Npcs.All(n => n.Actor != Dungeon.Way) || outs >= 1);
            check(label + (what == "dungeonany" ? "it stops after this dungeon, outside" : "it enters again"), what == "dungeonany" ? slot.Settings.Paused && entries == 1 && map == script.Outside : entries >= 2);
            check(label + "nothing asked wrongly", wrong.IsEmpty && unread == 0);
            Console.WriteLine($"      {entries} entries, {fights} fights, {outs} ways out, on map {map}, asked: {string.Join(", ", asked.GroupBy(a => a.Body.Descriptor.Name).Select(g => $"{g.Key} x{g.Count()}"))}");
            foreach (var w in wrong.Take(8))
            {
                Console.WriteLine("      WRONG " + w);
            }

            stop.Cancel();
            client.Close();
            return;
        }

        slot.Settings.Paused = false;
        slot.Wake?.Invoke();
        var ok = await Program2.Until(() => fights >= 2 && !asked.IsEmpty && asked.Count(a => a.Body is AttackMonsterRequest) >= 2 && hits >= 5, far ? 55 : 45);
        check(label + "it walks to the group", asked.Any(a => a.Body is MapMovementRequest));
        check(label + "it attacks it", fights >= 1);
        check(label + "it is ready and plays its turns", hits >= 4 && asked.Any(a => a.Body is FightReadyRequest { IsReady: true }));
        check(label + "it wins, then attacks again", ok);
        check(label + "nothing asked wrongly", wrong.IsEmpty);
        check(label + "every request carries the client's own number, whole and readable", unread == 0 && asked.All(a => a.Uid == -1));
        // Stopped in the middle of a turn of its own: that turn may be finished, no other is begun.
        await Program2.Until(() => inFight && myTurn, 12);
        await Task.Delay(400);
        var atStop = asked.Count;
        slot.SetPaused(true);
        await Task.Delay(4000);
        var before = asked.Count;
        var late = asked.Skip(atStop).Select(a => a.Body.Descriptor.Name).ToList();
        Console.WriteLine($"      after the stop: {(late.Count == 0 ? "nothing" : string.Join(", ", late))}");
        check(label + "stopped in its turn, it finishes that one at most", late.Count(n => n == "FightTurnFinishRequest") <= 1 && !late.Contains("AttackMonsterRequest"));
        await Task.Delay(4000);
        check(label + "stopped again, it sends nothing more", asked.Count == before);
        await Program2.Until(() => clientSent == clientSays, 3);
        check(label + "all the client said arrived", Math.Abs(clientSent - clientSays) <= 1);
        Console.WriteLine($"      {fights} fights, {hits} hits, asked: {string.Join(", ", asked.GroupBy(a => a.Body.Descriptor.Name).Select(g => $"{g.Key} x{g.Count()}"))}");
        foreach (var w in wrong.Take(8))
        {
            Console.WriteLine("      WRONG " + w);
        }

        stop.Cancel();
        client.Close();
        await Task.Delay(500);
        check(label + "the character leaves with its connection", BotHub.Slots.Values.All(s => s.Id != slot.Id));
    }
}

/// <summary>The made-up run of the Grange du Tournesol Affamé: its real maps, door and replies, two rooms of its five.</summary>
internal sealed record Dungeon(long Start, int Door, int DoorCell, long Keeper, long[] Rooms, long Exit, long Outside, (int Actor, int Npc, long On)[] Npcs, int Ring, int Key, int Yes, int Leave)
{
    public const int Id = 8, Stranger = -4, Gate = -5, Way = -6;

    public static Dungeon Read(string data)
    {
        using var guide = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "npc-dungeon-guide.json")));
        var g = guide.RootElement.GetProperty("8");
        var keeper = g.GetProperty("near")[0].GetInt64();
        var npc = g.GetProperty("npc").GetInt32();
        var replies = g.GetProperty("replies").EnumerateArray().Select(r => r.GetInt32()).ToArray();
        var yes = g.GetProperty("confirm").EnumerateArray().Select(r => r.GetInt32()).ToArray();
        using var names = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "alea-names.json")));
        long[] rooms = [.. names.RootElement.GetProperty("dungeons").GetProperty("8").GetProperty("maps").EnumerateArray().Select(m => m.GetInt64()).Take(2)];
        var door = g.TryGetProperty("route", out var route) ? route[0] : default;
        var start = door.ValueKind == System.Text.Json.JsonValueKind.Undefined ? keeper : door.GetProperty("from").GetInt64();
        var exits = Path.Combine(data, "dungeon-exits.json");
        var old = !File.Exists(exits);
        var (exit, leave) = (keeper, 0);
        if (!old)
        {
            using var all = System.Text.Json.JsonDocument.Parse(File.ReadAllText(exits));
            exit = all.RootElement.GetProperty("maps").EnumerateArray().Select(m => m.GetInt64()).OrderBy(m => Math.Abs(m - rooms[0])).First();
            leave = all.RootElement.GetProperty("replies")[0].GetInt32();
        }

        (int, int, long)[] npcs = [(Stranger, 1234, keeper), (Gate, npc != 0 ? npc : 780, keeper)];
        return new(start, door.ValueKind == System.Text.Json.JsonValueKind.Undefined ? 0 : door.GetProperty("element").GetInt32(), start == keeper ? 0 : door.GetProperty("cell").GetInt32(), keeper, rooms, exit, start,
            old ? npcs : [.. npcs, (Way, 780, exit)], replies[0], replies[^1], yes[0], leave);
    }
}
