namespace A2B.Protocol;

/// <summary>One framed message: its id, the client's instance counter (client to server only) and its body.</summary>
public readonly record struct Frame(int Id, uint Instance, ReadOnlyMemory<byte> Body);

/// <summary>
/// Splits a reassembled TCP byte stream into messages. The header is 16 bits: the id on 14 bits and the
/// width of the length field (0 to 3 bytes) on 2 bits. Client messages carry a 4-byte counter after the header.
/// </summary>
public static class FrameReader
{
    /// <summary>Reads every complete message of <paramref name="stream"/>; a cut-off tail is ignored.</summary>
    public static IReadOnlyList<Frame> Read(ReadOnlyMemory<byte> stream, bool fromClient) => Read(stream, fromClient, out _);

    /// <summary>Reads every complete message of <paramref name="stream"/> and reports how many bytes they took.</summary>
    public static IReadOnlyList<Frame> Read(ReadOnlyMemory<byte> stream, bool fromClient, out int consumed)
    {
        consumed = 0;
        var frames = new List<Frame>();
        var p = 0;
        var span = stream.Span;
        while (p + 2 <= span.Length)
        {
            var header = (span[p] << 8) | span[p + 1];
            var id = header >> 2;
            var lengthBytes = header & 3;
            var q = p + 2;
            uint instance = 0;
            if (fromClient)
            {
                if (q + 4 > span.Length)
                {
                    break;
                }

                instance = (uint)((span[q] << 24) | (span[q + 1] << 16) | (span[q + 2] << 8) | span[q + 3]);
                q += 4;
            }

            if (q + lengthBytes > span.Length)
            {
                break;
            }

            var length = 0;
            for (var i = 0; i < lengthBytes; i++)
            {
                length = (length << 8) | span[q + i];
            }

            q += lengthBytes;
            if (q + length > span.Length)
            {
                break;
            }

            frames.Add(new Frame(id, instance, stream.Slice(q, length)));
            p = q + length;
            consumed = p;
        }

        return frames;
    }
}
