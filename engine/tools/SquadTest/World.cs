using System.Buffers.Binary;
using System.Globalization;
using A2B.Protocol;
using A2B.Relay;

/// <summary>One made-up connection: the bot of a character, and what it sends, read back with the client's schema.</summary>
internal sealed class Hero : Stream
{
    private readonly SchemaDecoder _schemas;
    private readonly MemoryStream _sent = new();

    public Hero(SchemaDecoder schemas, MapStore maps, string data, string tag, long id, string name, SpellBook? book = null, Upstream? shared = null, BotHub.Slot? leader = null, bool zia = false)
    {
        _schemas = schemas;
        (Id, Name) = (id, name);
        Slot = BotHub.Open(tag);
        Up = shared ?? new Upstream(this, schemas.IdOf("GameMapMovementRequestMessage")) { ClientConfirms = zia };
        Bot = new FightBot(schemas, Up, maps, book, Path.Combine(data, "learned.json"), Note, 1, Slot, leader is null ? 0 : id, leader);
    }

    public long Id { get; }

    public string Name { get; }

    public BotHub.Slot Slot { get; }

    public FightBot Bot { get; }

    public Upstream Up { get; }

    /// <summary>In companion mode: whose bot a message in an envelope came from.</summary>
    public Func<long, Hero>? Whose { get; set; }

    public List<string> Lines { get; } = [];

    /// <summary>In companion mode: the two ids written on each envelope sent, the character's then the acting fighter's.</summary>
    public List<(string Name, long Character, long Fighter)> Envelopes { get; } = [];

    /// <summary>What the server answers to a message of this character.</summary>
    public Action<Hero, string, IReadOnlyDictionary<string, object?>>? Server { get; set; }

    public List<(DateTime At, string Name, IReadOnlyDictionary<string, object?> Fields)> Sent { get; } = [];

    private void Note(string text)
    {
        lock (Lines)
        {
            Lines.Add($"{DateTime.Now:HH:mm:ss.fff} [{Name}] {text}");
        }
    }

    public int Count(string name)
    {
        lock (Sent)
        {
            return Sent.Count(s => s.Name == name);
        }
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        foreach (var frame in FrameReader.Read(buffer.ToArray(), fromClient: true))
        {
            var inner = frame.Id == DuoState.FromClient ? DuoState.Unwrap(frame.Body) : null;
            if (inner is { } opened)
            {
                lock (Envelopes)
                {
                    Envelopes.Add((_schemas.MessageName(opened.Id) ?? "?", BinaryPrimitives.ReadInt64BigEndian(frame.Body.Span[1..]), BinaryPrimitives.ReadInt64BigEndian(frame.Body.Span[9..])));
                }
            }

            if (inner is { } wrapped && Whose?.Invoke(wrapped.Actor) is { } other && other != this)
            {
                other.Takes(wrapped.Id, wrapped.Body);
                continue;
            }

            Takes(inner?.Id ?? frame.Id, inner?.Body ?? frame.Body);
        }
    }

    private void Takes(int id, ReadOnlyMemory<byte> body)
    {
        {
            var name = _schemas.MessageName(id) ?? "?" + id;
            var fields = _schemas.TryDecode(id, body.Span) ?? new Dictionary<string, object?> { ["undecoded"] = true };
            lock (Sent)
            {
                Sent.Add((DateTime.UtcNow, name, fields));
            }

            Note("SENT " + name + " " + SchemaDecoder.Format(fields));
            Server?.Invoke(this, name, fields);
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        Write(buffer.Span);
        return ValueTask.CompletedTask;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public void Gets(string name, params (string Key, object? Value)[] fields) => Bot.OnServer(name, fields.ToDictionary(f => f.Key, f => f.Value));

    public void Login() => Gets("CharacterSelectedSuccessMessage", ("infos", Obj(("id", Id), ("name", Name), ("level", 200L), ("breed", 9L), ("sex", false))));

    public void Arrives(long map, int cell, params (long Id, int Cell)[] groups)
    {
        Gets("CurrentMapMessage", ("mapId", map));
        var actors = new List<object?> { Actor("GameRolePlayCharacterInformations", Id, cell) };
        actors.AddRange(groups.Select(g => (object?)Actor("GameRolePlayGroupMonsterInformations", g.Id, g.Cell)));
        Gets("MapComplementaryInformationsDataMessage", ("mapId", map), ("actors", actors), ("interactiveElements", new List<object?>()), ("obstacles", new List<object?>()), ("statedElements", new List<object?>()));
    }

    public static Dictionary<string, object?> Obj(params (string Key, object? Value)[] fields) => fields.ToDictionary(f => f.Key, f => f.Value);

    private static Dictionary<string, object?> Actor(string type, long id, int cell) =>
        Obj(("$type", type), ("contextualId", id), ("disposition", Obj(("cellId", (long)cell), ("direction", 1L))));

    public override void Flush()
    {
    }

    public override bool CanRead => false;

    public override bool CanSeek => false;

    public override bool CanWrite => true;

    public override long Length => _sent.Length;

    public override long Position { get; set; }

    public override int Read(byte[] buffer, int offset, int count) => 0;

    public override long Seek(long offset, SeekOrigin origin) => 0;

    public override void SetLength(long value)
    {
    }

    public override string ToString() => Name + " " + Id.ToString(CultureInfo.InvariantCulture);
}
