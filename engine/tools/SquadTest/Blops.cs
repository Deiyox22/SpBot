using A2B.Protocol;
using A2B.Relay;

/// <summary>The Clos des Blops: the NPC of the hall is spoken to, and the Table's four Blops Royaux are all beaten.</summary>
internal static class BlopsTest
{
    private const long Farm = 126091545, Hall = 166990848, Room = 166987778, After = 166989826;
    private static readonly long[] Blops = [4535, 4533, 4534, 4532];

    public static async Task RunAsync(SchemaDecoder schemas, MapStore maps, string data, Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, bool minotot = false)
    {
        async Task PlayAsync(string tag, int id, bool answers, bool known, bool deaf, int runs)
        {
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, "blops " + tag, id, "Blop" + tag);
            var chosen = 0L;
            var talks = 0;
            List<long> fought = known ? [4535] : [];
            var before = fought.Count;
            void Hallway()
            {
                hero.Gets("CurrentMapMessage", ("mapId", Hall));
                hero.Gets("MapComplementaryInformationsDataMessage", ("mapId", Hall), ("actors", new List<object?>
                {
                    Hero.Obj(("$type", "GameRolePlayCharacterInformations"), ("contextualId", hero.Id), ("disposition", Hero.Obj(("cellId", 276L), ("direction", 1L)))),
                    Hero.Obj(("$type", "GameRolePlayNpcWithQuestInformations"), ("contextualId", -1L), ("npcId", 1034L), ("disposition", Hero.Obj(("cellId", 250L), ("direction", 1L)))),
                }), ("interactiveElements", new List<object?>()), ("obstacles", new List<object?>()), ("statedElements", new List<object?>()));
            }

            void Table() => hero.Gets("AscensionStatusMessage", ("rank", 1L), ("level", 200L), ("requiredLevel", 100L), ("nextRank", 2L), ("nextRequiredLevel", 150L), ("finalMastery", false),
                ("complete", false), ("ready", false), ("refusal", "Il reste des donjons"), ("entries", new List<object?>
                {
                    Hero.Obj(("objectiveId", 2548L), ("achievementId", 36L), ("name", "Donjon des Blops"), ("level", 60L), ("done", fought.Distinct().Count() == 4)),
                    Hero.Obj(("objectiveId", 2536L), ("achievementId", 48L), ("name", "Donjon des Scarafeuilles"), ("level", 60L), ("done", false)),
                }));

            hero.Server = (h, name, fields) =>
            {
                switch (name)
                {
                    case "AscensionStatusRequestMessage": Table(); break;
                    case "DungeonPartyFinderAvailableDungeonsRequestMessage":
                        h.Gets("DungeonFinderCatalogMessage", ("trousseauActive", false), ("trousseauSecondsLeft", 0L),
                            ("entries", new[] { 11, 45 }.Select(d => (object?)Hero.Obj(("dungeonId", (long)d), ("owned", true), ("enabled", true))).ToList()));
                        break;
                    case "DungeonLaunchRequestMessage" when Convert.ToInt64(fields["dungeonId"]) == 11: Hallway(); break;
                    case "AchievementDetailsRequestMessage" when answers:
                        h.Gets("AchievementDetailsMessage", ("achievement", Hero.Obj(("id", 36L), ("startedObjectives", new List<object?>()),
                            ("finishedObjective", fought.Select(f => (object?)Hero.Obj(("id", f == 4535 ? 227L : f == 4534 ? 228L : f == 4533 ? 229L : 230L), ("maxValue", 1L))).ToList()))));
                        break;
                    case "NpcGenericActionRequestMessage":
                        talks++;
                        if (!deaf || talks > 1)
                        {
                            h.Gets("NpcDialogQuestionMessage", ("messageId", 5403L), ("dialogParams", new List<object?>()), ("visibleReplies", Blops.Select(b => (object?)b).ToList()));
                        }

                        break;
                    case "NpcDialogReplyMessage":
                        var reply = Convert.ToInt64(fields["replyId"]);
                        if (Blops.Contains(reply))
                        {
                            chosen = reply;
                            h.Gets("NpcDialogQuestionMessage", ("messageId", 13780L), ("dialogParams", new List<object?>()), ("visibleReplies", new List<object?> { 15938L, 15934L }));
                        }
                        else if (reply == 15934)
                        {
                            h.Gets("LeaveDialogMessage", ("dialogType", 1L));
                            h.Arrives(Room, 281, (-6, 281));
                        }

                        break;
                    case "GameRolePlayAttackMonsterRequestMessage" when chosen != 0:
                        var blop = chosen;
                        chosen = 0;
                        _ = Task.Run(async () =>
                        {
                            h.Gets("GameFightStartingMessage", ("fightType", 4L), ("fightId", 5L), ("attackerId", (double)h.Id), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
                            await Task.Delay(300);
                            fought.Add(blop);
                            h.Gets("GameFightEndMessage", DungeonWorld.End(h.Id, true));
                            Table();
                            h.Arrives(After, 281);
                        });
                        break;
                }
            };
            (hero.Slot.Settings.Mode, hero.Slot.Settings.HumanPace) = ("table", false);
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            hero.Slot.Settings.Paused = false;
            hero.Arrives(Farm, 281);
            int[] Launched() { lock (hero.Sent) { return [.. hero.Sent.Where(s => s.Name == "DungeonLaunchRequestMessage").Select(s => Convert.ToInt32(s.Fields["dungeonId"]))]; } }
            var next = await until(() => Launched().Contains(45), 75);
            stop.Cancel();
            await run;
            var ok = next && Launched().Count(d => d == 11) == runs && fought.Count == 4 && fought.Distinct().Count() == 4 && (!deaf || talks == runs + 1);
            check($"blops {tag}: {runs} runs, a different Blop each time, then the next dungeon", ok);
            if (!ok)
            {
                Console.WriteLine($"   launched {string.Join(",", Launched())} fought {string.Join(",", fought.Skip(before))} talks {talks}\n" + string.Join("\n", hero.Lines.TakeLast(25)));
            }

            BotHub.Close(hero.Slot.Id);
        }

        async Task FollowerAsync()
        {
            using var stop = new CancellationTokenSource();
            var chief = BotHub.Open("blops chef");
            (chief.Name, chief.Blop, chief.Settings.Paused, chief.Settings.Mode) = ("BlopChef", 4534, false, "table");
            chief.Squad = chief.Squad with { Id = 7100, Name = chief.Name, Map = Room, MapReady = true, InDungeon = true };
            var hero = new Hero(schemas, maps, data, "blops suiveur", 7101, "BlopSuiveur");
            hero.Slot.Settings.Follow = chief.Name;
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Server = (h, name, fields) =>
            {
                if (name == "NpcGenericActionRequestMessage")
                {
                    h.Gets("NpcDialogQuestionMessage", ("messageId", 5403L), ("dialogParams", new List<object?>()), ("visibleReplies", Blops.Select(b => (object?)b).ToList()));
                }
            };
            hero.Login();
            hero.Slot.Settings.Paused = false;
            hero.Gets("CurrentMapMessage", ("mapId", Hall));
            hero.Gets("MapComplementaryInformationsDataMessage", ("mapId", Hall), ("actors", new List<object?>
            {
                Hero.Obj(("$type", "GameRolePlayCharacterInformations"), ("contextualId", hero.Id), ("disposition", Hero.Obj(("cellId", 276L), ("direction", 1L)))),
                Hero.Obj(("$type", "GameRolePlayNpcInformations"), ("contextualId", -1L), ("npcId", 1034L), ("disposition", Hero.Obj(("cellId", 250L), ("direction", 1L)))),
            }), ("interactiveElements", new List<object?>()), ("obstacles", new List<object?>()), ("statedElements", new List<object?>()));
            bool Same() { lock (hero.Sent) { return hero.Sent.Any(s => s.Name == "NpcDialogReplyMessage" && Convert.ToInt64(s.Fields["replyId"]) == 4534); } }
            var same = await until(Same, 25);
            stop.Cancel();
            await run;
            check("blops: a follower left in the hall chooses its leader's Blop", same);
            if (!same)
            {
                Console.WriteLine(string.Join("\n", hero.Lines.TakeLast(20)));
            }

            BotHub.Close(hero.Slot.Id);
            BotHub.Close(chief.Id);
        }

        // The Minotot: after the Minotoror, Lorkos is spoken to when the Table wants the Minotot, and left alone when it does not.
        async Task MinototAsync(string tag, int id, bool wanted, bool lets)
        {
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, "minotot " + tag, id, "Mino" + tag);
            List<int> beaten = [];
            void Hall()
            {
                hero.Gets("CurrentMapMessage", ("mapId", 34473476L));
                hero.Gets("MapComplementaryInformationsDataMessage", ("mapId", 34473476L), ("actors", new List<object?>
                {
                    Hero.Obj(("$type", "GameRolePlayNpcWithQuestInformations"), ("contextualId", -1L), ("npcId", 783L), ("disposition", Hero.Obj(("cellId", 250L), ("direction", 1L)))),
                    Hero.Obj(("$type", "GameRolePlayCharacterInformations"), ("contextualId", hero.Id), ("disposition", Hero.Obj(("cellId", 383L), ("direction", 1L)))),
                }), ("interactiveElements", new List<object?>()), ("obstacles", new List<object?>()), ("statedElements", new List<object?>()));
            }

            void Table()
            {
                List<object?> steps = [Hero.Obj(("objectiveId", 255L), ("achievementId", 32L), ("name", "Donjon du Minotoror"), ("level", 120L), ("done", beaten.Contains(4)))];
                if (wanted)
                {
                    steps.Add(Hero.Obj(("objectiveId", 307L), ("achievementId", 71L), ("name", "Salle du Minotot"), ("level", 160L), ("done", beaten.Contains(53))));
                }

                steps.Add(Hero.Obj(("objectiveId", 2536L), ("achievementId", 48L), ("name", "Donjon des Scarafeuilles"), ("level", 60L), ("done", false)));
                hero.Gets("AscensionStatusMessage", ("rank", 1L), ("level", 200L), ("requiredLevel", 100L), ("nextRank", 2L), ("nextRequiredLevel", 150L), ("finalMastery", false),
                    ("complete", false), ("ready", false), ("refusal", "Il reste des donjons"), ("entries", steps));
            }

            var map = 0L;
            hero.Server = (h, name, fields) =>
            {
                switch (name)
                {
                    case "AscensionStatusRequestMessage": Table(); break;
                    case "DungeonPartyFinderAvailableDungeonsRequestMessage":
                        h.Gets("DungeonFinderCatalogMessage", ("trousseauActive", false), ("trousseauSecondsLeft", 0L),
                            ("entries", new[] { 4, 45, 53 }.Select(d => (object?)Hero.Obj(("dungeonId", (long)d), ("owned", true), ("enabled", true))).ToList()));
                        break;
                    case "DungeonLaunchRequestMessage" when Convert.ToInt64(fields["dungeonId"]) == 4: h.Arrives(map = 34473474, 403, (-6, 403)); break;
                    case "DungeonLaunchRequestMessage" when Convert.ToInt64(fields["dungeonId"]) == 53: Hall(); break;
                    case "NpcGenericActionRequestMessage":
                        h.Gets("NpcDialogQuestionMessage", ("messageId", 3201L), ("dialogParams", new List<object?>()), ("visibleReplies", (lets ? [2838L, 6610L, 2835L] : new List<object?> { 2838L, 2835L })));
                        break;
                    case "NpcDialogReplyMessage" when Convert.ToInt64(fields["replyId"]) == 6610:
                        h.Gets("LeaveDialogMessage", ("dialogType", 1L));
                        h.Arrives(map = 34472450, 310, (-7, 310));
                        break;
                    case "GameRolePlayAttackMonsterRequestMessage" when map != 0:
                        var room = map;
                        map = 0;
                        _ = Task.Run(async () =>
                        {
                            h.Gets("GameFightStartingMessage", ("fightType", 4L), ("fightId", 5L), ("attackerId", (double)h.Id), ("defenderId", -1d), ("containsBoss", true), ("monsters", new List<object?>()));
                            await Task.Delay(300);
                            beaten.Add(room == 34473474 ? 4 : 53);
                            h.Gets("GameFightEndMessage", DungeonWorld.End(h.Id, true));
                            Table();
                            if (room == 34473474)
                            {
                                Hall();
                            }
                            else
                            {
                                h.Arrives(34473220, 314);
                            }
                        });
                        break;
                }
            };
            (hero.Slot.Settings.Mode, hero.Slot.Settings.HumanPace) = ("table", false);
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            hero.Slot.Settings.Paused = false;
            hero.Arrives(Farm, 281);
            int Count(string name) { lock (hero.Sent) { return hero.Sent.Count(s => s.Name == name); } }
            bool Launched(int d) { lock (hero.Sent) { return hero.Sent.Any(s => s.Name == "DungeonLaunchRequestMessage" && Convert.ToInt32(s.Fields["dungeonId"]) == d); } }
            var next = await until(() => Launched(45), 45);
            stop.Cancel();
            await run;
            var talks = Count("NpcGenericActionRequestMessage");
            var ok = next && beaten.SequenceEqual(wanted && lets ? [4, 53] : [4]) && (wanted ? talks >= 1 && talks <= 3 : talks == 0);
            check($"minotot {tag}: beaten {string.Join(",", beaten)}, spoke {talks} time(s), then the next dungeon", ok);
            if (!ok)
            {
                Console.WriteLine(string.Join("\n", hero.Lines.TakeLast(30)));
            }

            BotHub.Close(hero.Slot.Id);
        }

        if (minotot)
        {
            await Task.WhenAll(MinototAsync("wanted", 7201, true, true), MinototAsync("not wanted", 7202, false, true), MinototAsync("without a key", 7203, true, false));
            return;
        }

        await Task.WhenAll(PlayAsync("all four", 7001, true, false, false, 4), PlayAsync("one already beaten", 7002, true, true, false, 3),
            PlayAsync("the server does not say", 7003, false, false, false, 4), PlayAsync("silent NPC at first", 7004, true, false, true, 4), FollowerAsync());
    }
}
