using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Dofus.Connection;
using Google.Protobuf;

namespace A2B.Auralis;

/// <summary>
/// Auralis, listened to on the way: the client connects here, every byte goes on to the real server and back. One thing alone is changed: the
/// address of the game server in the log-in's answer, so that the game connection comes here too. The bot sends only while it plays (see Uplink), and what the
/// client says of itself (its files, its network card) goes on as it is. The log-in is never written: it carries the account's token.
/// </summary>
internal sealed class Relay(Action<string> say, Action<string, bool, Seen> seen)
{
    public const string Host = "jeu.play-auralis.com";

    private sealed record Choice(byte[] Token, string Host, int Port);

    private readonly ConcurrentQueue<Choice> _choices = new();
    private int _sequence;

    /// <summary>Said once, not at each message.</summary>
    private bool told, lost;

    /// <summary>Where the log-in server really is; the hosts file must not answer.</summary>
    public required Func<string, CancellationToken, Task<IPAddress>> Resolve { get; init; }

    /// <summary>The engine that plays; null: only listening.</summary>
    public Players? Follow { get; init; }

    public int LoginPort { get; init; } = 443;

    public int GamePort { get; init; } = 13468;

    /// <summary>The real log-in server's port (tests use another one than ours).</summary>
    public int FarLoginPort { get; init; } = 443;

    public async Task RunAsync(CancellationToken token)
    {
        using var login = new TcpListener(IPAddress.Loopback, LoginPort);
        using var game = new TcpListener(IPAddress.Loopback, GamePort);
        login.Start();
        game.Start();
        say($"Auralis : j'écoute sur 127.0.0.1:{LoginPort} (connexion) et 127.0.0.1:{GamePort} (jeu)");
        await Task.WhenAll(AcceptAsync(login, false, token), AcceptAsync(game, true, token));
    }

    private async Task AcceptAsync(TcpListener listener, bool game, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            var client = await listener.AcceptTcpClientAsync(token);
            _ = Task.Run(() => HandleAsync(client, game, $"auralis#{Interlocked.Increment(ref _sequence)}", token), token);
        }
    }

    private async Task HandleAsync(TcpClient client, bool game, string tag, CancellationToken token)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var server = new TcpClient();
        try
        {
            using (client)
            {
                client.NoDelay = server.NoDelay = true;
                var near = client.GetStream();
                var buffer = new byte[65536];

                // The client speaks first, on both connections.
                var n = await near.ReadAsync(buffer, stop.Token);
                if (n == 0)
                {
                    return;
                }

                var first = buffer.AsMemory(0, n);
                var secret = first.Span[0] == 0x16 && n > 2 && first.Span[1] == 0x03;
                var (host, port) = (Host, FarLoginPort);
                if (game)
                {
                    if (Chosen(first.Span) is not { } choice)
                    {
                        say($"[{tag}] une connexion de jeu sans choix de serveur : refusée");
                        return;
                    }

                    (host, port) = (choice.Host, choice.Port);
                }

                var address = IPAddress.TryParse(host, out var literal) ? literal : await Resolve(host, stop.Token);
                await server.ConnectAsync(address, port, stop.Token);
                var far = server.GetStream();
                say($"[{tag}] {(game ? "jeu" : "connexion")} ouverte{(secret ? ", chiffrée : transmise sans être lue" : string.Empty)}");

                var up = secret ? null : new Frames();
                var uplink = game && !secret && Follow is not null ? new Uplink(far, Follow.Schemas, up) : null;
                using var player = uplink is null ? null : Follow!.Open(tag, uplink, stop.Token);
                Read(up, first.Span, game, tag, true, player);
                await far.WriteAsync(first, stop.Token);
                var both = new[]
                {
                    uplink is null ? PumpAsync(near, far, d => Read(up, d, game, tag, true, player), stop.Token)
                        : UpAsync(near, uplink, d => Read(up, d, game, tag, true, player), stop.Token),
                    secret || game ? PumpAsync(far, near, Reader(secret ? null : new Frames(), game, tag, player), stop.Token) : AnswersAsync(far, near, tag, stop.Token),
                };
                var ended = await Task.WhenAny(both);

                // What the other side was still sending has a moment to pass.
                await Task.WhenAny(both.First(t => t != ended), Task.Delay(1000, stop.Token));
                await stop.CancelAsync();
            }
        }
        catch (Exception e) when (e is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            if (e is not OperationCanceledException)
            {
                say($"[{tag}] {e.Message}");
            }
        }
        finally
        {
            say($"[{tag}] fermée");
        }
    }

    private Action<ReadOnlySpan<byte>> Reader(Frames? frames, bool game, string tag, Players.Player? player) => d => Read(frames, d, game, tag, false, player);

    /// <summary>Shows the game's messages; reading never holds nor changes what passes. The log-in is not read here.</summary>
    private void Read(Frames? frames, ReadOnlySpan<byte> bytes, bool game, string tag, bool fromClient, Players.Player? player)
    {
        if (!game || frames is null || frames.Broken)
        {
            return;
        }

        frames.Add(bytes);
        while (frames.Next(out _, out var content))
        {
            if (Messages.Read(content.Span) is { } message)
            {
                seen(tag, fromClient, message);
                if (!told && message.Name.StartsWith('~'))
                {
                    told = true;
                    say($"[{tag}] messages d'une autre version du jeu : enregistrés, pas encore joués");
                }

                if (message.Body is { } body)
                {
                    player?.Take(fromClient, body);
                }
            }
            else if (!fromClient && !lost)
            {
                lost = true;
                say($"[{tag}] un message du serveur ne s'ouvre pas ({content.Length} octets)");
            }
        }

        if (frames.Broken)
        {
            say($"[{tag}] messages illisibles : je transmets sans lire");
        }
    }

    /// <summary>The client's side of a game that is played: its bytes and the bot's requests never mix (<see cref="Uplink"/>).</summary>
    private static async Task UpAsync(NetworkStream from, Uplink to, Action<ReadOnlySpan<byte>> read, CancellationToken token)
    {
        var buffer = new byte[65536];
        while (await from.ReadAsync(buffer, token) is var n and > 0)
        {
            await to.ForwardAsync(buffer.AsMemory(0, n), () => read(buffer.AsSpan(0, n)), token);
        }
    }

    private static async Task PumpAsync(NetworkStream from, NetworkStream to, Action<ReadOnlySpan<byte>> read, CancellationToken token)
    {
        var buffer = new byte[65536];
        while (await from.ReadAsync(buffer, token) is var n and > 0)
        {
            await to.WriteAsync(buffer.AsMemory(0, n), token);
            read(buffer.AsSpan(0, n));
        }
    }

    /// <summary>The log-in server's answers: each goes on as it came, but the choice of server, whose address becomes ours.</summary>
    private async Task AnswersAsync(NetworkStream from, NetworkStream to, string tag, CancellationToken token)
    {
        var frames = new Frames();
        var buffer = new byte[65536];
        while (await from.ReadAsync(buffer, token) is var n and > 0)
        {
            if (frames.Broken)
            {
                await to.WriteAsync(buffer.AsMemory(0, n), token);
                continue;
            }

            frames.Add(buffer.AsSpan(0, n));
            while (frames.Next(out var whole, out var content))
            {
                await to.WriteAsync(Redirected(content.Span, tag) ?? whole, token);
            }

            if (frames.Broken)
            {
                say($"[{tag}] réponse illisible : je transmets sans lire");
                await to.WriteAsync(frames.Rest, token);
            }
        }
    }

    private ReadOnlyMemory<byte>? Redirected(ReadOnlySpan<byte> content, string tag)
    {
        try
        {
            var message = LoginMessage.Parser.ParseFrom(content);
            if (message.Response?.SelectServer?.Success is not { Ports.Count: > 0 } success)
            {
                return null;
            }

            _choices.Enqueue(new Choice(Encoding.UTF8.GetBytes(success.Token), success.Host, success.Ports[0]));
            while (_choices.Count > 8)
            {
                _choices.TryDequeue(out _);
            }

            say($"[{tag}] serveur de jeu {success.Host}:{success.Ports[0]} : la suite passe par ici");
            success.Host = "127.0.0.1";
            success.Ports.Clear();
            success.Ports.Add(GamePort);
            using var changed = new MemoryStream();
            message.WriteDelimitedTo(changed);
            return changed.ToArray();
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    /// <summary>The server whose token the client presents; the last one chosen when it presents it in another form.</summary>
    private Choice? Chosen(ReadOnlySpan<byte> first)
    {
        var choices = _choices.ToArray();
        for (var i = choices.Length - 1; i >= 0; i--)
        {
            if (choices[i].Token.Length > 0 && first.IndexOf(choices[i].Token) >= 0)
            {
                return choices[i];
            }
        }

        return choices.LastOrDefault();
    }
}
