using System.Net;
using System.Text;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>A small local web page (http://localhost:port) that shows the bot and lets the player change its settings.</summary>
internal static class WebUi
{
    /// <summary>The port the page listens on, for the orders the web site sends (CloudLink).</summary>
    public static int Port { get; private set; } = 5050;

    public static async Task RunAsync(int port, CancellationToken token)
    {
        Port = port;
        using var listener = new HttpListener();

        // localhost only by default. A2B_UI_HOST (for example "+" for every address, to open the page from a phone on the same
        // network) needs a URL reservation (netsh http add urlacl) and a firewall rule; the page has no password.
        var host = Environment.GetEnvironmentVariable("A2B_UI_HOST") is { Length: > 0 } wanted ? wanted : "localhost";
        listener.Prefixes.Add($"http://{host}:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException e)
        {
            Console.WriteLine($"interface not started: {e.Message}");
            return;
        }

        Console.WriteLine($"interface: http://{(host == "localhost" ? host : "<this machine>")}:{port}/");
        using var registration = token.Register(listener.Stop);
        while (!token.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
                return;
            }

            try
            {
                Handle(context);
            }
            catch (Exception e)
            {
                context.Response.StatusCode = 500;
                Console.WriteLine($"interface error: {e.Message}");
            }
            finally
            {
                context.Response.Close();
            }
        }
    }

    private static void Handle(HttpListenerContext context)
    {
        var path = context.Request.Url?.AbsolutePath ?? "/";
        if (path == "/api/catalog")
        {
            Write(context, "application/json", BotHub.CatalogJson());
        }
        else if (path == "/api/notes")
        {
            // What each version brings, newest first: shown once, at the first opening after an update.
            var notes = Path.Combine(BotHub.UiDir, "patch-notes.json");
            Write(context, "application/json", File.Exists(notes) ? File.ReadAllText(notes) : "[]");
        }
        else if (path == "/harvest")
        {
            Write(context, "text/html; charset=utf-8", HarvestMap.Page);
        }
        else if (path.StartsWith("/harvest/tile/", StringComparison.Ordinal))
        {
            if (HarvestMap.Tile(path) is { } jpg)
            {
                context.Response.ContentType = "image/jpeg";
                context.Response.Headers["Cache-Control"] = "max-age=86400";
                context.Response.OutputStream.Write(jpg);
            }
            else
            {
                context.Response.StatusCode = 404;
            }
        }
        else if (path.StartsWith("/mappic/", StringComparison.Ordinal))
        {
            // A map's picture, drawn from the Alea client as the game draws it: /mappic/<map id>.jpg
            if (long.TryParse(path[8..].Replace(".jpg", string.Empty, StringComparison.Ordinal), out var mapId) && MapPicture.Jpeg(mapId) is { } jpeg)
            {
                context.Response.ContentType = "image/jpeg";
                context.Response.Headers["Cache-Control"] = "max-age=86400";
                context.Response.OutputStream.Write(jpeg);
            }
            else
            {
                context.Response.StatusCode = 404;
            }
        }
        else if (path.StartsWith("/icon/", StringComparison.Ordinal))
        {
            // An item's picture, from the Alea client: /icon/<icon id>; 10 000 000 and up, a monster, class head or spell picture
            // (Zia's client, webp), the same numbers as the pictures sent to the website.
            if (int.TryParse(path[6..], out var icon) && (icon >= 10_000_000 ? WebAssets.Creature(icon) : WebAssets.Icon(icon)) is { } png)
            {
                context.Response.ContentType = WebAssets.TypeOf(icon);
                context.Response.Headers["Cache-Control"] = "max-age=86400";
                context.Response.OutputStream.Write(png);
            }
            else
            {
                context.Response.StatusCode = 404;
            }
        }
        else if (path.StartsWith("/art/", StringComparison.Ordinal))
        {
            // A class picture: /art/<banner|head|symbol>/<breed>/<0|1 female>
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 4 && int.TryParse(parts[2], out var breed) && WebAssets.Art(parts[1], breed, parts[3] == "1") is { } art)
            {
                context.Response.ContentType = art.Type;
                context.Response.Headers["Cache-Control"] = "max-age=86400";
                context.Response.OutputStream.Write(art.Bytes);
            }
            else
            {
                context.Response.StatusCode = 404;
            }
        }
        else if (path == "/api/cloud" && context.Request.HttpMethod == "GET")
        {
            Write(context, "application/json", CloudLink.StatusJson());
        }
        else if (path == "/api/cloud" && context.Request.HttpMethod == "POST")
        {
            // The link to the web site: { "code": "<link code from the site>" }, or an empty code to unlink.
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var code = document.RootElement.TryGetProperty("code", out var c) ? c.GetString() ?? string.Empty : string.Empty;
            if (!CloudLink.Link(code))
            {
                context.Response.StatusCode = 400;
            }

            Write(context, "application/json", CloudLink.StatusJson());
        }
        else if (path == "/api/cloud/login" && context.Request.HttpMethod == "POST")
        {
            // Links this PC by signing in to the site: { "email", "password" }; the password goes to the site's server only.
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            string Field(string name) => document.RootElement.TryGetProperty(name, out var v) ? v.GetString() ?? string.Empty : string.Empty;
            var why = CloudLink.SignInAsync(Field("email").Trim(), Field("password")).GetAwaiter().GetResult();
            Write(context, "application/json", JsonSerializer.Serialize(new { ok = why.Length == 0, error = why }));
        }
        else if (path == "/api/all" && context.Request.HttpMethod == "POST")
        {
            // Every character at once: { "paused": true|false } starts or stops them all.
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            if (document.RootElement.TryGetProperty("paused", out var all) && all.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                foreach (var each in BotHub.Slots.Values.Where(s => s.Settings.Paused != all.GetBoolean()))
                {
                    each.SetPaused(all.GetBoolean());
                    each.SaveSettings();
                    each.Log($"BOT settings: {(all.GetBoolean() ? "paused" : "running")} (every character, from the web page)");
                }
            }

            // { "weakReset": true|false } starts the report of the defeats again from now, or shows every fight again. Sent here because the
            // site's orders only go to a few paths.
            if (document.RootElement.TryGetProperty("weakReset", out var weak) && weak.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                WeakFights.Reset(weak.GetBoolean());
            }

            Write(context, "application/json", BotHub.BotsJson());
        }
        else if (path == "/api/harvest/world")
        {
            Write(context, "application/json", HarvestMap.WorldJson());
        }
        else if (path == "/api/harvest/bot")
        {
            Write(context, "application/json", HarvestMap.BotJson(SlotOf(context)));
        }
        else if (path == "/api/server")
        {
            Write(context, "application/json", WithProfile(Environment.GetEnvironmentVariable("A2B_SERVER") == "zia" ? ZiaListener.StateJson() : """{"server":"alea"}"""));
        }
        else if (path == "/api/bots")
        {
            Write(context, "application/json", BotHub.BotsJson());
        }
        else if (path == "/api/spells" && context.Request.HttpMethod == "GET")
        {
            Write(context, "application/json", SlotOf(context)?.SpellsJson() ?? "[]");
        }
        else if (path == "/api/spells" && context.Request.HttpMethod == "POST")
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var root = document.RootElement;
            var slot = SlotOf(context);
            if (slot is not null && root.TryGetProperty("spellId", out var id) && id.TryGetInt32(out var spell))
            {
                var current = slot.SpellRules.GetValueOrDefault(spell) ?? new BotHub.SpellRule();
                var enabled = root.TryGetProperty("enabled", out var e) && e.ValueKind is JsonValueKind.True or JsonValueKind.False ? e.GetBoolean() : current.Enabled;
                var max = root.TryGetProperty("max", out var m) && m.TryGetInt32(out var count) ? Math.Clamp(count, 0, 20) : current.MaxPerTurn;
                var ap = root.TryGetProperty("ap", out var a) && a.TryGetInt32(out var cost) ? Math.Clamp(cost, 0, 12) : current.Ap;
                var wish = root.TryGetProperty("wish", out var w) && w.TryGetInt32(out var liked) ? Math.Clamp(liked, -1, 1) : current.Wish;
                slot.SpellRules[spell] = new BotHub.SpellRule(enabled, max, ap, wish);
                slot.SaveRules();
                slot.Log($"BOT spell rule: {BotHub.SpellName(spell)} ({spell}) {(enabled ? "on" : "off")}, {(max > 0 ? max + " per turn at most" : "game limit")}{(ap > 0 ? ", costs " + ap + " AP" : string.Empty)}{(wish > 0 ? ", preferred" : wish < 0 ? ", kept for last" : string.Empty)}");
            }

            Write(context, "application/json", slot?.SpellsJson() ?? "[]");
        }
        else if (path == "/api/stats")
        {
            Write(context, "application/json", SlotOf(context)?.History.Report(context.Request.QueryString["period"] ?? "session") ?? "null");
        }
        else if (path == "/api/weak")
        {
            Write(context, "application/json", WeakFights.Report());
        }
        else if (path == "/api/dofus")
        {
            Write(context, "application/json", DofusLog.Report());
        }
        else if (path == "/api/bag")
        {
            Write(context, "application/json", SlotOf(context)?.BagJson() ?? "[]");
        }
        else if (path == "/api/gear")
        {
            Write(context, "application/json", SlotOf(context)?.GearJson() ?? "null");
        }
        else if (path == "/api/map")
        {
            Write(context, "application/json", SlotOf(context)?.MapJson() ?? "null");
        }
        else if (path == "/api/log")
        {
            Write(context, "application/json", SlotOf(context)?.LogJson(long.TryParse(context.Request.QueryString["since"], out var since) ? since : 0) ?? "null");
        }
        else if (path == "/api/groups" && context.Request.HttpMethod == "GET")
        {
            Write(context, "application/json", JsonSerializer.Serialize(SlotOf(context)?.LostGroups ?? [], new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
        }
        else if (path == "/api/groups" && context.Request.HttpMethod == "POST")
        {
            if (SlotOf(context) is { } forgetful)
            {
                forgetful.ForgetLosses = true;
            }

            Write(context, "application/json", "{}");
        }
        else if (path == "/api/sheet")
        {
            // The character's sheet (the Caractéristiques tab), as sent to the website.
            Write(context, "application/json", SlotOf(context)?.SheetJson() ?? "null");
        }
        else if (path == "/api/state")
        {
            Write(context, "application/json", SlotOf(context)?.StateJson() ?? "null");
        }
        else if (path == "/api/settings" && context.Request.HttpMethod == "POST")
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            using var document = JsonDocument.Parse(reader.ReadToEnd());
            var root = document.RootElement;
            var slot = SlotOf(context);
            var settings = slot?.Settings ?? BotHub.Defaults;
            if (root.TryGetProperty("mode", out var mode) && mode.GetString() is "farm" or "auto" or "dungeon" or "table" or "route" or "harvest" or "dreams" or "arena" or "zdungeon")
            {
                settings.Mode = mode.GetString()!;
            }

            if (root.TryGetProperty("route", out var route) && route.ValueKind == JsonValueKind.Array && route.GetArrayLength() <= 50)
            {
                settings.Route = [.. route.EnumerateArray().Where(d => d.TryGetInt32(out var id) && id > 0).Select(d => d.GetInt32())];
                settings.RouteStep = Math.Min(settings.RouteStep, settings.Route.Count);
            }

            // The items followed: [{ gid, since (ISO time), goal }], 40 at most.
            if (root.TryGetProperty("track", out var track) && track.ValueKind == JsonValueKind.Array && track.GetArrayLength() <= 40)
            {
                settings.Track = [.. track.EnumerateArray()
                    .Where(t => t.ValueKind == JsonValueKind.Object && t.TryGetProperty("gid", out var g) && g.TryGetInt32(out var id) && id > 0)
                    .Select(t => new BotHub.TrackedItem(
                        t.GetProperty("gid").GetInt32(),
                        t.TryGetProperty("since", out var s) && s.ValueKind == JsonValueKind.String && DateTime.TryParse(s.GetString(), System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at) ? at.ToLocalTime() : DateTime.Now,
                        t.TryGetProperty("goal", out var goal) && goal.TryGetInt64(out var wanted) ? Math.Clamp(wanted, 0, 100_000_000) : 0))
                    .DistinctBy(t => t.Gid)];
            }

            if (root.TryGetProperty("harvestJobs", out var jobs) && jobs.ValueKind == JsonValueKind.Array && jobs.GetArrayLength() <= 10)
            {
                settings.HarvestJobs = [.. jobs.EnumerateArray().Where(j => j.TryGetInt32(out var id) && HarvestBook.Jobs.ContainsKey(id)).Select(j => j.GetInt32()).Distinct()];
            }

            if (root.TryGetProperty("harvestRoute", out var harvestRoute) && harvestRoute.ValueKind == JsonValueKind.Array && harvestRoute.GetArrayLength() <= 300)
            {
                settings.HarvestRoute = [.. harvestRoute.EnumerateArray().Where(m => m.TryGetInt64(out var id) && id > 0).Select(m => m.GetInt64()).Distinct()];
                slot?.Log($"BOT harvest route: {(settings.HarvestRoute.Count == 0 ? "planned by the bot" : $"{settings.HarvestRoute.Count} map(s) drawn on the resource map")}");
            }

            if (root.TryGetProperty("harvestItems", out var harvestItems) && harvestItems.ValueKind == JsonValueKind.Array && harvestItems.GetArrayLength() <= 60)
            {
                settings.HarvestItems = [.. harvestItems.EnumerateArray().Where(i => i.TryGetInt32(out var id) && HarvestBook.OfItem(id) is not null).Select(i => i.GetInt32()).Distinct()];
                settings.HarvestItem = 0;
            }

            if (root.TryGetProperty("farmZone", out var farmZone) && farmZone.TryGetInt32(out var zone) && (zone == 0 || ZoneBook.Zones.ContainsKey(zone)))
            {
                settings.FarmZone = zone;
            }

            if (root.TryGetProperty("farmMonsters", out var farmMonsters) && farmMonsters.ValueKind == JsonValueKind.Array && farmMonsters.GetArrayLength() <= 60)
            {
                settings.FarmMonsters = [.. farmMonsters.EnumerateArray().Where(i => i.TryGetInt32(out var id) && ZoneBook.Monsters.ContainsKey(id)).Select(i => i.GetInt32()).Distinct()];
            }

            if (root.TryGetProperty("farmGear", out var farmGear) && farmGear.TryGetInt32(out var piece) && (piece == 0 || DropBook.MonstersFor(piece).Count > 0))
            {
                // The piece chosen adds its droppers to the monsters; the zone and the monsters the player chose stay.
                settings.FarmGear = piece;
                settings.FarmSet = 0;
                settings.SetFarmGoal(piece == 0 ? null : DropBook.MonstersFor(piece));
            }

            if (root.TryGetProperty("farmSet", out var farmSet) && farmSet.TryGetInt32(out var setWanted) && (setWanted == 0 || SetBook.Get(setWanted) is { } s0 && SetBook.Droppable(s0).Any()))
            {
                // The set chosen decides the monsters: those that drop the pieces still missing. Once all are owned the bot wears it.
                // The zone and the monsters the player chose stay: the droppers are added next to them.
                settings.FarmSet = setWanted;
                settings.FarmGear = 0;
                var owned = slot?.Gear?.Items.Select(i => i.Gid).Concat(slot.Bag.Select(b => b.Gid)).ToHashSet() ?? [];
                settings.SetFarmGoal(setWanted == 0 ? null : SetBook.MonstersFor(SetBook.Get(setWanted)!, owned));
                slot?.Log(setWanted == 0 ? "BOT FARM set goal removed" : $"BOT FARM set goal: {SetBook.Get(setWanted)!.Name}, {settings.FarmAdded.Count} monster(s) added to the farm");
                slot?.Wake?.Invoke();
            }

            if (root.TryGetProperty("harvestItem", out var harvestItem) && harvestItem.TryGetInt32(out var focus) && (focus == 0 || HarvestBook.OfItem(focus) is not null))
            {
                settings.HarvestItem = focus;
            }

            if (root.TryGetProperty("tourment", out var tourment) && tourment.TryGetInt32(out var tier) && tier is >= 0 and <= 5)
            {
                settings.Tourment = tier;
                slot?.Log(tier == 0 ? "BOT Tourment off: normal dungeons" : $"BOT Tourment {tier} chosen");
            }

            if (root.TryGetProperty("tourmentPush", out var push) && push.TryGetInt32(out var pushLevel) && pushLevel is >= 0 and <= 100)
            {
                settings.TourmentPush = pushLevel;
            }

            if (root.TryGetProperty("dreamProfile", out var dreamProfile) && dreamProfile.GetString() is { } profile && FightBot.DreamProfiles.Contains(profile))
            {
                settings.DreamProfile = profile;
                slot?.Log($"BOT Songes profile {profile} chosen");
            }

            if (root.TryGetProperty("arenaStone", out var stone) && stone.TryGetInt64(out var stoneUid) && stoneUid >= 0)
            {
                settings.ArenaStone = stoneUid;
                slot?.Log(stoneUid == 0 ? "BOT arena: every guardian stone" : $"BOT arena: stone {stoneUid} chosen");
            }

            if (root.TryGetProperty("dreamSkip", out var skip) && skip.ValueKind == JsonValueKind.Array && skip.GetArrayLength() <= 100)
            {
                settings.DreamSkip = [.. skip.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.String).Select(s => s.GetString()!.Trim()).Where(s => s.Length is > 0 and <= 60).Distinct(StringComparer.OrdinalIgnoreCase)];
                slot?.Log(settings.DreamSkip.Count == 0 ? "BOT Songes: every upgrade may be bought" : $"BOT Songes: never buys {string.Join(", ", settings.DreamSkip)}");
            }

            settings.DreamDepth = Number(root, "dreamDepth", settings.DreamDepth, 99);
            settings.DreamRuns = Number(root, "dreamRuns", settings.DreamRuns, 10000);
            foreach (var (flagName, setFlag) in new (string, Action<bool>)[]
            {
                ("dreamBuy", v => settings.DreamBuy = v), ("dreamMystery", v => settings.DreamMystery = v), ("dreamStopOnDefeat", v => settings.DreamStopOnDefeat = v),
            })
            {
                if (root.TryGetProperty(flagName, out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    setFlag(flag.GetBoolean());
                }
            }

            if (root.TryGetProperty("routeThen", out var then) && then.GetString() is "stop" or "loop" or "farm" or "auto")
            {
                settings.RouteThen = then.GetString()!;
            }

            if (root.TryGetProperty("routeStep", out var step) && step.TryGetInt32(out var s) && s >= 0)
            {
                settings.RouteStep = Math.Min(s, settings.Route.Count);
            }

            if (root.TryGetProperty("keysWanted", out var wanted) && wanted.TryGetInt32(out var w) && w is >= 0 and <= 10000)
            {
                settings.KeysWanted = w;
            }

            if (root.TryGetProperty("keyGid", out var key) && key.TryGetInt32(out var k) && k > 0)
            {
                settings.KeyGid = k;
            }

            if (root.TryGetProperty("dungeonId", out var dungeon) && dungeon.TryGetInt32(out var d) && d > 0)
            {
                settings.DungeonId = d;

                // The keys to gather are the chosen dungeon's own.
                if (BotHub.KeyOf(d) is > 0 and var dungeonKey)
                {
                    settings.KeyGid = dungeonKey;
                }
            }

            if (root.TryGetProperty("mule", out var mule) && mule.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.Mule = mule.GetBoolean();
            }

            if (slot is not null && root.TryGetProperty("follow", out var follow) && follow.ValueKind == JsonValueKind.String)
            {
                var wantedLeader = (follow.GetString() ?? string.Empty).Trim();
                var refusal = SquadPlan.Refusal(slot.Name, wantedLeader, BotHub.Choices());
                if (refusal.Length > 0)
                {
                    slot.Log($"BOT SQUAD cannot follow {wantedLeader}: {refusal}");
                }
                else
                {
                    settings.Follow = wantedLeader;
                    slot.Following = string.Empty;
                    slot.Log(wantedLeader.Length > 0 ? $"BOT SQUAD follows {wantedLeader}" : "BOT SQUAD follows nobody");
                    slot.Wake?.Invoke();
                }
            }

            if (slot is not null && root.TryGetProperty("companionId", out var partner) && partner.TryGetInt64(out var partnerId) && partnerId >= -1)
            {
                // 0: the last one played with, -1: none brought back.
                settings.CompanionId = partnerId;
                slot.CompanionAsked = partnerId >= 0;
                slot.CompanionNote = string.Empty;
                slot.Log($"BOT COMPANION choice: {(partnerId == 0 ? "the last one" : partnerId < 0 ? "nobody" : slot.Account.FirstOrDefault(c => c.Id == partnerId)?.Name ?? partnerId.ToString(System.Globalization.CultureInfo.InvariantCulture))}");
                slot.Wake?.Invoke();
            }

            // "Équiper cette panoplie": the auto-equip is turned off (it would take it off again), and the gear worn before is forgotten.
            if (slot is not null && root.TryGetProperty("wearSet", out var wearSet) && wearSet.TryGetInt32(out var setId) && SetBook.Get(setId) is { } set)
            {
                slot.SetAutoGear(false);
                slot.GearBefore = null;
                slot.SaveGear();
                slot.WearSet = setId;
                slot.Log($"BOT GEAR set asked: {set.Name}, put on out of a fight; auto-equip off");
                slot.Wake?.Invoke();
            }

            if (slot is not null && root.TryGetProperty("autoGear", out var gear) && gear.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                slot.SetAutoGear(gear.GetBoolean());
                slot.Log($"BOT auto-equip {GearPicker.Goal} {(slot.AutoGear ? "on: from the next fight" : "off: the former gear comes back at the next fight")}");
            }

            if (root.TryGetProperty("challenges", out var challenges) && challenges.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.Challenges = challenges.GetBoolean();
            }

            if (root.TryGetProperty("bossCapture", out var soul) && soul.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.BossCapture = soul.GetBoolean();
            }

            if (root.TryGetProperty("bossChest", out var chest) && chest.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.BossChest = chest.GetBoolean();
            }

            if (root.TryGetProperty("autoStart", out var auto) && auto.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.AutoStart = auto.GetBoolean();
            }

            if (root.TryGetProperty("stopAfterFight", out var after) && after.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.StopAfterFight = after.GetBoolean();
            }

            if (root.TryGetProperty("stopAfterDungeon", out var afterDungeon) && afterDungeon.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.StopAfterDungeon = afterDungeon.GetBoolean();
            }

            if (root.TryGetProperty("humanPace", out var pace) && pace.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.HumanPace = pace.GetBoolean();
            }

            if (root.TryGetProperty("raiseStat", out var raise) && raise.TryGetInt32(out var stat) && stat is -1 or 0 or (>= 10 and <= 15))
            {
                settings.RaiseStat = stat;
            }

            if (root.TryGetProperty("risk", out var riskValue) && riskValue.TryGetInt32(out var risk) && risk is >= 0 and <= 100)
            {
                settings.Risk = risk;
            }

            settings.PaceMs = Number(root, "paceMs", settings.PaceMs, 3000);
            settings.NewHandLevel = Number(root, "newHandLevel", settings.NewHandLevel, 200);
            settings.SelfHandLevel = Number(root, "selfHandLevel", settings.SelfHandLevel, 200);
            settings.StopFights = Number(root, "stopFights", settings.StopFights, 100000);
            settings.StopMinutes = Number(root, "stopMinutes", settings.StopMinutes, 10000);
            settings.StopLosses = Number(root, "stopLosses", settings.StopLosses, 100);
            settings.StopPods = Number(root, "stopPods", settings.StopPods, 100);
            settings.BankPods = Number(root, "bankPods", settings.BankPods, 100);
            settings.RestLife = Number(root, "restLife", settings.RestLife, 100);
            settings.HealLife = Number(root, "healLife", settings.HealLife, 100);
            settings.FightRisk = Number(root, "fightRisk", settings.FightRisk, 100);
            settings.FightFinish = Number(root, "fightFinish", settings.FightFinish, 100);
            settings.FightSupport = Number(root, "fightSupport", settings.FightSupport, 100);
            settings.FightRange = Number(root, "fightRange", settings.FightRange, 12);
            settings.FightFirst = Kinds(root, "fightFirst", settings.FightFirst);
            settings.FightLast = Kinds(root, "fightLast", settings.FightLast);
            settings.KeyPriceMax = Number(root, "keyPriceMax", settings.KeyPriceMax, 100_000_000);
            settings.KeyBudget = Number(root, "keyBudget", settings.KeyBudget, 2_000_000_000);
            if (root.TryGetProperty("buyKeys", out var buyKeys) && buyKeys.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.BuyKeys = buyKeys.GetBoolean();
            }
            if (root.TryGetProperty("bankGear", out var bankGear) && bankGear.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                settings.BankGear = bankGear.GetBoolean();
            }

            if (slot is not null && root.TryGetProperty("bankNow", out var bank) && bank.ValueKind == JsonValueKind.True)
            {
                slot.BankNow = true;
            }

            if (slot is { IsCompanion: false, Current.InFight: true } && root.TryGetProperty("leaveFight", out var leave) && leave.ValueKind == JsonValueKind.True)
            {
                slot.LeaveFight = true;
                slot.Log("BOT LEAVE asked by the player");
                slot.Wake?.Invoke();
            }

            if (root.TryGetProperty("paused", out var paused) && paused.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                if (slot is null)
                {
                    settings.Paused = paused.GetBoolean();
                }
                else
                {
                    slot.SetPaused(paused.GetBoolean());
                }
            }

            if (slot is { Orders: true } && root.TryGetProperty("order", out var order) && order.GetString() is "step" or "top" or "bottom" or "left" or "right")
            {
                slot.OrderNote = "En cours…";
                slot.Order = order.GetString()!;
                slot.Wake?.Invoke();
            }

            slot?.SaveSettings();

            BotHub.Defaults.Mode = settings.Mode;
            BotHub.Defaults.KeyGid = settings.KeyGid;
            BotHub.Defaults.KeysWanted = settings.KeysWanted;
            BotHub.Defaults.DungeonId = settings.DungeonId;
            slot?.Log($"BOT settings: mode {settings.Mode}, keys wanted {settings.KeysWanted}, dungeon {settings.DungeonId}, {(settings.Paused ? "paused" : "running")}");
            Write(context, "application/json", slot?.StateJson() ?? "null");
        }
        else if (path == "/")
        {
            var file = Path.Combine(BotHub.UiDir, "index.html");
            Write(context, "text/html; charset=utf-8", File.Exists(file) ? File.ReadAllText(file) : Page);
        }
        else
        {
            context.Response.StatusCode = 404;
        }
    }

    private static int Number(JsonElement root, string name, int current, int most) =>
        root.TryGetProperty(name, out var value) && value.TryGetInt32(out var number) ? Math.Clamp(number, 0, most) : current;

    /// <summary>A list of kinds of monsters, 200 at most.</summary>
    private static List<int> Kinds(JsonElement root, string name, List<int> current) =>
        root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array
            ? [.. list.EnumerateArray().Where(k => k.ValueKind == JsonValueKind.Number && k.TryGetInt32(out var id) && id > 0).Select(k => k.GetInt32()).Distinct().Take(200)] : current;

    private static BotHub.Slot? SlotOf(HttpListenerContext context)
    {
        var id = context.Request.QueryString["bot"];
        return id is not null && BotHub.Slots.TryGetValue(id, out var slot) ? slot : BotHub.Slots.Values.OrderBy(s => s.Id).FirstOrDefault();
    }

    private static void Write(HttpListenerContext context, string type, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        context.Response.ContentType = type;
        context.Response.Headers["Cache-Control"] = "no-store";
        context.Response.OutputStream.Write(bytes);
    }

    private const string Page = """
<!doctype html>
<html lang="fr">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>A2B Bot</title>
<style>
:root{--bg:#f4f5f7;--card:#fff;--text:#1c2430;--muted:#6b7686;--line:#e2e6ec;--accent:#2f6fed;--ok:#1f9d55;--warn:#d9822b;--bad:#d64545}
@media (prefers-color-scheme:dark){:root{--bg:#12161c;--card:#1b212a;--text:#e8ecf2;--muted:#8b97a8;--line:#2a323d;--accent:#5b8cff;--ok:#3ec97c;--warn:#f0a050;--bad:#ff6b6b}}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--text);font:15px/1.45 system-ui,Segoe UI,sans-serif}
header{display:flex;align-items:center;gap:12px;padding:14px 20px;border-bottom:1px solid var(--line);background:var(--card)}
header h1{font-size:18px;margin:0;flex:1}
.pill{padding:3px 10px;border-radius:99px;font-size:13px;font-weight:600;background:var(--line);color:var(--muted)}
.pill.ok{background:color-mix(in srgb,var(--ok) 18%,transparent);color:var(--ok)}
.pill.warn{background:color-mix(in srgb,var(--warn) 18%,transparent);color:var(--warn)}
.pill.bad{background:color-mix(in srgb,var(--bad) 18%,transparent);color:var(--bad)}
main{display:grid;grid-template-columns:repeat(auto-fit,minmax(320px,1fr));gap:16px;padding:16px 20px;max-width:1200px;margin:auto}
.card{background:var(--card);border:1px solid var(--line);border-radius:12px;padding:16px}
.card h2{margin:0 0 12px;font-size:13px;text-transform:uppercase;letter-spacing:.06em;color:var(--muted)}
.big{font-size:34px;font-weight:700;line-height:1.1}
.row{display:flex;justify-content:space-between;gap:12px;padding:6px 0;border-bottom:1px solid var(--line)}
.row:last-child{border:0}.row span:first-child{color:var(--muted)}
.bar{height:10px;border-radius:99px;background:var(--line);overflow:hidden;margin:10px 0 6px}
.bar i{display:block;height:100%;background:var(--accent);transition:width .4s}
label{display:block;font-size:13px;color:var(--muted);margin:10px 0 4px}
select,input{width:100%;padding:8px 10px;border-radius:8px;border:1px solid var(--line);background:var(--bg);color:var(--text);font:inherit}
button{padding:9px 16px;border-radius:8px;border:0;background:var(--accent);color:#fff;font:inherit;font-weight:600;cursor:pointer}
button.alt{background:var(--line);color:var(--text)}
.actions{display:flex;gap:10px;margin-top:14px}
.wide{grid-column:1/-1}
pre{margin:0;max-height:320px;overflow:auto;font:12.5px/1.5 ui-monospace,Consolas,monospace;white-space:pre-wrap;color:var(--muted)}
.muted{color:var(--muted);font-size:13px}
</style>
</head>
<body>
<header><h1>A2B — bot Alea</h1><span id="conn" class="pill">…</span><span id="run" class="pill">…</span></header>
<main>
 <section class="card"><h2>Clés</h2>
  <div class="big"><span id="held">0</span> <span class="muted" style="font-size:16px">/ <span id="wanted">0</span> voulues</span></div>
  <div class="bar"><i id="bar" style="width:0"></i></div>
  <div class="muted" id="keyname"></div>
  <div class="row"><span>Droppées depuis le démarrage</span><b id="gained">0</b></div>
  <div class="row"><span>Phase</span><b id="phase">—</b></div>
  <div class="row"><span>Runs du donjon</span><b id="runs">0</b></div>
 </section>
 <section class="card"><h2>Situation</h2>
  <div class="row"><span>Lieu</span><b id="where">—</b></div>
  <div class="row"><span>Zone</span><b id="map">—</b></div>
  <div class="row"><span>Case</span><b id="cell">—</b></div>
  <div class="row"><span>Groupes de monstres</span><b id="groups">0</b></div>
  <div class="row"><span>Monstres en combat</span><b id="monsters">0</b></div>
  <div class="row"><span>Combats terminés</span><b id="fights">0</b></div>
 </section>
 <section class="card"><h2>Réglages</h2>
  <label>Mode</label>
  <select id="mode"><option value="farm">Farm (rester sur la map)</option><option value="auto">Auto (farm puis donjon en boucle)</option><option value="dungeon">Donjon (lancé à la main)</option></select>
  <label>Clé suivie</label><select id="key"></select>
  <label>Clés à avoir avant de lancer le donjon</label><input id="wantedIn" type="number" min="0" max="10000">
  <label>Donjon</label><select id="dungeon"></select>
  <div class="actions"><button id="save">Appliquer</button><button class="alt" id="pause">Pause</button></div>
 </section>
 <section class="card"><h2>Inventaire des clés</h2><div id="keys" class="muted">—</div></section>
 <section class="card wide"><h2>Journal</h2><pre id="log"></pre></section>
</main>
<script>
const $=id=>document.getElementById(id);let paused=false,filled=false,catalogLoaded=false;
async function loadCatalog(){try{const c=await (await fetch('/api/catalog')).json();$('key').innerHTML=c.keys.map(k=>`<option value="${k.gid}">${k.name}</option>`).join('');$('dungeon').innerHTML=c.dungeons.map(k=>`<option value="${k.id}">${k.name} (niv. ${k.level})${k.manual?' ⚠ non géré':''}</option>`).join('');catalogLoaded=true}catch(e){}}
function setPill(el,text,cls){el.textContent=text;el.className='pill '+cls}
async function post(body){await fetch('/api/settings',{method:'POST',body:JSON.stringify(body)});}
function render(d){
 const s=d.state,c=d.settings;paused=c.paused;
 setPill($('conn'),s.connected?'Alea connecté':'Alea non connecté',s.connected?'ok':'bad');
 setPill($('run'),c.paused?'En pause':(s.inFight?'En combat':'Actif'),c.paused?'warn':'ok');
 $('held').textContent=s.keysHeld;$('wanted').textContent=c.keysWanted;
 $('bar').style.width=Math.min(100,c.keysWanted?100*s.keysHeld/c.keysWanted:0)+'%';
 $('keyname').textContent=s.keyName||'';
 $('gained').textContent=(s.keysGained>0?'+':'')+s.keysGained;
 $('phase').textContent=s.looping?'Donjon en boucle : '+s.dungeonName:(c.mode==='dungeon'?s.dungeonName:'Farm');
 $('runs').textContent=s.runs;
 $('where').textContent=s.inFight?'Combat':'Exploration';
 $('map').textContent=s.mapName||'—';$('cell').textContent=s.cell>=0?s.cell:'—';
 $('groups').textContent=s.groups;$('monsters').textContent=s.monsters;$('fights').textContent=s.fights;
 $('pause').textContent=c.paused?'Reprendre':'Pause';
 $('keys').innerHTML=s.keys.length?s.keys.map(k=>`<div class="row"><span>${k.name}</span><b>${k.quantity}</b></div>`).join(''):'Aucune clé en inventaire (ou inventaire pas encore reçu).';
 if(!catalogLoaded)return loadCatalog().then(()=>render(d));
 if(!filled){$('mode').value=c.mode;$('key').value=c.keyGid;$('wantedIn').value=c.keysWanted;$('dungeon').value=c.dungeonId;filled=true}
 const log=$('log'),atEnd=log.scrollTop+log.clientHeight>=log.scrollHeight-20;
 log.textContent=d.log.join('\n');if(atEnd)log.scrollTop=log.scrollHeight;
}
async function tick(){try{render(await (await fetch('/api/state')).json())}catch(e){setPill($('conn'),'Relais injoignable','bad')}}
$('save').onclick=async()=>{await post({mode:$('mode').value,keyGid:+$('key').value,keysWanted:+$('wantedIn').value,dungeonId:+$('dungeon').value});tick()};
$('pause').onclick=async()=>{await post({paused:!paused});tick()};
tick();setInterval(tick,1000);
</script>
</body>
</html>
""";

    /// <summary>Adds what the server allows ("profile": its activities and features) to its state, for the interface.</summary>
    private static string WithProfile(string json)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(json)?.AsObject() ?? [];
        node["profile"] = System.Text.Json.JsonSerializer.SerializeToNode(ServerProfile.Current.View);
        return node.ToJsonString();
    }
}
