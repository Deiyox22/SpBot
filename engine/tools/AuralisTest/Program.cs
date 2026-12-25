using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using A2B.Auralis;
using Dofus.Connection;
using Dofus.Game;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

// A made-up server and client on this computer: never the real ones.
var failed = 0;
void Check(string what, bool ok)
{
    Console.WriteLine((ok ? "ok   " : "FAIL ") + what);
    failed += ok ? 0 : 1;
}

static int Free() => Program2.Free();

static byte[] Framed(IMessage m) => Program2.Framed(m);

static async Task<byte[]> Take(Stream s, int n)
{
    var b = new byte[n];
    await s.ReadExactlyAsync(b).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
    return b;
}

static byte[] Game(IMessage m, bool request) => Program2.Game(m, request);

// A farm: AuralisTest play <copy of the data folder> near|far|dungeon|dungeonany|dungeonold. Never the live data.
if (args.Length == 3 && args[0] == "play")
{
    await Play.RunAsync(Check, args[1], args[2]);
    Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
    return failed;
}

const string Token = "made-up-token-123";
int login = Free(), gate = Free(), farLogin = Free(), farGame = Free();
var said = new ConcurrentQueue<string>();
var seen = new ConcurrentQueue<(bool FromClient, Seen Message)>();
using var stop = new CancellationTokenSource();
_ = new A2B.Auralis.Relay(said.Enqueue, (_, c, m) => seen.Enqueue((c, m))) { Resolve = (_, _) => Task.FromResult(IPAddress.Loopback), LoginPort = login, GamePort = gate, FarLoginPort = farLogin }.RunAsync(stop.Token);
var serverLogin = new TcpListener(IPAddress.Loopback, farLogin);
var serverGame = new TcpListener(IPAddress.Loopback, farGame);
serverLogin.Start();
serverGame.Start();
await Task.Delay(200);
Check("messages known", Messages.Count > 2000);

// Auralis's own build: event {1: Any}, request {1: Any, 2: uid}. The game's messages are kept whole, any other only by its size.
static byte[] Other(string name, byte[] value, bool request)
{
    byte[] Field(int n, byte[] b) => [(byte)((n << 3) | 2), (byte)b.Length, .. b];
    var any = Field(1, [.. Field(1, System.Text.Encoding.UTF8.GetBytes("type.ankama.com/" + name)), .. Field(2, value)]);
    return request ? Field(2, [.. any, 0x10, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x01]) : Field(1, any);
}

var turn = Messages.Read(Other("jyb", [8, 7], false));
Check("other build: a fight event is recorded whole", turn is { Name: "~jyb", Body: null, Kind: "événement" } && turn.Text.EndsWith("0807", StringComparison.Ordinal));
var walk = Messages.Read(Other("jsq", [16, 5], true));
Check("other build: a request is recorded with its number", walk is { Name: "~jsq", Kind: "demande" } && walk.Text.Contains("uid=-1 1005", StringComparison.Ordinal));
Check("other build: log-in, chat and unknown names are never written", new[] { "kry", "kso", "kub", "mio", "hpc", "zzz" }.All(n => Messages.Read(Other(n, [0xAB, 0xCD], false)) is { } q && !q.Text.Contains("ABCD", StringComparison.Ordinal)));

using (var client = new TcpClient())
{
    await client.ConnectAsync(IPAddress.Loopback, login);
    var near = client.GetStream();
    var hello = Framed(new LoginMessage { Request = new Request { Uuid = "a", Identification = new IdentificationRequest { ClientVersion = "3.8.4.9", TokenRequest = new TokenRequest { Token = "secret-login" } } } });
    await near.WriteAsync(hello);
    using var server = await serverLogin.AcceptTcpClientAsync();
    var far = server.GetStream();
    Check("log-in request passes unchanged", (await Take(far, hello.Length)).SequenceEqual(hello));

    var plain = Framed(new LoginMessage { Response = new Response { Uuid = "a", Pong = new Pong() } });
    var choice = Framed(new LoginMessage { Response = new Response { Uuid = "b", SelectServer = new SelectServerResponse { Success = new SelectServerResponse.Types.Success { Token = Token, Host = "127.0.0.1", Ports = { farGame } } } } });
    var sent = plain.Concat(choice).ToArray();
    foreach (var b in sent)
    {
        await far.WriteAsync(new[] { b });
    }

    Check("another answer passes unchanged, byte by byte", (await Take(near, plain.Length)).SequenceEqual(plain));
    var got = LoginMessage.Parser.ParseDelimitedFrom(near).Response;
    Check("the game address becomes ours, the token stays", got.SelectServer.Success is { Host: "127.0.0.1", Token: Token } s && s.Ports.Single() == gate && got.Uuid == "b");
}

using (var client = new TcpClient())
{
    await client.ConnectAsync(IPAddress.Loopback, gate);
    var near = client.GetStream();
    var hello = Game(new GameIdentificationRequest { LanguageCode = "fr", TicketKey = Token }, true);
    await near.WriteAsync(hello);
    using var server = await serverGame.AcceptTcpClientAsync();
    var far = server.GetStream();
    Check("game request passes unchanged", (await Take(far, hello.Length)).SequenceEqual(hello));

    // What the client announces of itself: unknown here, and never touched.
    var announce = Framed(new GameMessage { GameRequest = new GameRequest { Uid = 2, Content = new Any { TypeUrl = "type.auralis.game/com.auralis.protocol.v1.IntegrityEnvelope", Value = ByteString.CopyFrom(Enumerable.Range(0, 311).Select(i => (byte)i).ToArray()) } } });
    await near.WriteAsync(announce);
    Check("the client's announcement passes unchanged", (await Take(far, announce.Length)).SequenceEqual(announce));

    var map = Game(new MapCurrentEvent { MapId = 219678981 }, false);
    var many = Enumerable.Repeat(map, 3000).SelectMany(m => m).ToArray();
    var write = far.WriteAsync(many).AsTask();
    Check("3000 messages in a row pass unchanged", (await Take(near, many.Length)).SequenceEqual(many));
    await write;
    await Task.Delay(300);
    Check("all of them read", seen.Count(m => m.Message.Name == "MapCurrentEvent" && m.Message.Text.Contains("219678981")) == 3000);
    Check("the ticket is never written", !seen.Any(m => m.Message.Text.Contains(Token)) && !said.Any(t => t.Contains(Token) || t.Contains("secret-login")));
    Check("the announcement is written by name only", seen.Any(m => m.Message.Name.Contains("IntegrityEnvelope") && m.Message.Body is null));

    var noise = Enumerable.Repeat((byte)0xFF, 5000).ToArray();
    await far.WriteAsync(noise);
    Check("what cannot be read still passes", (await Take(near, noise.Length)).SequenceEqual(noise));
    server.Close();
    var end = new byte[1];
    Check("the server closing closes the client", await near.ReadAsync(end).AsTask().WaitAsync(TimeSpan.FromSeconds(5)) == 0);
}

using (var client = new TcpClient())
{
    await client.ConnectAsync(IPAddress.Loopback, login);
    var near = client.GetStream();
    byte[] tls = [0x16, 0x03, 0x01, 0, 5, 1, 2, 3, 4, 5];
    await near.WriteAsync(tls);
    using var server = await serverLogin.AcceptTcpClientAsync();
    var far = server.GetStream();
    Check("an encrypted connection passes unchanged", (await Take(far, tls.Length)).SequenceEqual(tls));
    await far.WriteAsync(tls);
    Check("and back", (await Take(near, tls.Length)).SequenceEqual(tls) && said.Any(t => t.Contains("chiffrée")));
}

stop.Cancel();
Console.WriteLine(failed == 0 ? "ALL OK" : $"{failed} FAILED");
foreach (var t in said) Console.WriteLine("  " + t);
return failed;

internal static class Program2
{
    public static int Free()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public static byte[] Framed(IMessage m)
    {
        using var s = new MemoryStream();
        m.WriteDelimitedTo(s);
        return s.ToArray();
    }

    public static byte[] Game(IMessage m, bool request, int uid = 1)
    {
        var any = new Any { TypeUrl = Messages.Url(m.Descriptor), Value = m.ToByteString() };
        return Framed(request ? new GameMessage { GameRequest = new GameRequest { Uid = uid, Content = any } } : new GameMessage { GameEvent = new GameEvent { Content = any } });
    }

    public static async Task<bool> Until(Func<bool> done, double seconds)
    {
        for (var end = DateTime.UtcNow.AddSeconds(seconds); DateTime.UtcNow < end; await Task.Delay(50))
        {
            if (done())
            {
                return true;
            }
        }

        return done();
    }
}
