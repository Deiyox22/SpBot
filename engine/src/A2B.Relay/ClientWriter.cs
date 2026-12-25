using A2B.Protocol;

namespace A2B.Relay;

/// <summary>
/// The game client side of one connection: the server's bytes go through here, and the bot can slip in a message of its own for the client
/// alone (the server never sees it). Such a message is written only between two whole server messages, never inside one.
/// </summary>
internal sealed class ClientWriter(Stream client)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _atBoundary = true;

    /// <summary>Forwards bytes of the server; <paramref name="boundaryAfter"/> says whether they end on the end of a message.</summary>
    public async Task ForwardAsync(ReadOnlyMemory<byte> bytes, bool boundaryAfter, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await client.WriteAsync(bytes, token);
            _atBoundary = boundaryAfter;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sends message <paramref name="id"/> to the client as if the server had; false when no gap between server messages came in 1 s.</summary>
    public async Task<bool> SendAsync(int id, byte[] body, CancellationToken token)
    {
        for (var attempt = 0; attempt < 20; attempt++)
        {
            await _gate.WaitAsync(token);
            try
            {
                if (_atBoundary)
                {
                    await client.WriteAsync(FrameWriter.Write(id, 0, body, fromClient: false), token);
                    return true;
                }
            }
            finally
            {
                _gate.Release();
            }

            await Task.Delay(50, token);
        }

        return false;
    }
}
