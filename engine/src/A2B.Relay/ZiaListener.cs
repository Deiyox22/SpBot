using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using A2B.Protocol;

namespace A2B.Relay;

/// <summary>
/// RetroZia, listened to only: its client speaks to auth.ziagames.net:9000 through an encrypted WebSocket. While the app is open on RetroZia,
/// the hosts file sends that name here and this machine trusts a certificate made for it (A2B.App, ZiaCertificate.cs). Every byte goes on
/// to the real server, whose own certificate is checked as usual; the messages are read on the way. The bot sends only what the player asks for (ZiaUplink.cs).
/// The log-in connection is never read beyond the messages' names: it carries the player's password.
/// </summary>
internal sealed class ZiaListener(ZiaProtocol? protocol, X509Certificate2 certificate)
{
    public const string Host = "auth.ziagames.net";
    public const int Port = 9000;

    private static int _worlds, _read, _unread;
    private static string _problem = string.Empty;
    private static volatile bool _captcha;
    private static string _elsewhere = string.Empty;

    private static string _game = string.Empty;
    private static volatile bool _switch;

    /// <summary>
    /// The player chose « MultiZia / RetroZia »: called when the character enters the one whose data is not loaded. That connection is closed at
    /// once and the app starts the relay again, which then reads the right data (too much of it is kept in memory to change it on the way).
    /// </summary>
    internal Action<ZiaGame>? Change { get; init; }

    /// <summary>Shows each character in the app; null when this server's data is missing.</summary>
    internal ZiaPlayers? Players { get; init; }

    /// <summary>For tests: where the real server is, and how its certificate is judged (never set in the program).</summary>
    internal IPEndPoint? Server { get; init; }

    internal RemoteCertificateValidationCallback? ServerCheck { get; init; }

    public static void Fail(string problem)
    {
        _problem = problem;
        Console.WriteLine("RetroZia: " + problem);
    }

    /// <summary>What the app shows: which game, whether a character is in it, and how many messages were read.</summary>
    public static string StateJson() => JsonSerializer.Serialize(new { server = "zia", connected = Volatile.Read(ref _worlds) > 0, read = Volatile.Read(ref _read), unread = Volatile.Read(ref _unread), captcha = _captcha, problem = _problem.Length > 0 ? _problem : _elsewhere, game = _game, @switch = _switch });

    /// <summary>The certificate the app made for this machine, with its key.</summary>
    public static X509Certificate2? FindCertificate()
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return store.Certificates.Where(c => c.HasPrivateKey && c.Subject.Contains("O=A2B", StringComparison.Ordinal) && c.Subject.Contains("CN=" + Host, StringComparison.Ordinal) && c.NotAfter > DateTime.Now)
            .OrderByDescending(c => c.NotAfter).FirstOrDefault();
    }

    public async Task RunAsync(int port, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"RetroZia: listening on 127.0.0.1:{port}, forwarding to {Host}:{Port}");
        var sequence = 0;
        while (!token.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(token);
            var tag = "zia#" + ++sequence;
            _ = Task.Run(() => HandleAsync(client, tag, token), token);
        }
    }

    private async Task HandleAsync(TcpClient client, string tag, CancellationToken token)
    {
        using var server = new TcpClient();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var world = false;
        ZiaPlayers.Player? player = null;
        ZiaUplink? uplink = null;
        try
        {
            using (client)
            {
                client.NoDelay = server.NoDelay = true;
                await using var near = new SslStream(client.GetStream());
                await near.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificateContext = SslStreamCertificateContext.Create(certificate, null, offline: true), ApplicationProtocols = [SslApplicationProtocol.Http11] }, stop.Token);
                var target = Server ?? new IPEndPoint(await ZiaDns.ResolveAsync(Host, stop.Token), Port);
                await server.ConnectAsync(target, stop.Token);
                await using var far = new SslStream(server.GetStream());
                await far.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = Host, ApplicationProtocols = [SslApplicationProtocol.Http11], RemoteCertificateValidationCallback = ServerCheck }, stop.Token);

                var (head, rest) = await ReadHeadAsync(near, stop.Token);
                var lines = head.Split("\r\n").ToList();
                var path = lines[0].Split(' ') is [_, var p, ..] ? p.Split('?')[0] : string.Empty;
                var socket = lines.Any(l => l.StartsWith("Upgrade:", StringComparison.OrdinalIgnoreCase) && l.Contains("websocket", StringComparison.OrdinalIgnoreCase));
                WebSocketTap? up = null, down = null;
                if (socket)
                {
                    // Without this offer the server does not compress, and the messages can be read as they are.
                    lines.RemoveAll(l => l.StartsWith("Sec-WebSocket-Extensions:", StringComparison.OrdinalIgnoreCase));
                    world = path.StartsWith("/ws/world/", StringComparison.Ordinal);
                    var kind = world ? "monde" : "connexion";
                    Console.WriteLine($"[{tag}] {kind} open");
                    if (world && Change is { } change && Players is { } ours && ZiaGame.At(path) is { } wanted && wanted != ours.Game)
                    {
                        Console.WriteLine($"[{tag}] {wanted.Name}, while the data of {ours.Game.Name} is loaded: starting again");
                        change(wanted);
                        _switch = true;
                        world = false;
                        return;
                    }

                    if (world)
                    {
                        _game = ZiaGame.At(path)?.Name ?? string.Empty;
                        Interlocked.Increment(ref _worlds);
                        ZiaRecorder.Begin();
                        uplink = Players is null ? null : new ZiaUplink(far) { Stopped = () => _captcha };
                        player = uplink is null ? null : Players?.Open(tag, path, uplink, stop.Token, out _elsewhere);
                    }

                    up = new WebSocketTap(false, data => Show(tag, kind, world, true, data, player));
                    down = new WebSocketTap(true, data => Show(tag, kind, world, false, data, player));
                }

                await far.WriteAsync(Encoding.Latin1.GetBytes(string.Join("\r\n", lines)), stop.Token);
                if (rest.Length > 0)
                {
                    await (uplink?.ForwardAsync(rest, stop.Token) ?? far.WriteAsync(rest, stop.Token).AsTask());
                    up?.Feed(rest);
                }

                await far.FlushAsync(stop.Token);
                await Task.WhenAny(PumpAsync(near, far, up, stop.Token, uplink), PumpAsync(far, near, down, stop.Token));
                await stop.CancelAsync();
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or System.Security.Authentication.AuthenticationException or ObjectDisposedException or System.ComponentModel.Win32Exception)
        {
            if (e is not OperationCanceledException)
            {
                Console.WriteLine($"[{tag}] {e.GetType().Name}: {e.Message}");
            }
        }
        finally
        {
            if (world)
            {
                Interlocked.Decrement(ref _worlds);
                _captcha = false;
                _elsewhere = string.Empty;
            }

            player?.Close();
            Console.WriteLine($"[{tag}] closed");
        }
    }

    private static async Task PumpAsync(Stream from, Stream to, WebSocketTap? tap, CancellationToken token, ZiaUplink? uplink = null)
    {
        var buffer = new byte[65536];
        while (await from.ReadAsync(buffer, token) is var n and > 0)
        {
            if (uplink is null)
            {
                await to.WriteAsync(buffer.AsMemory(0, n), token);
                await to.FlushAsync(token);
            }
            else
            {
                await uplink.ForwardAsync(buffer.AsMemory(0, n), token);
            }

            tap?.Feed(buffer.AsSpan(0, n));
        }
    }

    /// <summary>The request's first lines (with the empty line that ends them), and what came after.</summary>
    private static async Task<(string Head, byte[] After)> ReadHeadAsync(Stream stream, CancellationToken token)
    {
        var all = new List<byte>();
        var buffer = new byte[4096];
        while (all.Count < 65536)
        {
            var n = await stream.ReadAsync(buffer, token);
            if (n == 0)
            {
                throw new IOException("closed before its request");
            }

            all.AddRange(buffer.AsSpan(0, n));
            var bytes = all.ToArray();
            var end = bytes.AsSpan().IndexOf("\r\n\r\n"u8);
            if (end >= 0)
            {
                return (Encoding.Latin1.GetString(bytes, 0, end + 4), bytes[(end + 4)..]);
            }
        }

        throw new IOException("request too long");
    }

    private void Show(string tag, string kind, bool world, bool fromClient, List<byte> pending, ZiaPlayers.Player? player)
    {
        var frames = FrameReader.Read(pending.ToArray(), fromClient, out var used);
        pending.RemoveRange(0, used);
        foreach (var frame in frames)
        {
            var name = protocol?.NameOf(frame.Id) ?? "?" + frame.Id;
            var text = world ? protocol?.TryRead(frame.Id, frame.Body.Span) : null;
            if (world)
            {
                if (text is null && !ZiaProtocol.IsSecret(name))
                {
                    Interlocked.Increment(ref _unread);
                }
                else
                {
                    Interlocked.Increment(ref _read);
                }

                // The anti-bot question is the player's to answer: the app only tells them.
                _captcha = name switch { "CaptchaChallengeMessage" => true, "CaptchaResultMessage" => false, _ => _captcha };
                ZiaRecorder.Note(fromClient, frame.Id, name, frame.Body.Span);
                player?.Take(fromClient, name, frame.Body, text);
            }

            Console.WriteLine($"[{tag}] {kind} {(fromClient ? "->" : "<-")} {name} {(text is null ? $"{frame.Body.Length} bytes" : LogLines.Fields(name, text))}");
        }
    }
}

/// <summary>Takes the binary messages out of one direction of a WebSocket, without touching it.</summary>
internal sealed class WebSocketTap(bool skipHead, Action<List<byte>> onData)
{
    private const int Most = 16 << 20;
    private readonly List<byte> _raw = [];
    private readonly List<byte> _data = [];
    private bool _inHead = skipHead, _lost;

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        if (_lost)
        {
            return;
        }

        try
        {
            _raw.AddRange(bytes);
            Read();
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            // Reading must never cut the game.
            _lost = true;
            Console.WriteLine($"RetroZia: one connection can no longer be read ({e.Message}); it still goes on");
        }
    }

    private void Read()
    {
        var span = _raw.ToArray().AsSpan();
        var at = 0;
        if (_inHead)
        {
            var end = span.IndexOf("\r\n\r\n"u8);
            if (end < 0)
            {
                return;
            }

            at = end + 4;
            _inHead = false;
        }

        var added = false;
        while (at + 2 <= span.Length)
        {
            var code = span[at] & 15;
            var masked = (span[at + 1] & 128) != 0;
            long length = span[at + 1] & 127;
            var p = at + 2;
            var wide = length == 126 ? 2 : length == 127 ? 8 : 0;
            if (p + wide + (masked ? 4 : 0) > span.Length)
            {
                break;
            }

            if (wide > 0)
            {
                length = wide == 2 ? BinaryPrimitives.ReadUInt16BigEndian(span[p..]) : BinaryPrimitives.ReadInt64BigEndian(span[p..]);
                p += wide;
            }

            if (length is < 0 or > Most)
            {
                throw new FormatException("frame too long");
            }

            var mask = masked ? span.Slice(p, 4).ToArray() : null;
            p += masked ? 4 : 0;
            if (p + length > span.Length)
            {
                break;
            }

            if (code is 0 or 2)
            {
                var data = span.Slice(p, (int)length).ToArray();
                for (var i = 0; mask is not null && i < data.Length; i++)
                {
                    data[i] ^= mask[i & 3];
                }

                _data.AddRange(data);
                added = true;
            }

            at = p + (int)length;
        }

        _raw.RemoveRange(0, at);
        if (added)
        {
            onData(_data);
        }
    }
}

/// <summary>Asks this machine's DNS servers directly: the hosts file, which sends the name here, must not answer.</summary>
internal static class ZiaDns
{
    private static (IPAddress Address, DateTime Until)? _known;

    public static async Task<IPAddress> ResolveAsync(string host, CancellationToken token)
    {
        if (_known is { } known && known.Until > DateTime.UtcNow)
        {
            return known.Address;
        }

        var servers = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .OrderByDescending(n => n.GetIPProperties().GatewayAddresses.Count)
            .SelectMany(n => n.GetIPProperties().DnsAddresses).Where(a => !a.IsIPv6SiteLocal).Distinct().ToList();
        foreach (var server in servers)
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
                limit.CancelAfter(TimeSpan.FromSeconds(3));
                using var udp = new UdpClient(server.AddressFamily);
                udp.Connect(server, 53);
                var id = (ushort)Random.Shared.Next(65536);
                await udp.SendAsync(Question(id, host), limit.Token);
                var answer = (await udp.ReceiveAsync(limit.Token)).Buffer;
                if (FirstAddress(answer, id) is { } address && !IPAddress.IsLoopback(address))
                {
                    _known = (address, DateTime.UtcNow.AddMinutes(5));
                    return address;
                }
            }
            catch (Exception e) when (e is SocketException || (e is OperationCanceledException && !token.IsCancellationRequested))
            {
            }
        }

        throw new IOException($"the address of {host} was not found");
    }

    private static byte[] Question(ushort id, string host)
    {
        var bytes = new List<byte> { (byte)(id >> 8), (byte)id, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        foreach (var label in host.Split('.'))
        {
            bytes.Add((byte)label.Length);
            bytes.AddRange(Encoding.ASCII.GetBytes(label));
        }

        bytes.AddRange([0, 0, 1, 0, 1]);
        return [.. bytes];
    }

    internal static IPAddress? FirstAddress(byte[] m, ushort id)
    {
        try
        {
            if (BinaryPrimitives.ReadUInt16BigEndian(m) != id)
            {
                return null;
            }

            var at = Skip(m, 12) + 4;
            for (var left = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(6)); left > 0; left--)
            {
                at = Skip(m, at);
                var type = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(at));
                var length = BinaryPrimitives.ReadUInt16BigEndian(m.AsSpan(at + 8));
                if (type == 1 && length == 4)
                {
                    return new IPAddress(m.AsSpan(at + 10, 4));
                }

                at += 10 + length;
            }
        }
        catch (Exception e) when (e is ArgumentException or IndexOutOfRangeException)
        {
        }

        return null;
    }

    private static int Skip(byte[] m, int at)
    {
        while (m[at] != 0)
        {
            if (m[at] >= 0xC0)
            {
                return at + 2;
            }

            at += m[at] + 1;
        }

        return at + 1;
    }
}
