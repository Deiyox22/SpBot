using System.Buffers.Binary;

namespace A2B.Relay;

/// <summary>
/// Companion ("duo") mode: the client plays two characters over one connection. Each message of a character travels in an envelope:
/// context (1 map, 2 fight), the character's id, the id of the fighter that acts for it, the revision, then the message's id, length and body (all big-endian).
/// The two ids are the same, except while the character plays a creature: the client then names the creature second, and the server closes the
/// connection on any other id (18 Dec, Dramak's Pantin).
/// </summary>
internal sealed record DuoState(byte Context, long Actor, uint Revision, bool Ready)
{
    /// <summary>The fighter that acts for <see cref="Actor"/>: the creature it plays, 0 for itself.</summary>
    public long Fighter { get; init; }

    public const byte Map = 1;
    public const byte Fight = 2;

    /// <summary>Asks where companion mode stands (empty); the server answers with the status, then the roster (12201).</summary>
    public const int Ask = 12200;

    /// <summary>Takes a character as companion (its id, the status revision), or sends the companion away (the revision).</summary>
    public const int AttachPartner = 12202;
    public const int DetachPartner = 12203;

    public const int Switch = 12204;
    public const int Status = 12205;
    public const int Request = 12206;
    public const int Begin = 12207;
    public const int Accept = 12209;
    public const int Active = 12210;
    public const int FromClient = 12211;
    public const int FromServer = 12212;

    private const int BindingLength = 21;
    private const int HeaderLength = 27;

    public bool Allows(long actor, bool inFight) => Ready && actor != 0 && Actor == actor && Context == (inFight ? Fight : Map);

    public byte[] Wrap(int id, ReadOnlySpan<byte> body)
    {
        var bytes = new byte[HeaderLength + body.Length];
        bytes[0] = Context;
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(1), Actor);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(9), Fighter == 0 ? Actor : Fighter);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(17), Revision);
        BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(21), (ushort)id);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(23), body.Length);
        body.CopyTo(bytes.AsSpan(HeaderLength));
        return bytes;
    }

    /// <summary>Opens an envelope; null when it is not shaped as one.</summary>
    public static (long Actor, int Id, ReadOnlyMemory<byte> Body)? Unwrap(ReadOnlyMemory<byte> envelope)
    {
        var bytes = envelope.Span;
        if (bytes.Length < HeaderLength || BinaryPrimitives.ReadInt32BigEndian(bytes[23..]) != bytes.Length - HeaderLength)
        {
            return null;
        }

        return (BinaryPrimitives.ReadInt64BigEndian(bytes[1..]), BinaryPrimitives.ReadUInt16BigEndian(bytes[21..]), envelope[HeaderLength..]);
    }

    /// <summary>A binding to the map (12207, accepted by the client with 12209).</summary>
    public static DuoState? ReadBinding(ReadOnlySpan<byte> bytes) =>
        bytes.Length != BindingLength ? null : new DuoState(bytes[0], BinaryPrimitives.ReadInt64BigEndian(bytes[9..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[17..]), false);

    /// <summary>The character that acts in the fight (12210): shown, acting (0 for none), revision, a flag.</summary>
    public static DuoState? ReadActive(ReadOnlySpan<byte> bytes) =>
        bytes.Length != BindingLength ? null : new DuoState(Fight, BinaryPrimitives.ReadInt64BigEndian(bytes[8..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]), true)
        {
            Fighter = BinaryPrimitives.ReadInt64BigEndian(bytes),
        };

    /// <summary>The companion's id in the status message (12205), 0 for none; null when the message is not shaped as expected.</summary>
    public static long? ReadCompanion(ReadOnlySpan<byte> bytes) => bytes.Length != 38 ? null : BinaryPrimitives.ReadInt64BigEndian(bytes[19..]);

    /// <summary>
    /// The status message (12205): the character played now, the other one (0 for none) and a counter the server raises at each change of
    /// character, which a request to change (12204) repeats.
    /// </summary>
    public static (long Played, long Other, uint Turn)? ReadStatus(ReadOnlySpan<byte> bytes) =>
        bytes.Length != 38 ? null : (BinaryPrimitives.ReadInt64BigEndian(bytes[11..]), BinaryPrimitives.ReadInt64BigEndian(bytes[19..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[27..]));

    /// <summary>The whole status message (12205); null when it is not shaped as expected.</summary>
    public static DuoStatus? ReadFullStatus(ReadOnlySpan<byte> bytes) => bytes.Length != 38 ? null : new DuoStatus(
        bytes[0] != 0, bytes[1] != 0, bytes[2] != 0, BinaryPrimitives.ReadInt64BigEndian(bytes[11..]), BinaryPrimitives.ReadInt64BigEndian(bytes[19..]),
        BinaryPrimitives.ReadUInt32BigEndian(bytes[27..]), BinaryPrimitives.ReadUInt32BigEndian(bytes[31..]), bytes[35] != 0, bytes[36]);

    /// <summary>The request the client sends when the player clicks the other character's portrait: that character, the counter, the revision.</summary>
    public byte[] SwitchBody(long target, uint turn)
    {
        var body = new byte[16];
        BinaryPrimitives.WriteInt64BigEndian(body, target);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8), turn);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), Revision);
        return body;
    }
}

/// <summary>Where companion mode stands, as the server last said: who is played, who comes along (0: nobody), what is allowed, and why not.</summary>
internal sealed record DuoStatus(bool Supported, bool Enabled, bool Vip, long Played, long Other, uint Revision, uint Permissions, bool Scoped, int Reason)
{
    public const uint Recruit = 1;
    public const uint Dismiss = 4;
}
