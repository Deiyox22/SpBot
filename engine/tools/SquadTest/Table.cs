using System.Buffers.Binary;
using System.Text;
using A2B.Protocol;
using A2B.Relay;

/// <summary>La Table of the first ranks (an achievement's steps): what is launched, and what the bot says when it cannot.</summary>
internal static class TableTest
{
    private const long Farm = 126091545;

    /// <summary>A room of the Cour du Bouftou Royal.</summary>
    private const long BossMap = 121374211;

    private static byte[] Status(int rank, bool ready, params (int Objective, int Achievement, string Name, bool Done)[] steps)
    {
        using var body = new MemoryStream();
        void Int(int v) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteInt32BigEndian(b, v); body.Write(b); }
        void Short(int v) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteInt16BigEndian(b, (short)v); body.Write(b); }
        void Text(string t) { var b = Encoding.UTF8.GetBytes(t); Short(b.Length); body.Write(b); }
        foreach (var v in (int[])[rank, 200, 50, rank + 1, 100, 866]) { Int(v); }
        Text("Les grandes choses"); Text("1-50");
        foreach (var f in (byte[])[0, 1, (byte)(ready ? 1 : 0), (byte)(ready ? 1 : 0)]) { body.WriteByte(f); }
        Text("Il reste des donjons"); Short(steps.Length);
        foreach (var (o, a, n, d) in steps) { Int(o); Int(a); Text(n); Short(40); body.WriteByte((byte)(d ? 1 : 0)); }
        return body.ToArray();
    }

    public static async Task RunAsync(SchemaDecoder schemas, MapStore maps, string data, Action<string, bool> check, bool ranks)
    {
        var (ready, accepts) = (false, true);
        async Task<Hero> Play(string tag, int[] owned, bool answers, bool mule, string? fighter, (int, int, string, bool)[] steps, int wait = 9000)
        {
            using var stop = new CancellationTokenSource();
            var rank = 0;
            var friend = BotHub.Open(tag + "-ami");
            (friend.Name, friend.Settings.Follow, friend.Settings.Mule, friend.Settings.Paused) = ("Ami" + tag, fighter is null ? string.Empty : tag, fighter == "mule", false);
            friend.Squad = friend.Squad with { Id = 1, Name = friend.Name, Map = Farm, MapReady = true, Party = 77, PartyChief = 6000 + tag.Length, PartySize = 2, PartyMax = 8, Opens = new HashSet<int> { 1, 45 } };
            var hero = new Hero(schemas, maps, data, tag, 6000 + tag.Length, tag);
            hero.Server = (h, name, _) =>
            {
                if (name == "AscensionStatusRequestMessage" && answers)
                {
                    // Through the real decoder: the bytes as the client's code reads them.
                    h.Bot.OnServer("AscensionStatusMessage", schemas.TryDecode(schemas.IdOf("AscensionStatusMessage"), Status(rank, ready && rank == 0, rank == 0 ? steps : [(2536, 48, "Donjon des Scarafeuilles", false)]))!);
                }
                else if (name == "AscensionRequestMessage" && accepts)
                {
                    rank++;
                    h.Gets("AscensionResultMessage", ("rank", (long)rank), ("level", 200L), ("requiredLevel", 100L));
                }
                else if (name == "DungeonPartyFinderAvailableDungeonsRequestMessage")
                {
                    h.Gets("DungeonFinderCatalogMessage", ("trousseauActive", false), ("trousseauSecondsLeft", 0L),
                        ("entries", owned.Select(d => (object?)Hero.Obj(("dungeonId", (long)d), ("owned", true), ("enabled", true))).ToList()));
                }
            };
            hero.Slot.Settings.Mode = "table";
            hero.Slot.Settings.Mule = mule;
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            hero.Slot.Settings.Paused = false;
            if (fighter is not null)
            {
                hero.Gets("PartyJoinMessage", ("partyId", 77L), ("partyType", 1L), ("partyLeaderId", (double)hero.Id), ("maxParticipants", 8L),
                    ("members", new List<object?> { Hero.Obj(("id", (double)hero.Id)), Hero.Obj(("id", 1d)) }), ("guests", new List<object?>()));
            }

            hero.Arrives(Farm, 281, (-1, 281));
            await Task.Delay(wait);
            stop.Cancel();
            await run;
            Console.WriteLine($"{tag}: paused={hero.Slot.Settings.Paused} table='{hero.Slot.Table}' doing='{hero.Slot.Doing}' stop='{hero.Slot.StopReason}'\n   "
                + string.Join(" ", hero.Sent.Select(s => s.Name + (s.Fields.TryGetValue("dungeonId", out var d) ? $"[{d}]" : string.Empty))));
            BotHub.Close(hero.Slot.Id);
            BotHub.Close(friend.Id);
            return hero;
        }

        (int, int, string, bool)[] steps = [(2532, 33, "Crypte de Kardorim", true), (2535, 37, "Donjon des Bouftous", false), (2536, 48, "Donjon des Scarafeuilles", false)];
        string Launch(Hero h) => h.Sent.FirstOrDefault(s => s.Name == "DungeonLaunchRequestMessage").Fields?["dungeonId"]?.ToString() ?? "none";
        if (ranks)
        {
            await Ranks();
            await Order();
            await Keys();
            return;
        }

        var plays = await Play("tableA", [90, 1, 45], true, false, null, steps);
        check("table rank 0: the first dungeon not done is launched, no monster attacked", Launch(plays) == "1" && plays.Count("GameRolePlayAttackMonsterRequestMessage") == 0);
        var second = await Play("tableBB", [45], true, false, null, steps);
        check("table rank 0: the one that opens is chosen", Launch(second) == "45");
        var none = await Play("tableCCC", [], true, false, null, steps);
        check("table rank 0: no key, stops and names them", none.Slot.Settings.Paused && Launch(none) == "none" && none.Count("GameRolePlayAttackMonsterRequestMessage") == 0 && none.Slot.StopReason.Contains("pas de clé", StringComparison.Ordinal));
        var silent = await Play("tableDDDD", [1], false, false, null, steps);
        check("table unknown: stops and says so, no monster attacked", silent.Slot.Settings.Paused && silent.Count("GameRolePlayAttackMonsterRequestMessage") == 0 && silent.Slot.StopReason.Contains("pas connue", StringComparison.Ordinal));
        var mule = await Play("tableEEEEE", [1], true, true, null, steps);
        check("mule: nothing launched, and says why", Launch(mule) == "none" && mule.Slot.Doing.Contains("Mule", StringComparison.Ordinal) && mule.Count("GameRolePlayAttackMonsterRequestMessage") == 0);
        var led = await Play("tableGGGGGGG", [1], true, true, "plays", steps);
        check("mule with a fighter who follows: launches its Table", Launch(led) == "1");
        var both = await Play("tableHHHHHHHH", [1], true, true, "mule", steps);
        check("two mules: nothing launched", Launch(both) == "none");
        var over = await Play("tableFFFFFF", [1], true, false, null, [(2532, 33, "Crypte de Kardorim", true)]);
        check("table all done: stops", over.Slot.Settings.Paused && over.Slot.StopReason.Contains("est faite", StringComparison.Ordinal));

        async Task Ranks()
        {
            ready = true;
            var up = await Play("tableIIIIIIIII", [1, 45], true, false, null, steps);
            check("rank ready: taken once, the dungeons left aside, then the next Table is played", up.Count("AscensionRequestMessage") == 1 && Launch(up) == "45" && up.Slot.Table.StartsWith("Rang 2", StringComparison.Ordinal));
            accepts = false;
            var no = await Play("tableJJJJJJJJJJ", [1, 45], true, false, null, steps, 32000);
            check("rank refused: asked twice, then stops and says so", no.Count("AscensionRequestMessage") == 2 && no.Slot.Settings.Paused && Launch(no) == "none" && no.Slot.StopReason.Contains("pas validé", StringComparison.Ordinal));
        }

        async Task Keys()
        {
            // 24 December, 17:07: not enough kamas on the character, then the player took some out of the bank and started the bot again.
            using var stop = new CancellationTokenSource();
            var hero = new Hero(schemas, maps, data, "tableKeys", 6099, "tableKeys");
            var (kamas, sold, gone) = (16000L, 0, false);
            var gid = (long)BotHub.KeyOf(1);
            hero.Server = (h, name, fields) =>
            {
                switch (name)
                {
                    case "ChatClientMultiMessage" when (string?)fields["content"] == ".hdv 1":
                        h.Gets("ExchangeStartedBidBuyerMessage");
                        break;
                    case "ExchangeBidHouseListMessage":
                        h.Gets("ExchangeTypesItemsExchangerDescriptionForUserMessage", ("objectGID", gid), ("objectType", 0L), ("itemTypeDescriptions", new List<object?>
                        {
                            Hero.Obj(("objectUID", 71L), ("prices", new List<object?> { 33333d })), Hero.Obj(("objectUID", 72L), ("prices", new List<object?> { 34000d })),
                        }));
                        break;
                    case "ExchangeBidHouseBuyMessage":
                        var uid = Convert.ToInt64(fields["uid"]);
                        if (uid == 71 || kamas < 34000)
                        {
                            gone = true;
                            h.Gets("ExchangeBidHouseBuyResultMessage", ("uid", uid), ("bought", false));
                            break;
                        }

                        sold++;
                        h.Gets("InventoryContentMessage", ("objects", new List<object?> { Hero.Obj(("objectUID", 5L), ("objectGID", gid), ("quantity", 1L), ("position", 63L), ("effects", new List<object?>())) }), ("kamas", 0L));
                        h.Gets("ExchangeBidHouseBuyResultMessage", ("uid", uid), ("bought", true));
                        break;
                    case "LeaveDialogRequestMessage":
                        h.Gets("ExchangeLeaveMessage");
                        break;
                }
            };
            (hero.Slot.Settings.Mode, hero.Slot.Settings.BuyKeys, hero.Slot.Settings.KeyPriceMax, hero.Slot.Settings.KeyBudget) = ("table", true, 150000, 300000);
            var run = hero.Bot.RunAsync(stop.Token);
            hero.Login();
            hero.Gets("KamasUpdateMessage", ("kamasTotal", kamas));
            hero.Gets("Alea12166", ("targetRank", 6L), ("requiredTourment", 0L), ("ready", false), ("ladders", new List<object?> { Hero.Obj(("dungeonId", 1L), ("mode", 0L), ("bestTourment", 0L), ("done", false)) }));
            hero.Slot.SetPaused(false);
            hero.Arrives(Farm, 281);
            for (var i = 0; i < 300 && !hero.Slot.Settings.Paused; i++) { await Task.Delay(100); }
            check($"keys: short of kamas, nothing tried and says so ({hero.Slot.StopReason})", hero.Slot.Settings.Paused && !gone && sold == 0 && hero.Slot.StopReason.Contains("pas assez de kamas", StringComparison.Ordinal));
            var why = hero.Slot.StopReason;
            hero.Slot.SetPaused(true);
            var again = BotHub.Open("tableKeysAgain");
            again.LoadSettings(Path.Combine(data, "bot-settings.tableKeys.json"));
            check("keys: the reason stays, stopped again or after the relay restarts", hero.Slot.StopReason == why && again.StopReason == why);
            BotHub.Close(again.Id);
            kamas = 250000;
            hero.Gets("KamasUpdateMessage", ("kamasTotal", kamas));
            hero.Slot.SetPaused(false);
            for (var i = 0; i < 400 && Launch(hero) == "none"; i++) { await Task.Delay(100); }
            check($"keys: started again with kamas, the first lot is gone, the next one is bought ({sold}), the dungeon is launched", gone && sold == 1 && Launch(hero) == "1");
            stop.Cancel();
            await run;
            File.WriteAllLines(Path.Combine(data, "table-keys.log"), hero.Lines);
            BotHub.Close(hero.Slot.Id);
        }

        async Task Order()
        {
            ready = false;
            var easy = await Play("tableKKKKKKKKKKK", [41, 3], true, false, null, [(2559, 0, "Goulet du Rasboul", false), (2560, 0, "Bibliothèque du Maître Corbac", false)]);
            check("table: the boss the bot has no rule for comes after the others", Launch(easy) == "3" && easy.Slot.Table.Contains("Corbac", StringComparison.Ordinal));
            File.WriteAllText(Path.Combine(data, "history.tableLLLLLLLLLLLL.jsonl"), $"{{\"at\":\"{DateTime.Now:O}\",\"won\":false,\"boss\":true,\"map\":{BossMap},\"group\":\"Bouftou Royal\"}}\n");
            var lost = await Play("tableLLLLLLLLLLLL", [1, 45], true, false, null, steps);
            check("table: a boss already lost comes after the others", Launch(lost) == "45");
        }
    }
}
