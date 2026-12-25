using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2B.Relay;

/// <summary>
/// The link to the web site (A2B online): every second and a half the relay sends its characters to the site's server and takes the orders
/// given there, which it plays on its own page's API as if they came from it. The relay calls out: nothing on this PC is opened.
/// Set from the local page (Réglages, "Site en ligne") with the link code the site gives; kept in data/cloud.json.
/// </summary>
internal static class CloudLink
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };
    private static readonly HttpClient Local = new() { Timeout = TimeSpan.FromSeconds(5) };
    private static readonly JsonSerializerOptions Camel = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private static readonly object Gate = new();
    private static Config? _config;
    private static bool _loaded;

    public sealed record Config(string Url, string AnonKey, string Key);

    /// <summary>The last time the site answered, and why it did not when it did not.</summary>
    public static DateTime LastOk { get; private set; }

    public static string Error { get; private set; } = string.Empty;

    /// <summary>The PC's link to the site, one for every game: on Zia the bot's data folder is data/zia or data/multizia, the link stays in data/.</summary>
    public static string Home { get; set; } = string.Empty;

    /// <summary>
    /// A second relay running beside the first (A2B_CLOUD_AS, "zia" when the app runs Alea and Zia at once) is a PC of its own on the
    /// site, "&lt;PC&gt; (Zia)": its own link (cloud.zia.json), made from the first one's, so that neither takes the other's orders, drops the
    /// other's characters or overwrites its catalog.
    /// </summary>
    private static string Twin => Environment.GetEnvironmentVariable("A2B_CLOUD_AS") is { Length: > 0 } twin ? twin : string.Empty;

    private static string FilePath => Path.Combine(Home.Length > 0 ? Home : BotHub.DataDir, Twin.Length > 0 ? $"cloud.{Twin}.json" : "cloud.json");

    /// <summary>The second relay's own link, asked of the site with the first one's key the first time.</summary>
    private static async Task MakeTwinAsync(CancellationToken token)
    {
        var main = Path.Combine(Home.Length > 0 ? Home : BotHub.DataDir, "cloud.json");
        if (Twin.Length == 0 || File.Exists(FilePath) || !File.Exists(main))
        {
            return;
        }

        try
        {
            var first = JsonSerializer.Deserialize<Config>(File.ReadAllText(main), Camel);
            if (first is null)
            {
                return;
            }

            var key = (await RpcAsync(first, "a2b_twin_agent", new JsonObject { ["p_key"] = first.Key, ["p_suffix"] = char.ToUpperInvariant(Twin[0]) + Twin[1..] }, token))?.GetValue<string>();
            if (key is { Length: > 0 })
            {
                var own = first with { Key = key };
                lock (Gate)
                {
                    File.WriteAllText(FilePath, JsonSerializer.Serialize(own, Camel));
                    _config = own;
                    _loaded = true;
                }

                Console.WriteLine("site: this relay is linked as a PC of its own");
            }
        }
        catch (Exception e) when (e is IOException or JsonException or HttpRequestException or InvalidOperationException)
        {
            Console.WriteLine($"site: second link not made ({e.Message})");
        }
    }

    public static Config? Current
    {
        get
        {
            lock (Gate)
            {
                if (!_loaded)
                {
                    _loaded = true;
                    try
                    {
                        _config = File.Exists(FilePath) ? JsonSerializer.Deserialize<Config>(File.ReadAllText(FilePath), Camel) : null;
                    }
                    catch (Exception e) when (e is IOException or JsonException)
                    {
                        _config = null;
                    }
                }

                return _config;
            }
        }
    }

    /// <summary>Links to the site with its code (base64 of {"url","anonKey","key"}), or unlinks with an empty code. False when the code is not one.</summary>
    public static bool Link(string code)
    {
        Config? config = null;
        if (code.Trim().Length > 0)
        {
            try
            {
                var text = Encoding.UTF8.GetString(Convert.FromBase64String(code.Trim()));
                config = JsonSerializer.Deserialize<Config>(text, Camel);
            }
            catch (Exception e) when (e is FormatException or JsonException or ArgumentException)
            {
                return false;
            }

            if (config is null || !Uri.TryCreate(config.Url, UriKind.Absolute, out var url) || (url.Scheme != "https" && !url.IsLoopback) || config.AnonKey.Length == 0 || config.Key.Length < 16)
            {
                return false;
            }
        }

        lock (Gate)
        {
            _config = config;
            _loaded = true;
            Error = string.Empty;
            LastOk = default;
            try
            {
                if (config is null)
                {
                    File.Delete(FilePath);
                }
                else
                {
                    File.WriteAllText(FilePath, JsonSerializer.Serialize(config, Camel));
                }
            }
            catch (IOException)
            {
            }
        }

        return true;
    }

    /// <summary>The A2B web site's server (its public address and key, the same the site's page carries in config.js).</summary>
    private const string SiteUrl = "https://mxgpkvduyyyafhgotxlq.supabase.co";
    private const string SiteKey = "eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJpc3MiOiJzdXBhYmFzZSIsInJlZiI6Im14Z3BrdmR1eXl5YWZoZ290eGxxIiwicm9sZSI6ImFub24iLCJpYXQiOjE3OTcxNzg0NjgsImV4cCI6MjExMjc1NDQ2OH0.KEMtd9Wty6Su0reerOuhMXF7XQ1KTNKAlcuDWATk4IY";

    /// <summary>
    /// Links this PC by signing in to the site with the player's account: the site adds the PC (a2b_new_agent) and gives its key, kept like a
    /// link code would be. The password is only sent to the site's server, never kept. Empty when it worked, else why not, in French.
    /// </summary>
    public static async Task<string> SignInAsync(string email, string password)
    {
        try
        {
            using var signIn = new HttpRequestMessage(HttpMethod.Post, SiteUrl + "/auth/v1/token?grant_type=password")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { email, password }), Encoding.UTF8, "application/json"),
            };
            signIn.Headers.Add("apikey", SiteKey);
            using var session = await Http.SendAsync(signIn);
            var answer = JsonNode.Parse(await session.Content.ReadAsStringAsync());
            if (!session.IsSuccessStatusCode || answer?["access_token"]?.GetValue<string>() is not { } token)
            {
                return session.StatusCode == System.Net.HttpStatusCode.BadRequest ? "e-mail ou mot de passe refusé par le site" : $"le site a répondu {(int)session.StatusCode}";
            }

            // Already linked to this account, with a key the site knows: nothing to add.
            if (Current is { } known && known.Url == SiteUrl && await AgentIdAsync(known, default) is { } id && await OwnsAsync(token, id))
            {
                return string.Empty;
            }

            using var add = new HttpRequestMessage(HttpMethod.Post, SiteUrl + "/rest/v1/rpc/a2b_new_agent")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { p_name = Environment.MachineName }), Encoding.UTF8, "application/json"),
            };
            add.Headers.Add("apikey", SiteKey);
            add.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var added = await Http.SendAsync(add);
            var key = added.IsSuccessStatusCode ? JsonNode.Parse(await added.Content.ReadAsStringAsync())?.GetValue<string>() : null;
            if (key is null)
            {
                return "le site n'a pas pu ajouter ce PC";
            }

            var code = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new Config(SiteUrl, SiteKey, key), Camel)));
            return Link(code) ? string.Empty : "le lien n'a pas pu être gardé";
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            return "le site ne répond pas";
        }
    }

    /// <summary>This PC's id on the site; null when its key is not known there, or when the site cannot say.</summary>
    public static async Task<string?> AgentIdAsync(Config config, CancellationToken token)
    {
        try
        {
            return (await RpcAsync(config, "a2b_agent_id", new JsonObject { ["p_key"] = config.Key }, token))?.GetValue<string>();
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException || (e is TaskCanceledException && !token.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Whether the account's offer lets it play on this server (<see cref="ServerSeat"/>); null when the site does not answer.</summary>
    public static async Task<JsonNode?> SeatAsync(string server, bool playing, CancellationToken token)
    {
        try
        {
            var config = Current ?? new Config(SiteUrl, SiteKey, string.Empty);
            return await RpcAsync(config, "a2b_seat", new JsonObject { ["p_key"] = config.Key, ["p_server"] = server, ["p_playing"] = playing }, token);
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException || (e is TaskCanceledException && !token.IsCancellationRequested))
        {
            return null;
        }
    }

    /// <summary>Whether the signed-in account has this PC (the site only shows an account its own).</summary>
    private static async Task<bool> OwnsAsync(string session, string agent)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, SiteUrl + "/rest/v1/a2b_agents?select=id&id=eq." + agent);
        request.Headers.Add("apikey", SiteKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session);
        using var answer = await Http.SendAsync(request);
        return answer.IsSuccessStatusCode && JsonNode.Parse(await answer.Content.ReadAsStringAsync()) is JsonArray { Count: > 0 };
    }

    public static string StatusJson() => JsonSerializer.Serialize(new
    {
        linked = Current is not null,
        site = Current is { } c ? new Uri(c.Url).Host : string.Empty,
        lastOk = LastOk == default ? (DateTime?)null : LastOk,
        error = Error,
    }, Camel);

    public static async Task RunAsync(CancellationToken token)
    {
        var round = 0;
        var twinAsked = DateTime.UtcNow;
        await MakeTwinAsync(token);
        _ = CloudWake.RunAsync(token);
        while (!token.IsCancellationRequested)
        {
            bool woken;
            try
            {
                // Never two sendings closer than 300 ms; then the next turn, or the site's signal when an order is waiting.
                await Task.Delay(300, token);
                woken = await CloudWake.WaitAsync(1200, token);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (Current is not { } config)
            {
                // The PC may be linked while this second relay runs (the player signs in when SpBot opens): its own link is then made here.
                if (Twin.Length > 0 && DateTime.UtcNow - twinAsked > TimeSpan.FromSeconds(15))
                {
                    twinAsked = DateTime.UtcNow;
                    await MakeTwinAsync(token);
                }

                continue;
            }

            try
            {
                // The slower pages every 10 seconds, the statistics every 30, the catalog every 10 minutes.
                var orders = await PushAsync(config, !woken && round % 7 == 0, !woken && round % 20 == 0, !woken && round % 400 == 0, token);
                LastOk = DateTime.Now;
                Error = string.Empty;
                foreach (var order in orders)
                {
                    await PlayAsync(order, token);
                }
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
            {
                if (token.IsCancellationRequested)
                {
                    return;
                }

                Error = e is HttpRequestException { StatusCode: System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.BadRequest }
                    ? "clé refusée par le site : refais la liaison"
                    : "site injoignable";
            }

            // A sending asked by the site is one more: the slower pages keep their pace.
            if (!woken)
            {
                round++;
            }
        }
    }

    private static async Task<List<JsonNode>> PushAsync(Config config, bool pages, bool stats, bool catalog, CancellationToken token)
    {
        var bots = new JsonArray();
        var maps = new HashSet<long>();
        var icons = new HashSet<int>();
        var list = JsonNode.Parse(BotHub.BotsJson())?.AsArray() ?? [];
        foreach (var bot in list)
        {
            var id = bot?["id"]?.GetValue<string>();
            if (id is null || !BotHub.Slots.TryGetValue(id, out var slot))
            {
                continue;
            }

            // For the window on this PC only: what is sent to the site stays as it is.
            (bot as JsonObject)?.Remove("partners");
            (bot as JsonObject)?.Remove("partner");

            // The journal: its last 150 lines, with the number of the last one.
            var log = JsonNode.Parse(slot.LogJson(0))!;
            if (log["lines"] is JsonArray lines && lines.Count > 150)
            {
                log["lines"] = new JsonArray(lines.Skip(lines.Count - 150).Select(l => l?.DeepClone()).ToArray());
            }

            var entry = new JsonObject { ["bot"] = bot!.DeepClone(), ["map"] = JsonNode.Parse(slot.MapJson()), ["log"] = log };
            foreach (var actor in slot.Actors.Where(a => a.Pic > 0))
            {
                icons.Add(actor.Pic);
            }

            if (pages)
            {
                var extra = new JsonObject
                {
                    ["spells"] = JsonNode.Parse(slot.SpellsJson()),
                    ["groups"] = JsonSerializer.SerializeToNode(slot.LostGroups, Camel),
                    ["bag"] = JsonNode.Parse(slot.BagJson()),
                    ["gear"] = JsonNode.Parse(slot.GearJson()),
                    ["sheet"] = JsonNode.Parse(slot.SheetJson()),
                };
                if (stats)
                {
                    extra["stats"] = new JsonObject
                    {
                        ["session"] = JsonNode.Parse(slot.History.Report("session")),
                        ["today"] = JsonNode.Parse(slot.History.Report("today")),
                        ["week"] = JsonNode.Parse(slot.History.Report("week")),
                        ["month"] = JsonNode.Parse(slot.History.Report("month")),
                    };
                }

                entry["extra"] = extra;

                // The pictures of the items shown (bag, gear, sets): sent once each, like the maps.
                foreach (var icon in (extra["bag"] as JsonArray ?? []).Select(i => i?["icon"]?.GetValue<int>() ?? 0))
                {
                    icons.Add(icon);
                }

                foreach (var spell in extra["spells"] as JsonArray ?? [])
                {
                    icons.Add(spell?["icon"]?.GetValue<int>() ?? 0);
                }

                foreach (var worn in (extra["gear"]?["slots"] as JsonArray ?? []).SelectMany(s => new[] { s?["worn"], s?["best"] }))
                {
                    icons.Add(worn?["icon"]?.GetValue<int>() ?? 0);
                }

                foreach (var piece in (extra["gear"]?["sets"] as JsonArray ?? []).SelectMany(s => s?["pieces"] as JsonArray ?? []))
                {
                    icons.Add(piece?["icon"]?.GetValue<int>() ?? 0);
                }
            }

            bots.Add(entry);
            if (entry["map"]?["map"]?.GetValue<long>() is { } mapId and > 0)
            {
                maps.Add(mapId);
            }
        }

        // The pictures of the maps the characters stand on, for the site: sent once each, in the background.
        if (maps.Count > 0 && !_sendingMaps)
        {
            _sendingMaps = true;
            _ = Task.Run(() => SendMapsAsync(config, maps, token), token).ContinueWith(_ => _sendingMaps = false, TaskScheduler.Default);
        }

        // The Dofus and the lost fights stay with the PC on the site (even with no character in game): sent only when they changed.
        var kept = string.Empty;
        if (pages)
        {
            var dofus = JsonNode.Parse(DofusLog.Report())!.AsObject();

            // The Dofus collection shows every Dofus, held or not: their pictures go with the items'.
            foreach (var item in dofus["items"] as JsonArray ?? [])
            {
                icons.Add(item?["icon"]?.GetValue<int>() ?? 0);
            }

            dofus["weak"] = JsonNode.Parse(WeakFights.Report());
            kept = config.Key + dofus.ToJsonString();
        }

        icons.Remove(0);
        if (icons.Count > 0 && !_sendingIcons)
        {
            _sendingIcons = true;
            _ = Task.Run(() => SendIconsAsync(config, icons, token), token).ContinueWith(_ => _sendingIcons = false, TaskScheduler.Default);
        }

        if (!Fights.IsEmpty && !_sendingFights)
        {
            _sendingFights = true;
            _ = Task.Run(() => SendFightsAsync(config, token), token).ContinueWith(_ => _sendingFights = false, TaskScheduler.Default);
        }

        var changed = pages && kept != _keptSent;
        var body = new JsonObject
        {
            ["p_key"] = config.Key,
            ["p_bots"] = bots,
            ["p_catalog"] = catalog ? JsonNode.Parse(BotHub.CatalogJson()) : null,
            ["p_dofus"] = changed ? JsonNode.Parse(kept[config.Key.Length..]) : null,
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, config.Url.TrimEnd('/') + "/rest/v1/rpc/a2b_push")
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("apikey", config.AnonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AnonKey);
        using var answer = await Http.SendAsync(request, token);
        answer.EnsureSuccessStatusCode();
        if (changed)
        {
            _keptSent = kept;
        }

        var orders = JsonNode.Parse(await answer.Content.ReadAsStringAsync(token)) as JsonArray;
        return orders?.Where(o => o is not null).Select(o => o!).ToList() ?? [];
    }

    private static string _keptSent = string.Empty;
    private static readonly HashSet<long> SentMaps = [];
    private static volatile bool _sendingMaps;

    /// <summary>Sends the site the pictures it does not have yet (640 pixels wide, about 40 KB each), drawn by <see cref="MapPicture"/>.</summary>
    private static async Task SendMapsAsync(Config config, HashSet<long> maps, CancellationToken token)
    {
        var wanted = maps.Where(m => !SentMaps.Contains(m)).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        try
        {
            var known = await RpcAsync(config, "a2b_known_maps", new JsonObject { ["p_maps"] = new JsonArray(wanted.Select(m => (JsonNode)m).ToArray()) }, token);
            foreach (var id in known?.AsArray().Select(n => n!.GetValue<long>()) ?? [])
            {
                SentMaps.Add(id);
            }

            foreach (var map in wanted.Where(m => !SentMaps.Contains(m)))
            {
                if (MapPicture.SmallJpeg(map, 640) is not { } jpeg)
                {
                    SentMaps.Add(map);
                    continue;
                }

                await RpcAsync(config, "a2b_put_map", new JsonObject { ["p_key"] = config.Key, ["p_map"] = map, ["p_jpeg"] = Convert.ToBase64String(jpeg) }, token);
                SentMaps.Add(map);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Console.WriteLine($"site: map pictures not sent ({e.Message})");
        }
    }

    // The fights recorded (lost, left, or against a boss with its own mechanics), waiting to go to the site: 50 at most.
    private static readonly System.Collections.Concurrent.ConcurrentQueue<JsonObject> Fights = new();
    private static volatile bool _sendingFights;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(DateTime Day, string Names), int> WonSent = new();

    public static void QueueFight(string character, string server, string record, string[] journal)
    {
        if (Fights.Count >= 50 || JsonNode.Parse(record) is not JsonObject fight)
        {
            return;
        }

        // The site takes 200 a day: one evening of the same boss won 187 times (21 Dec) left no room for the fights that go wrong.
        if (fight["won"]?.GetValue<bool>() == true && WonSent.AddOrUpdate((DateTime.Today, fight["names"]?.ToString() ?? string.Empty), 1, (_, n) => n + 1) > 3)
        {
            return;
        }

        fight["character"] = character;
        fight["server"] = server;
        fight["journal"] = new JsonArray([.. journal.Select(l => (JsonNode)l)]);
        Fights.Enqueue(fight);
    }

    private static async Task SendFightsAsync(Config config, CancellationToken token)
    {
        try
        {
            while (Fights.TryPeek(out var fight))
            {
                await RpcAsync(config, "a2b_put_fight", new JsonObject { ["p_key"] = config.Key, ["p_fight"] = fight.DeepClone() }, token);
                Fights.TryDequeue(out _);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Console.WriteLine($"site: fight records not sent ({e.Message})");
        }
    }

    private static readonly HashSet<int> SentIcons = [];
    private static volatile bool _sendingIcons;

    /// <summary>Sends the site the item pictures it does not have yet (PNG from the Alea client, a few KB each), 60 at most a round.</summary>
    private static async Task SendIconsAsync(Config config, HashSet<int> icons, CancellationToken token)
    {
        var wanted = icons.Where(i => !SentIcons.Contains(i)).ToList();
        if (wanted.Count == 0)
        {
            return;
        }

        try
        {
            var known = await RpcAsync(config, "a2b_known_icons", new JsonObject { ["p_icons"] = new JsonArray(wanted.Select(i => (JsonNode)i).ToArray()) }, token);
            foreach (var id in known?.AsArray().Select(n => n!.GetValue<int>()) ?? [])
            {
                SentIcons.Add(id);
            }

            foreach (var icon in wanted.Where(i => !SentIcons.Contains(i)).Take(60))
            {
                if ((icon >= 10_000_000 ? WebAssets.Creature(icon) : WebAssets.Icon(icon)) is { Length: > 0 and < 70000 } png)
                {
                    await RpcAsync(config, "a2b_put_icon", new JsonObject { ["p_key"] = config.Key, ["p_icon"] = icon, ["p_png"] = Convert.ToBase64String(png) }, token);
                }

                SentIcons.Add(icon);
            }
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
        {
            Console.WriteLine($"site: item pictures not sent ({e.Message})");
        }
    }

    private static async Task<JsonNode?> RpcAsync(Config config, string name, JsonObject body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, config.Url.TrimEnd('/') + "/rest/v1/rpc/" + name)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("apikey", config.AnonKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config.AnonKey);
        using var answer = await Http.SendAsync(request, token);
        answer.EnsureSuccessStatusCode();
        var text = await answer.Content.ReadAsStringAsync(token);
        return text.Length == 0 ? null : JsonNode.Parse(text);
    }

    /// <summary>An order from the site, played on this relay's own page API (the same checks as a click on the local page).</summary>
    private static async Task PlayAsync(JsonNode order, CancellationToken token)
    {
        var path = order["path"]?.GetValue<string>();
        if (path is not ("/api/settings" or "/api/spells" or "/api/groups" or "/api/all"))
        {
            return;
        }

        var bot = order["bot"]?.GetValue<string>();
        var url = $"http://localhost:{WebUi.Port}{path}" + (bot is null ? string.Empty : "?bot=" + Uri.EscapeDataString(bot));
        using var content = new StringContent(order["body"]?.ToJsonString() ?? "{}", Encoding.UTF8, "application/json");
        try
        {
            using var answer = await Local.PostAsync(url, content, token);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
        }
    }
}
