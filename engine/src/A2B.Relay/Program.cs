using System.Net;
using System.Net.Sockets;
using A2B.Protocol;
using A2B.Relay;

// Usage: A2B.Relay <data-dir> [serverIp=51.210.165.32] [bind=127.0.0.1] [ports=3461,3462]
// A transparent relay: the client connects to this machine instead of the game server (the user points
// game.aleaonline.com at 127.0.0.1 in the hosts file); every byte is forwarded unchanged and the messages are listed.
if (args.Length == 4 && args[0] == "walk")
{
    // A.Relay walk <mapId> <fromCell> <toCell>: prints the walk the bot would send.
    var store = new MapStore();
    var mapId = long.Parse(args[1], System.Globalization.CultureInfo.InvariantCulture);
    var from = int.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);
    var to = int.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture);
    var cells = store.Walkable(mapId, false);
    Console.WriteLine($"map known: {cells is not null}");
    var path = cells is null ? null : ClientPath.Find(store.Info(mapId), cells, new HashSet<int>(), from, to);
    Console.WriteLine(path is null ? "no path" : $"path: {string.Join(' ', path)}");
    if (path is { Count: > 0 })
    {
        Console.WriteLine($"keys: {string.Join(' ', Pathfinder.Keys(from, path))}");
    }

    return 0;
}

if (args.Length < 1)
{
    Console.Error.WriteLine("usage: A2B.Relay <data-dir> [serverIp] [bind] [ports]");
    return 1;
}

var dataDir = args[0];

// The Nouvelle Main messages the schema cannot read: the bot reads them itself.
var RawNames = new HashSet<string> { "NewHandConfigurationMessage", "ChuteResultMessage", "DraftOfferMessage", "SongeRunStateMessage" };
BotHub.DataDir = dataDir;
CloudLink.Home = dataDir;
BotHub.UiDir = Path.Combine(dataDir, "..", "ui");
AscensionLog.Path = Path.Combine(dataDir, "ascension.log");
if (Environment.GetEnvironmentVariable("A2B_SERVER") == "zia")
{
    // The app was opened on a Zia server: that game is listened to, and Alea's part stays off. Each has its own data (tools/ZiaData), and
    // what the bot learns or the player chooses there stays apart from Alea's.
    var auto = Environment.GetEnvironmentVariable("A2B_ZIA") == "auto";
    var game = auto ? ZiaGame.Last(dataDir) : Environment.GetEnvironmentVariable("A2B_ZIA") == "multizia" ? ZiaGame.MultiZia : ZiaGame.RetroZia;
    var own = Path.Combine(dataDir, game.Folder);
    var hasData = File.Exists(Path.Combine(own, "zia-maps.json"));
    if (hasData)
    {
        BotHub.DataDir = own;
        ZiaRecorder.Path = Path.Combine(own, "recording.log");
    }
    else
    {
        Console.WriteLine($"{game.Name}: no data in {own}: listening only, no character shown");
    }

    using var ziaStop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; ziaStop.Cancel(); };
    var interfacePort = int.TryParse(Environment.GetEnvironmentVariable("A2B_UI_PORT"), out var chosenPort) ? chosenPort : 5050;
    var web = WebUi.RunAsync(interfacePort, ziaStop.Token);

    // The site (a2b-online): on Zia too. It was only started on Alea's path, so a PC linked to the site sent nothing from RetroZia.
    _ = CloudLink.RunAsync(ziaStop.Token);
    _ = ServerSeat.RunAsync(ziaStop.Token);
    var protocol = ZiaProtocol.TryLoad(out var problem);
    Console.WriteLine(protocol is null ? "RetroZia: " + problem : $"RetroZia: {protocol.Count} messages known");
    ServerProfile.Use(game.Name, "zia", dataDir, protocol?.Names);
    if (ZiaListener.FindCertificate() is not { } certificate)
    {
        ZiaListener.Fail("le certificat d'A2B pour RetroZia manque ; ferme et relance A2B");
        await web;
        return 1;
    }

    if (protocol is null)
    {
        ZiaListener.Fail(problem);
    }

    try
    {
        var players = hasData ? new ZiaPlayers(game, SchemaDecoder.Load(Path.Combine(dataDir, "alea-schema.json")), new MapStore(), SpellBook.Load(Path.Combine(own, "alea-spells.json"))) : null;
        await new ZiaListener(protocol, certificate) { Players = players, Change = auto ? g => g.Remember(dataDir) : null }.RunAsync(ZiaListener.Port, ziaStop.Token);
    }
    catch (OperationCanceledException)
    {
    }
    catch (SocketException e)
    {
        ZiaListener.Fail("le port 9000 est déjà pris par un autre programme : " + e.Message);
        await web;
    }

    return 0;
}

var serverIp = IPAddress.Parse(args.Length > 1 ? args[1] : "51.210.165.32");
var bind = IPAddress.Parse(args.Length > 2 ? args[2] : "127.0.0.1");
var ports = (args.Length > 3 ? args[3] : "3461,3462").Split(',').Select(p => int.Parse(p, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
var runs = args.Length > 4 ? int.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture) : 1;
var spellFile = Path.Combine(args.Length > 0 ? args[0] : ".", "alea-spells.json");
var book = File.Exists(spellFile) ? SpellBook.Load(spellFile) : null;
var maps = new MapStore(args.Length > 5 ? args[5] : null);
var table = ProtocolTable.Load(Path.Combine(dataDir, "alea-protocol.json"));
var schemas = SchemaDecoder.Load(Path.Combine(dataDir, "alea-schema.json"));
ServerProfile.Use("Alea", "alea", dataDir, table.Names);
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

var listeners = ports.Select(port =>
{
    var listener = new TcpListener(bind, port);
    listener.Start();
    Console.WriteLine($"relay listening on {bind}:{port}, forwarding to {serverIp}:{port}");
    return (listener, port);
}).ToList();

if (Environment.GetEnvironmentVariable("A2B_DEMO") == "1")
{
    // Fake characters, to look at the interface without Alea.
    foreach (var (id, name, level) in new[] { ("demo1", "Twix", 320), ("demo2", "Bubble", 200) })
    {
        var demo = BotHub.Open(id);
        demo.Name = name;
        demo.Current = new BotHub.Snapshot
        {
            Connected = true, Level = level, Map = 126091545, MapName = "Dents de Pierre [-5,-54]", DungeonName = "Grotte de Kanigroula", Cell = 281, Groups = 3, Fights = 14, Runs = 2,
            KeyName = "Clef de la Grotte de Kanigroula", KeysHeld = 7, KeysGained = 3,
            Keys = [new BotHub.KeyStock(15093, "Clef de la Grotte de Kanigroula", 7), new BotHub.KeyStock(14046, "Clef du Laboratoire de Nileza", 10)],
            Life = 4200, LifeMax = 5100, Ap = 12, Mp = 6, Kamas = 1_234_567, XpPercent = 42, XpLeft = 3_500_000, Pods = 2300, PodsMax = 4000, Wisdom = 420, Prospecting = 180,
        };
        demo.Breed = id == "demo1" ? 8 : 9;
        demo.IsCompanion = id == "demo2";
        demo.KnownSpells = [new BotHub.SpellInfo(32445, BotHub.SpellName(32445), 5, 4, 1, 9, 3, false, true), new BotHub.SpellInfo(32450, BotHub.SpellName(32450), 5, 3, 1, 8, 1, false, true), new BotHub.SpellInfo(32453, BotHub.SpellName(32453), 5, 2, 1, 6, 0, true, true)];
        demo.SpellRules[32450] = new BotHub.SpellRule(true, 2);
        demo.Log("BOT KEYS Clef de la Grotte de Kanigroula: 7 (+1), +3 since the bot started");
        demo.Log("BOT fight begins (boss=False)");
        demo.Log("BOT cast 32445 at cell 145: expects to hit 7 monster(s), 16929 damage");
        demo.Log("BOT FARM fights won or finished this session: 14; keys held: 7/10 wanted");
    }
}

_ = Task.Run(() => ItemBook.Name(0)); // read ahead, so that no fight waits for it
_ = WebUi.RunAsync(int.TryParse(Environment.GetEnvironmentVariable("A2B_UI_PORT"), out var uiPort) ? uiPort : 5050, stop.Token);
_ = CloudLink.RunAsync(stop.Token);
_ = ServerSeat.RunAsync(stop.Token);
_ = BridgeAsync(int.TryParse(Environment.GetEnvironmentVariable("A2B_BRIDGE_PORT"), out var bridgePort) ? bridgePort : 5051, stop.Token);
try
{
    await Task.WhenAll(listeners.Select(l => AcceptAsync(l.listener, l.port, stop.Token)));
}
catch (OperationCanceledException)
{
}

return 0;

// A message's name: from the client's protocol table, else from the schemas (Alea's own messages, named Alea<id> by tools/Protocol).
string Named(int id) => table.NameOf(id) is var name && name.StartsWith('?') ? schemas.MessageName(id) ?? name : name;

async Task AcceptAsync(TcpListener listener, int port, CancellationToken token)
{
    var sequence = 0;
    while (!token.IsCancellationRequested)
    {
        var client = await listener.AcceptTcpClientAsync(token);
        var tag = $"{port}#{++sequence}";
        _ = Task.Run(() => HandleAsync(client.GetStream(), client, port, tag, token), token);
    }
}

// The browser's game (play.aleaonline.com) reaches its server through a WebSocket that carries the TCP bytes. Its extension
// (browser/) points that WebSocket here instead: ws://localhost:5051/tcp?port=3462. Only that site may use it.
async Task BridgeAsync(int bridgePort, CancellationToken token)
{
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://localhost:{bridgePort}/");
    try
    {
        listener.Start();
    }
    catch (HttpListenerException e)
    {
        Console.WriteLine($"browser bridge not started: {e.Message}");
        return;
    }

    Console.WriteLine($"browser bridge listening on ws://localhost:{bridgePort}/tcp");
    token.Register(listener.Stop);
    var sequence = 0;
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

        var origin = context.Request.Headers["Origin"] ?? string.Empty;
        var path = context.Request.Url?.AbsolutePath ?? "/";
        var allowed = origin.Equals("https://play.aleaonline.com", StringComparison.OrdinalIgnoreCase) || origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);
        if (!context.Request.IsWebSocketRequest || !allowed)
        {
            context.Response.StatusCode = 403;
            context.Response.Close();
            continue;
        }

        if (path == "/ping")
        {
            // The extension asks whether the relay runs before sending the game here.
            _ = Task.Run(async () =>
            {
                var ping = await context.AcceptWebSocketAsync(null);
                await ping.WebSocket.CloseAsync(System.Net.WebSockets.WebSocketCloseStatus.NormalClosure, "A2B", CancellationToken.None);
            }, token);
            continue;
        }

        if (path != "/tcp" || !int.TryParse(context.Request.QueryString["port"], out var port) || !ports.Contains(port))
        {
            context.Response.StatusCode = 404;
            context.Response.Close();
            continue;
        }

        var tag = $"{port}#w{++sequence}";
        _ = Task.Run(async () =>
        {
            var socket = (await context.AcceptWebSocketAsync(null)).WebSocket;
            var stream = System.Net.WebSockets.WebSocketStream.Create(socket, System.Net.WebSockets.WebSocketMessageType.Binary, ownsWebSocket: true);
            await HandleAsync(stream, stream, port, tag, token);
        }, token);
    }
}

async Task HandleAsync(Stream clientStream, IDisposable client, int port, string tag, CancellationToken token)
{
    using (client)
    using (var server = new TcpClient())
    {
        try
        {
            await server.ConnectAsync(serverIp, port, token);
            Console.WriteLine($"[{tag}] connected");
            // The game connection (not the login one) gets the bot: client messages are renumbered through Upstream.
            var upstream = port == 3462 ? new Upstream(server.GetStream(), schemas.IdOf("GameMapMovementRequestMessage"))
            {
                // Each message the bot itself sends, apart from the game's own (which pass through as "->" lines).
                Sent = (id, actor) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] SENT {schemas.NameOf(id)} ({id}) for {actor}"),
            } : null;
            var slot = upstream is null ? null : BotHub.Open(tag);
            var bot = upstream is null || slot is null ? null : new FightBot(schemas, upstream, maps, book, Path.Combine(dataDir, "learned.json"), text => { Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] BOT {text}"); slot.Log(text); }, runs, slot);
            var toClient = new ClientWriter(clientStream);
            if (bot is not null)
            {
                bot.ToClient = toClient;
            }

            var duo = upstream is null || bot is null || slot is null ? null : new DuoLink(upstream, bot, id => StartCompanion(id, tag, upstream, slot, token));
            using var stopBot = CancellationTokenSource.CreateLinkedTokenSource(token);
            var botTask = bot?.RunAsync(stopBot.Token) ?? Task.CompletedTask;
            var up = PumpAsync(clientStream, server.GetStream(), true, tag, upstream, bot, duo, token);
            var down = PumpAsync(server.GetStream(), clientStream, false, tag, null, bot, duo, token, toClient);
            await Task.WhenAny(up, down);
            duo?.Close();
            await stopBot.CancelAsync();
            await botTask;
            BotHub.Close(tag);
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or System.Net.WebSockets.WebSocketException)
        {
        }

        Console.WriteLine($"[{tag}] closed");
    }
}

(FightBot Bot, Action Stop) StartCompanion(long id, string tag, Upstream upstream, BotHub.Slot leader, CancellationToken token)
{
    var name = tag + "-duo";
    var slot = BotHub.Open(name);
    slot.Name = "Compagnon";
    slot.IsCompanion = true;

    // It plays whenever the main character's bot does; pausing it alone leaves the companion to the player.
    slot.Settings.Paused = false;
    var bot = new FightBot(schemas, upstream, maps, book, Path.Combine(dataDir, "learned.json"), text => { Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{name}] BOT {text}"); slot.Log(text); }, runs, slot, id, leader);
    var stopCompanion = CancellationTokenSource.CreateLinkedTokenSource(token);
    _ = bot.RunAsync(stopCompanion.Token);
    return (bot, () =>
    {
        stopCompanion.Cancel();
        BotHub.Close(name);
    });
}

async Task PumpAsync(Stream from, Stream to, bool fromClient, string tag, Upstream? upstream, FightBot? bot, DuoLink? duo, CancellationToken token, ClientWriter? toClient = null)
{
    var buffer = new byte[65536];
    var pending = new List<byte>();
    var arrow = fromClient ? "->" : "<-";
    var renumber = fromClient && upstream is not null;
    while (true)
    {
        var n = await from.ReadAsync(buffer, token);
        if (n == 0)
        {
            return;
        }

        if (!fromClient && FightBot.DrivesDreams)
        {
            // The bot plays the Songes: the client must not open its Songes window over the fights (FightBot.Dreams.cs).
            FightBot.KeepDreamWindowShut(buffer.AsSpan(0, n));
        }

        if (!renumber && toClient is null)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), token);
        }

        pending.AddRange(buffer.AsSpan(0, n).ToArray());
        var frames = FrameReader.Read(pending.ToArray(), fromClient, out var used);
        pending.RemoveRange(0, used);
        if (toClient is not null)
        {
            // The server's bytes as they came; the bot may slip a message in only where they end on a whole message.
            await toClient.ForwardAsync(buffer.AsMemory(0, n), pending.Count == 0, token);
        }
        if (pending.Count > (1 << 20))
        {
            // The log can't follow this stream (not framed like the game's); keep forwarding without it.
            pending.Clear();
        }

        foreach (var frame in frames)
        {
            var fields = schemas.TryDecode(frame.Id, frame.Body.Span);
            var name = Named(frame.Id);
            AscensionLog.Note(tag, fromClient, name, null, frame.Body.Span);
            if (renumber && bot?.Withholds(name, fields) == true)
            {
                // The client ends the turn by itself when it thinks its player is away (its inactivity popup): the bot is playing, so it is not sent.
                Console.WriteLine($"[{tag}] {arrow} {name} withheld (the client's automatic turn end)");
                continue;
            }

            if (renumber)
            {
                await upstream!.ForwardAsync(frame, token);
            }

            if (duo is not null && frame.Id is DuoState.FromClient or DuoState.FromServer && DuoState.Unwrap(frame.Body) is { } inner)
            {
                var innerName = Named(inner.Id);
                AscensionLog.Note(tag, fromClient, innerName, inner.Actor, inner.Body.Span);
                var innerFields = schemas.TryDecode(inner.Id, inner.Body.Span);
                if (!fromClient && RawNames.Contains(innerName))
                {
                    duo.OnRaw(innerName, inner.Body, inner.Actor);
                }
                else if (fromClient)
                {
                    duo.OnClient(innerName, inner.Body, inner.Actor);
                }
                else if (innerFields is not null)
                {
                    duo.OnServer(innerName, innerFields, inner.Actor);
                }

                if (innerFields is not null)
                {
                    var innerText = SchemaDecoder.Format(innerFields);
                    Console.WriteLine($"[{tag}] {arrow} ({inner.Actor}) {innerName} {LogLines.Fields(innerName, innerText)}");
                }

                continue;
            }

            if (!fromClient && RawNames.Contains(name))
            {
                if (duo is not null)
                {
                    duo.OnRaw(name, frame.Body, null);
                }
                else
                {
                    bot?.OnServer(name, new Dictionary<string, object?> { ["raw"] = frame.Body.ToArray() });
                }
            }
            else if (fromClient)
            {
                duo?.OnClient(name, frame.Body, null);
                if (frame.Id == DuoState.Accept)
                {
                    duo?.OnAccepted();
                }
            }
            else if (frame.Id is DuoState.Status or DuoState.Begin or DuoState.Active || fields is null)
            {
                // The companion mode's own messages go there even now that the schemas can read them (they could not before).
                duo?.OnControl(frame.Id, frame.Body.Span);
            }
            else
            {
                duo?.OnServer(name, fields, null);
            }

            var text = fields is null ? $"{frame.Body.Length} bytes" : SchemaDecoder.Format(fields);
            Console.WriteLine($"[{tag}] {arrow} {name} {LogLines.Fields(name, text)}");
        }
    }
}
