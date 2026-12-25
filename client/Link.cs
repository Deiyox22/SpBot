using A2B.Protocol;
using A2B.Relay;

namespace SpBot.Client;

/// <summary>The made-up connection between the bot and the test world: what the bot sends is read here and handed to the world.</summary>
internal sealed class Link : Stream
{
    private readonly SchemaDecoder _schemas;

    public Link(SchemaDecoder schemas, MapStore maps, string data, long id, Link? leader = null)
    {
        _schemas = schemas;
        Slot = BotHub.Open(leader is null ? "essai" : "essai-duo");
        Slot.IsCompanion = leader is not null;
        if (int.TryParse(Environment.GetEnvironmentVariable("SPBOT_ESSAI_SOIN"), out var heal))
        {
            Slot.Settings.HealLife = heal;
        }

        // SPBOT_ESSAI_STYLE=risk,finish,support,range[,first kind[,last kind[,spell kept for last]]]: the player's style of fight, to compare.
        if (Environment.GetEnvironmentVariable("SPBOT_ESSAI_STYLE")?.Split(',').Select(int.Parse).ToArray() is { Length: >= 4 } style)
        {
            var set = Slot.Settings;
            (set.FightRisk, set.FightFinish, set.FightSupport, set.FightRange) = (style[0], style[1], style[2], style[3]);
            set.FightFirst = style.Length > 4 && style[4] > 0 ? [style[4]] : [];
            set.FightLast = style.Length > 5 && style[5] > 0 ? [style[5]] : [];
            if (style.Length > 6 && style[6] > 0)
            {
                Slot.SpellRules[style[6]] = new BotHub.SpellRule(true, 0, 0, -1);
            }
        }

        Bot = new FightBot(schemas, new Upstream(this, schemas.IdOf("GameMapMovementRequestMessage")), maps, SpellBook.Load(Path.Combine(data, "alea-spells.json")), Path.Combine(data, "learned.json"), Note, int.MaxValue, Slot, leader is null ? 0 : id, leader?.Slot);
        Id = id;
    }

    public long Id { get; }

    public BotHub.Slot Slot { get; }

    public FightBot Bot { get; }

    public Action<string, IReadOnlyDictionary<string, object?>>? Said { get; set; }

    public Queue<string> Lines { get; } = new();

    private void Note(string text)
    {
        lock (Lines)
        {
            Lines.Enqueue($"{DateTime.Now:HH:mm:ss.fff} {text}");
            while (Lines.Count > 3000)
            {
                Lines.Dequeue();
            }
        }
    }

    public string[] Journal()
    {
        lock (Lines)
        {
            return [.. Lines];
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        foreach (var frame in FrameReader.Read(buffer.ToArray(), fromClient: true))
        {
            var name = _schemas.MessageName(frame.Id) ?? "?" + frame.Id;
            Said?.Invoke(name, _schemas.TryDecode(frame.Id, frame.Body.Span) ?? new Dictionary<string, object?>());
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public static Dictionary<string, object?> Obj(params (string Key, object? Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value);

    public void Tell(string name, params (string Key, object? Value)[] fields) => Bot.OnServer(name, Obj(fields));

    public override void Flush()
    {
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => 0;

    public override long Position { get; set; }

    public override int Read(byte[] buffer, int offset, int count) => 0;

    public override long Seek(long offset, SeekOrigin origin) => 0;

    public override void SetLength(long value)
    {
    }
}
