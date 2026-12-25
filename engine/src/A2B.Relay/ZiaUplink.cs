using System.Buffers.Binary;
using System.Security.Cryptography;

namespace A2B.Relay;

/// <summary>
/// The way from the Zia client to its server. The client's bytes go on as they came; once the bot has slipped a message of its own in, the
/// counter each client message carries is raised by as much, so that the server sees one series without a gap.
/// What the bot may send is kept small: the few kinds listed here, never while the anti-bot question is open (the player answers it), and
/// never so fast that the server would take it for a flood (its limit is 39 messages at a time; A2B stops far below, the client's included).
/// </summary>
internal sealed class ZiaUplink(Stream server) : Stream
{
    /// <summary>
    /// 917, 8835, 5205: ask for a walk, confirm it, give it up; 7638, 1573: go to the next map, ask what is on it; 6682: attack a group;
    /// 1801, 2781: take a cell before the fight, be ready; 7746, 3533, 7169: cast, end the turn, leave the fight; 3905: use a resource;
    /// 8575: wear a piece of gear; 9703: spend the points of a level; 9464, 212: take a zaap (after clicking it), close its window;
    /// 9875, 1445: speak to an NPC and answer it (a dungeon's entry, as the player does it); 9357, 7612: the bank, as the client's own
    /// bank button opens it from anywhere (the chat command ".banque", and nothing else in the chat), then the piles moved into it.
    /// </summary>
    private static readonly HashSet<int> Allowed = [917, 8835, 5205, 7638, 1573, 6682, 1801, 2781, 7746, 3533, 7169, 3905, 8575, 9703, 9464, 212, 9875, 1445, 9357, 7612];
    private const int Chat = 9357;
    private const int TurnFinish = 3533;
    private const int MostAtOnce = 12;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Apart = TimeSpan.FromMilliseconds(250);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<byte> _raw = [];
    private readonly Queue<DateTime> _sent = [];
    private int _added;
    private uint _last;
    private bool _seen, _lost;
    private DateTime _own = DateTime.MinValue;

    // The frames whose game message is not complete yet: sent on together, once its counter can be set.
    private readonly List<(byte[] Frame, int DataAt, byte[]? Mask, int DataLength)> _held = [];
    private readonly List<byte> _data = [];

    /// <summary>The anti-bot question is open: nothing of the bot's is sent.</summary>
    public Func<bool> Stopped { get; init; } = () => false;

    /// <summary>The bot plays: the client, which takes its player for absent, must not end the turns by itself (as on Alea, FightBot.Withholds).</summary>
    public Func<bool> Plays { get; set; } = () => false;

    /// <summary>How many messages the server had more than the client sent.</summary>
    public int Added => _added;

    /// <summary>Sends on what the client sent.</summary>
    public async Task ForwardAsync(ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_lost)
            {
                await server.WriteAsync(bytes, token);
                await server.FlushAsync(token);
                return;
            }

            _raw.AddRange(bytes.Span);
            using var ready = new MemoryStream();
            try
            {
                Take(ready);
            }
            catch (FormatException e)
            {
                // Not framed as expected: from here the bytes go on untouched, and the bot sends nothing more.
                _lost = true;
                Console.WriteLine($"Zia: the client's messages can no longer be followed ({e.Message}): the bot will send nothing");
                foreach (var held in _held)
                {
                    ready.Write(held.Frame);
                }

                ready.Write(_raw.ToArray());
                _held.Clear();
                _raw.Clear();
            }

            if (ready.Length > 0)
            {
                await server.WriteAsync(ready.ToArray(), token);
                await server.FlushAsync(token);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Take(MemoryStream ready)
    {
        while (_raw.Count >= 2)
        {
            var code = _raw[0] & 15;
            var masked = (_raw[1] & 128) != 0;
            long length = _raw[1] & 127;
            var at = 2;
            var wide = length == 126 ? 2 : length == 127 ? 8 : 0;
            if (_raw.Count < at + wide + (masked ? 4 : 0))
            {
                return;
            }

            if (wide > 0)
            {
                length = 0;
                for (var i = 0; i < wide; i++)
                {
                    length = (length << 8) | _raw[at + i];
                }

                at += wide;
            }

            if (length is < 0 or > 16 << 20)
            {
                throw new FormatException("frame too long");
            }

            var mask = masked ? _raw.GetRange(at, 4).ToArray() : null;
            at += masked ? 4 : 0;
            if (_raw.Count < at + length)
            {
                return;
            }

            var frame = _raw.GetRange(0, at + (int)length).ToArray();
            _raw.RemoveRange(0, frame.Length);
            if (code is not (0 or 1 or 2))
            {
                // Ping, pong, close: at once, they may come in the middle of a message.
                ready.Write(frame);
                continue;
            }

            for (var i = 0; i < length; i++)
            {
                _data.Add((byte)(frame[at + i] ^ (mask is null ? 0 : mask[i & 3])));
            }

            _held.Add((frame, at, mask, (int)length));
            Renumber(ready);
            if (_held.Count > 0 && (frame[0] & 128) != 0)
            {
                // The client puts whole messages in each WebSocket message: anything else is never kept waiting.
                throw new FormatException("a message that does not end with its frame");
            }
        }
    }

    /// <summary>When the frames held end on a whole game message, sets the counters and lets them go.</summary>
    private void Renumber(MemoryStream ready)
    {
        var data = _data.ToArray();
        var counters = new List<int>();
        var p = 0;
        while (p < data.Length)
        {
            if (p + 6 > data.Length)
            {
                return;
            }

            var wide = data[p + 1] & 3;
            if (p + 6 + wide > data.Length)
            {
                return;
            }

            var length = 0;
            for (var i = 0; i < wide; i++)
            {
                length = (length << 8) | data[p + 6 + i];
            }

            if (p + 6 + wide + length > data.Length)
            {
                return;
            }

            counters.Add(p + 2);
            p += 6 + wide + length;
        }

        if (counters.Count == 1 && data.Length == 8 && BinaryPrimitives.ReadUInt16BigEndian(data) >> 2 == TurnFinish && data[7] != 0 && Plays())
        {
            // « isAfk »: left out, and the numbers that follow are lowered by one.
            _added--;
            _held.Clear();
            _data.Clear();
            return;
        }

        foreach (var at in counters)
        {
            var number = (uint)(BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(at)) + _added);
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(at), number);
            (_last, _seen) = (number, true);
            Count();
        }

        var from = 0;
        foreach (var (frame, dataAt, mask, length) in _held)
        {
            for (var i = 0; _added != 0 && i < length; i++)
            {
                frame[dataAt + i] = (byte)(data[from + i] ^ (mask is null ? 0 : mask[i & 3]));
            }

            from += length;
            ready.Write(frame);
        }

        _held.Clear();
        _data.Clear();
    }

    private void Count()
    {
        _sent.Enqueue(DateTime.UtcNow);
        while (_sent.Count > 0 && DateTime.UtcNow - _sent.Peek() > Window)
        {
            _sent.Dequeue();
        }
    }

    /// <summary>One game message of the bot's (as <see cref="Upstream"/> writes it; its counter is set here).</summary>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken token = default)
    {
        var id = BinaryPrimitives.ReadUInt16BigEndian(message.Span) >> 2;
        if (!Allowed.Contains(id) || (id == Chat && (message.Length > 24 || message.Span.IndexOf(".banque"u8) < 0)))
        {
            throw new InvalidOperationException($"message {id} is not one A2B may send on this server");
        }

        for (var limit = DateTime.UtcNow.AddSeconds(8); ; await Task.Delay(60, token))
        {
            await _gate.WaitAsync(token);
            try
            {
                if (Stopped())
                {
                    throw new InvalidOperationException("the anti-bot question is open: the player answers it, nothing is sent");
                }

                if (_lost || !_seen)
                {
                    throw new InvalidOperationException("the client's messages are not followed: nothing is sent");
                }

                while (_sent.Count > 0 && DateTime.UtcNow - _sent.Peek() > Window)
                {
                    _sent.Dequeue();
                }

                if (_held.Count == 0 && _sent.Count < MostAtOnce && DateTime.UtcNow - _own >= Apart)
                {
                    var game = message.ToArray();
                    BinaryPrimitives.WriteUInt32BigEndian(game.AsSpan(2), _last + 1);
                    await server.WriteAsync(Frame(game), token);
                    await server.FlushAsync(token);
                    (_last, _added, _own) = (_last + 1, _added + 1, DateTime.UtcNow);
                    Count();
                    return;
                }
            }
            finally
            {
                _gate.Release();
            }

            if (DateTime.UtcNow > limit)
            {
                throw new InvalidOperationException("too much is being sent at the moment: given up");
            }
        }
    }

    /// <summary>A binary WebSocket frame as a browser sends it, with its own mask.</summary>
    private static byte[] Frame(byte[] data)
    {
        if (data.Length > 60_000)
        {
            throw new InvalidOperationException("message too long");
        }

        var wide = data.Length > 125;
        var frame = new byte[(wide ? 8 : 6) + data.Length];
        frame[0] = 0x82;
        frame[1] = (byte)(0x80 | (wide ? 126 : data.Length));
        if (wide)
        {
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)data.Length);
        }

        var at = wide ? 8 : 6;
        var mask = frame.AsSpan(at - 4, 4);
        RandomNumberGenerator.Fill(mask);
        for (var i = 0; i < data.Length; i++)
        {
            frame[at + i] = (byte)(data[i] ^ mask[i & 3]);
        }

        return frame;
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override void Flush()
    {
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
