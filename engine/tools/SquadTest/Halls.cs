using A2B.Protocol;
using A2B.Relay;

/// <summary>The dungeon rooms without monsters where an NPC leads on to the boss (messages as recorded on 24 December).</summary>
internal static class HallsTest
{
    private const long Harebourg = 112202241, HarebourgBoss = 112203523, Givre = 59515138, GivreBoss = 59516162;

    public static async Task RunAsync(SchemaDecoder schemas, MapStore maps, string data, Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until)
    {
        async Task PlayAsync(string tag, int id, string mode, long hall, long npc, long[][] questions, long boss, long[] wanted, bool follower = false, bool monsters = false, bool quest = false)
        {
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, "halls " + tag, id, "Hall" + id);
            var step = 0;
            void Ask() => hero.Gets("NpcDialogQuestionMessage", ("messageId", 1L), ("dialogParams", new List<object?>()), ("visibleReplies", questions[step].Select(r => (object?)r).ToList()));
            void Room()
            {
                step = 0;
                var actors = new List<object?>
                {
                    Hero.Obj(("$type", "GameRolePlayNpcWithQuestInformations"), ("contextualId", -1L), ("npcId", npc), ("disposition", Hero.Obj(("cellId", 250L), ("direction", 1L)))),
                    Hero.Obj(("$type", "GameRolePlayCharacterInformations"), ("contextualId", hero.Id), ("disposition", Hero.Obj(("cellId", 316L), ("direction", 1L)))),
                };
                hero.Gets("CurrentMapMessage", ("mapId", hall));
                hero.Gets("MapComplementaryInformationsDataMessage", ("mapId", hall), ("actors", actors), ("interactiveElements", new List<object?>()), ("obstacles", new List<object?>()), ("statedElements", new List<object?>()));
            }

            var said = new List<long>();
            var inside = false;
            var launched = false;
            hero.Server = (h, name, fields) =>
            {
                switch (name)
                {
                    case "AscensionStatusRequestMessage":
                        h.Gets("AscensionStatusMessage", ("rank", 1L), ("level", 200L), ("requiredLevel", 100L), ("nextRank", 2L), ("nextRequiredLevel", 150L), ("finalMastery", false),
                            ("complete", false), ("ready", false), ("refusal", "Il reste des donjons"), ("entries", new List<object?>
                            {
                                Hero.Obj(("objectiveId", 2536L), ("achievementId", 48L), ("name", "Donjon des Scarafeuilles"), ("level", 60L), ("done", false)),
                            }));
                        break;
                    case "DungeonPartyFinderAvailableDungeonsRequestMessage":
                        h.Gets("DungeonFinderCatalogMessage", ("trousseauActive", false), ("trousseauSecondsLeft", 0L), ("entries", new List<object?> { Hero.Obj(("dungeonId", 45L), ("owned", true), ("enabled", true)) }));
                        break;
                    case "DungeonLaunchRequestMessage": launched = true; break;
                    case "NpcGenericActionRequestMessage": step = 0; Ask(); break;
                    case "NpcDialogReplyMessage":
                        said.Add(Convert.ToInt64(fields["replyId"]));
                        if (++step < questions.Length)
                        {
                            Ask();
                        }
                        else
                        {
                            h.Gets("LeaveDialogMessage", ("dialogType", 1L));
                            if (boss != 0)
                            {
                                inside = true;
                                h.Arrives(boss, 281, (-6, 281));
                            }
                        }

                        break;
                }
            };
            var dungeon = BotHub.DungeonOf(hall) ?? 0;
            (hero.Slot.Settings.Mode, hero.Slot.Settings.DungeonId, hero.Slot.Settings.HumanPace) = (mode, dungeon, false);
            if (follower)
            {
                var chief = BotHub.Open("halls chef " + id);
                (chief.Name, chief.Hall, chief.Settings.Paused, chief.Settings.Mode) = ("HallChef" + id, (hall, wanted.Select(w => (int)w).ToArray()), false, "table");
                chief.Squad = chief.Squad with { Id = id + 50, Name = chief.Name, Map = boss, MapReady = true, InDungeon = true };
                hero.Slot.Settings.Follow = chief.Name;
            }

            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            hero.Slot.Settings.Paused = false;
            Room();
            bool ok;
            if (monsters)
            {
                // Late: they come after the room.
                await Task.Delay(600);
                hero.Arrives(hall, 316, (-6, 281));
                await Task.Delay(5000);
                ok = said.Count == 0;
            }
            else if (quest)
            {
                await Task.Delay(6000);
                ok = said.Count == 0;
            }
            else if (boss == 0)
            {
                ok = await until(() => hero.Lines.ToArray().Any(l => l.Contains("HALL left aside")), 45) && said.All(wanted.Contains);
                ok &= mode != "table" || await until(() => launched, 45);
            }
            else
            {
                ok = await until(() => inside, 25) && said.SequenceEqual(wanted);
            }

            stop.Cancel();
            await run;
            check($"halls {tag}", ok);
            if (!ok)
            {
                Console.WriteLine($"   said {string.Join(",", said)} launched {launched}\n" + string.Join("\n", hero.Lines.TakeLast(25)));
            }

            BotHub.Close(hero.Slot.Id);
        }

        foreach (var (text, sign) in new (string, int)[]
        {
            ("Monter à la rencontre du Comte Harebourg.", 1), ("Confirmer ce choix.", 1), ("Rendre hommage à Tengu Givrefoux.", 1), ("Faire face au gardien.", 1), ("Entrer sans utiliser de clef.", 1),
            ("Prendre du temps pour réfléchir.", -1), ("Sortir des cavernes.", -1), ("Retourner à l'entrée des cavernes.", -1), ("Donner la clef.", 1), ("Utiliser le trousseau de clefs et entrer.", 1), ("Donner la panoplie Koalak", -1), ("Ne pas utiliser de clef.", -1),
            ("Descendre dans les cavernes.", 1), ("Non.", -1), ("Reprendre les Cavernes Givrefoux où vous les avez quittées.", -1), ("Téléporter les membres du groupe.", -1), ("En savoir plus sur ce donjon.", 0),
        })
        {
            if (Math.Sign(FightBot.HallScore(text)) != sign)
            {
                check($"halls: « {text} » is judged {FightBot.HallScore(text)}", false);
            }
        }

        await Task.WhenAll(
            PlayAsync("Harebourg, one reply", 7301, "dungeon", Harebourg, 2008, [[17827]], HarebourgBoss, [17827]),
            PlayAsync("Givrefoux alone, then confirmed", 7302, "dungeon", Givre, 1385, [[9093, 9092], [15929, 15928]], GivreBoss, [9092, 15928]),
            PlayAsync("only ways out: nothing said, the Table goes on", 7303, "table", Harebourg, 2008, [[18021 + 100000, 17824, 20889]], 0, []),
            PlayAsync("a follower says the leader's replies", 7304, "dungeon", Givre, 1385, [[9092, 9093], [15928, 15929]], GivreBoss, [9093, 15928], follower: true),
            PlayAsync("monsters that come late: the NPC is left alone", 7305, "dungeon", Harebourg, 2008, [[17827]], HarebourgBoss, [], monsters: true),
            PlayAsync("the way in is paid: the bunch of keys before the key", 7308, "dungeon", Harebourg, 2008, [[18021 + 100000, 17821, 17822, 17824]], HarebourgBoss, [17822]),
            PlayAsync("the way in is paid: the key when there is only that", 7309, "dungeon", Harebourg, 2008, [[17821, 17824]], HarebourgBoss, [17821]),
            PlayAsync("no key given when the way is free", 7310, "dungeon", Harebourg, 2008, [[17821, 17822, 17827]], HarebourgBoss, [17827]),
            PlayAsync("an NPC there for a quest is left alone", 7306, "dungeon", 209977344, 5896, [[17827]], HarebourgBoss, [], quest: true),
            PlayAsync("an NPC the client does not know: chosen by the text", 7307, "dungeon", 112201217, 99999, [[15929, 21348]], HarebourgBoss, [21348]));
    }
}
