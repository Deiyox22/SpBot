using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace A2B.Protocol;

/// <summary>Writes the protocol's primitives, the counterpart of <see cref="ByteCursor"/>.</summary>
public static class ByteWriter
{
    /// <summary>Writes <paramref name="value"/> as primitive <paramref name="type"/> (a null value is zero).</summary>
    public static void Write(Stream to, string? type, object? value)
    {
        var number = value is null or string ? 0d : Convert.ToDouble(value, CultureInfo.InvariantCulture);
        var integer = value is null or string ? 0L : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        Span<byte> buffer = stackalloc byte[8];
        switch (type)
        {
            case "Byte" or "UnsignedByte":
                to.WriteByte((byte)integer);
                break;
            case "Boolean":
                to.WriteByte((byte)(value is true || (value is not null and not bool && integer != 0) ? 1 : 0));
                break;
            case "Short" or "UnsignedShort":
                BinaryPrimitives.WriteInt16BigEndian(buffer, (short)integer);
                to.Write(buffer[..2]);
                break;
            case "Int" or "UnsignedInt":
                BinaryPrimitives.WriteInt32BigEndian(buffer, (int)integer);
                to.Write(buffer[..4]);
                break;
            case "Double":
                BinaryPrimitives.WriteInt64BigEndian(buffer, BitConverter.DoubleToInt64Bits(number));
                to.Write(buffer);
                break;
            case "Float":
                BinaryPrimitives.WriteInt32BigEndian(buffer, BitConverter.SingleToInt32Bits((float)number));
                to.Write(buffer[..4]);
                break;
            case "UTF":
                var bytes = Encoding.UTF8.GetBytes(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
                BinaryPrimitives.WriteUInt16BigEndian(buffer, (ushort)bytes.Length);
                to.Write(buffer[..2]);
                to.Write(bytes);
                break;
            case "VarInt" or "VarUhInt" or "VarShort" or "VarUhShort" or "VarLong" or "VarUhLong":
                var v = (ulong)integer;
                while (v >= 0x80)
                {
                    to.WriteByte((byte)((v & 0x7f) | 0x80));
                    v >>= 7;
                }

                to.WriteByte((byte)v);
                break;
            default:
                throw new NotSupportedException(type);
        }
    }
}
