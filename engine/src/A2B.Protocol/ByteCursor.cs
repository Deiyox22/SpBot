using System.Text;

namespace A2B.Protocol;

/// <summary>A position in a message body, reading the protocol's primitives.</summary>
public ref struct ByteCursor(ReadOnlySpan<byte> data)
{
    private readonly ReadOnlySpan<byte> _data = data;
    private int _p;

    /// <summary>How many bytes have been read.</summary>
    public readonly int Position => _p;

    /// <summary>Whether every byte has been read.</summary>
    public readonly bool AtEnd => _p == _data.Length;

    /// <summary>Reads a value of primitive type <paramref name="type"/> (the client's read method name without "read").</summary>
    public object Read(string? type)
    {
        switch (type)
        {
            case "Byte": return (sbyte)Take(1)[0];
            case "UnsignedByte": return Take(1)[0];
            case "Boolean": return Take(1)[0] != 0;
            case "Short": return (short)Be(2);
            case "UnsignedShort": return (ushort)Be(2);
            case "Int": return (int)Be(4);
            case "UnsignedInt": return (uint)Be(4);
            case "Double": return BitConverter.Int64BitsToDouble((long)Be(8));
            case "Float": return BitConverter.Int32BitsToSingle((int)Be(4));
            case "UTF":
                var length = (int)Be(2);
                var s = Encoding.UTF8.GetString(Take(length));

                // Long strings are tickets or tokens: never echo them.
                return s.Length > 20 ? $"<{s.Length} chars>" : s;
            case "Long": return (long)Be(8);
            case "UnsignedLong": return Be(8);
            case "IntUTF":
                // Alea's long texts (often JSON): the length on 4 bytes.
                var size = (int)Be(4);
                var text = Encoding.UTF8.GetString(Take(size));
                return text.Length > 20 ? $"<{text.Length} chars>" : text;
            case "VarInt" or "VarUhInt" or "VarShort" or "VarUhShort" or "VarLong" or "VarUhLong":
                return Var();
            default: throw new NotSupportedException(type);
        }
    }

    /// <summary>Reads one unsigned byte.</summary>
    public int ReadByte() => Take(1)[0];

    private ReadOnlySpan<byte> Take(int n)
    {
        if (n < 0 || _p + n > _data.Length)
        {
            throw new ArgumentOutOfRangeException(nameof(n));
        }

        var slice = _data.Slice(_p, n);
        _p += n;
        return slice;
    }

    private ulong Be(int n)
    {
        ulong v = 0;
        foreach (var b in Take(n))
        {
            v = (v << 8) | b;
        }

        return v;
    }

    private long Var()
    {
        long v = 0;
        for (var shift = 0; shift < 70; shift += 7)
        {
            var b = Take(1)[0];
            v |= (long)(b & 0x7f) << shift;
            if ((b & 0x80) == 0)
            {
                return v;
            }
        }

        throw new FormatException("varint too long");
    }
}
