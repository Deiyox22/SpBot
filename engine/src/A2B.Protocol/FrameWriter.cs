namespace A2B.Protocol;

/// <summary>Builds the bytes of a message, the counterpart of <see cref="FrameReader"/>.</summary>
public static class FrameWriter
{
    /// <summary>Frames <paramref name="body"/> as message <paramref name="id"/>; a client message carries its <paramref name="instance"/> counter.</summary>
    public static byte[] Write(int id, uint instance, ReadOnlySpan<byte> body, bool fromClient)
    {
        var lengthBytes = body.Length == 0 ? 0 : body.Length < 0x100 ? 1 : body.Length < 0x10000 ? 2 : 3;
        using var frame = new MemoryStream();
        var header = (id << 2) | lengthBytes;
        frame.WriteByte((byte)(header >> 8));
        frame.WriteByte((byte)header);
        if (fromClient)
        {
            frame.WriteByte((byte)(instance >> 24));
            frame.WriteByte((byte)(instance >> 16));
            frame.WriteByte((byte)(instance >> 8));
            frame.WriteByte((byte)instance);
        }

        for (var i = lengthBytes - 1; i >= 0; i--)
        {
            frame.WriteByte((byte)(body.Length >> (8 * i)));
        }

        frame.Write(body);
        return frame.ToArray();
    }
}
