using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

namespace A2B.Relay;

/// <summary>
/// The live link with the site (Supabase Realtime): after an order, the site sends "wake" on the public channel a2b-agent-&lt;id of this PC&gt;, and
/// <see cref="CloudLink"/> takes the order at once instead of at its next turn. Only a signal: the orders still come through a2b_push, so without
/// this link everything works as before, a second or two later.
/// </summary>
internal static class CloudWake
{
    private const int HeartbeatSeconds = 25, SilenceSeconds = 60, LongestWaitSeconds = 60;
    private static readonly SemaphoreSlim Signal = new(0, 1);

    /// <summary>Whether the channel is joined.</summary>
    public static bool Live { get; private set; }

    /// <summary>Waits for the next turn: true when the site woke the relay up before it.</summary>
    public static Task<bool> WaitAsync(int milliseconds, CancellationToken token) => Signal.WaitAsync(milliseconds, token);

    public static async Task RunAsync(CancellationToken token)
    {
        var failures = 0;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (CloudLink.Current is { } config && await CloudLink.AgentIdAsync(config, token) is { } agent)
                {
                    await ListenAsync(config, agent, () => failures = 0, token);
                }
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // Never more than a slower site: the regular sending goes on.
                if (failures == 0)
                {
                    Console.WriteLine($"site: live link lost ({e.Message})");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            finally
            {
                Live = false;
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Min(LongestWaitSeconds, 1 << Math.Min(failures++, 6))), token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private static async Task ListenAsync(CloudLink.Config config, string agent, Action joined, CancellationToken token)
    {
        var topic = "realtime:a2b-agent-" + agent;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var socket = new ClientWebSocket();
        var address = config.Url.TrimEnd('/').Replace("http", "ws", StringComparison.Ordinal) + "/realtime/v1/websocket?apikey=" + Uri.EscapeDataString(config.AnonKey) + "&vsn=1.0.0";
        stop.CancelAfter(TimeSpan.FromSeconds(SilenceSeconds));
        await socket.ConnectAsync(new Uri(address), stop.Token);
        await SendAsync(socket, topic, "phx_join", new JsonObject { ["config"] = new JsonObject { ["broadcast"] = new JsonObject { ["self"] = false }, ["presence"] = new JsonObject { ["key"] = string.Empty }, ["private"] = false } }, "1", stop.Token);
        var beat = BeatAsync(socket, config, stop);
        try
        {
            var buffer = new byte[8192];
            using var text = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var part = await socket.ReceiveAsync(buffer, stop.Token);
                if (part.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                text.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage)
                {
                    continue;
                }

                // The heartbeats are answered: a minute without anything means the line is dead.
                stop.CancelAfter(TimeSpan.FromSeconds(SilenceSeconds));
                var message = JsonNode.Parse(Encoding.UTF8.GetString(text.GetBuffer(), 0, (int)text.Length));
                text.SetLength(0);
                if (message?["topic"]?.GetValue<string>() != topic)
                {
                    continue;
                }

                var payload = message["payload"] as JsonObject;
                var status = payload?["status"]?.ToString();
                var signal = payload?["event"]?.ToString();
                switch (message["event"]?.GetValue<string>())
                {
                    case "phx_reply" when status == "ok":
                        if (!Live)
                        {
                            Live = true;
                            joined();
                            Console.WriteLine("site: live link on");
                        }

                        break;
                    case "phx_reply" or "phx_error" or "phx_close":
                        return;
                    case "broadcast" when signal == "wake":
                        Wake();
                        break;
                }
            }
        }
        finally
        {
            stop.Cancel();
            await beat;
        }
    }

    private static void Wake()
    {
        try
        {
            Signal.Release();
        }
        catch (SemaphoreFullException)
        {
            // Already asked.
        }
    }

    private static async Task BeatAsync(ClientWebSocket socket, CloudLink.Config config, CancellationTokenSource stop)
    {
        try
        {
            for (var second = 1; ; second++)
            {
                await Task.Delay(1000, stop.Token);
                if (CloudLink.Current != config)
                {
                    // Linked again or unlinked: this channel is not the right one any more.
                    stop.Cancel();
                    return;
                }

                if (second % HeartbeatSeconds == 0)
                {
                    await SendAsync(socket, "phoenix", "heartbeat", [], null, stop.Token);
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
        }
    }

    private static Task SendAsync(ClientWebSocket socket, string topic, string name, JsonObject payload, string? join, CancellationToken token)
    {
        var message = new JsonObject { ["topic"] = topic, ["event"] = name, ["payload"] = payload, ["ref"] = join ?? "2", ["join_ref"] = join };
        return socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJsonString()), WebSocketMessageType.Text, true, token);
    }
}
