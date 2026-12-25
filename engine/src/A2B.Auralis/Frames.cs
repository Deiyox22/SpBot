namespace A2B.Auralis;

/// <summary>Cuts a stream into its frames: a varint length, then that many bytes. Broken for good once a length makes no sense.</summary>
internal sealed class Frames
{
    private const int Most = 8 << 20;
    private byte[] _data = new byte[16384];
    private int _start, _end;

    public bool Broken { get; private set; }

    /// <summary>What came and is no whole frame yet.</summary>
    public ReadOnlyMemory<byte> Rest => _data.AsMemory(_start, _end - _start);

    public void Add(ReadOnlySpan<byte> bytes)
    {
        if (_start > 0)
        {
            _data.AsSpan(_start, _end - _start).CopyTo(_data);
            (_start, _end) = (0, _end - _start);
        }

        if (_end + bytes.Length > _data.Length)
        {
            Array.Resize(ref _data, Math.Max(_data.Length * 2, _end + bytes.Length));
        }

        bytes.CopyTo(_data.AsSpan(_end));
        _end += bytes.Length;
    }

    /// <summary>The next whole frame: as it came (with its length), and its content. Valid until the next Add.</summary>
    public bool Next(out ReadOnlyMemory<byte> whole, out ReadOnlyMemory<byte> content)
    {
        whole = content = default;
        var length = 0;
        for (var i = 0; !Broken && _start + i < _end; i++)
        {
            var b = _data[_start + i];
            length |= (b & 0x7F) << (7 * i);
            if (b < 0x80)
            {
                if (length is < 0 or > Most)
                {
                    break;
                }

                if (_end - _start - i - 1 < length)
                {
                    return false;
                }

                whole = _data.AsMemory(_start, i + 1 + length);
                content = whole[(i + 1)..];
                _start += whole.Length;
                return true;
            }

            if (i == 3)
            {
                break;
            }
        }

        Broken |= _end > _start && (length > Most || _end - _start >= 4);
        return false;
    }
}
