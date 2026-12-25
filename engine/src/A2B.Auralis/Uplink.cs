using System.Globalization;
using A2B.Protocol;
using Dofus.Game;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

namespace A2B.Auralis;

/// <summary>
/// The way from the Auralis client to its server. The client's bytes go on exactly as they came, never changed; a request of the bot's goes
/// between two whole messages of the client's, with the number -1 the client itself puts on nearly all its requests (the others are counted,
/// so no number of the client's is ever taken). The engine writes the older game's messages: each is turned into its Dofus 3 request here,
/// and what has no request below is refused.
/// </summary>
internal sealed class Uplink(Stream server, SchemaDecoder schemas, Frames? client) : Stream
{
    private const int MostAtOnce = 12;
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan Apart = TimeSpan.FromMilliseconds(250);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<DateTime> _sent = [];
    private DateTime _own = DateTime.MinValue;

    /// <summary>The character in the game; 0 before that, when the bot sends nothing.</summary>
    public long Character { get; set; }

    public async Task ForwardAsync(ReadOnlyMemory<byte> bytes, Action read, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            await server.WriteAsync(bytes, token);
            read();
            Count();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>The Dofus 3 request that says the same as the engine's message; null when there is none.</summary>
    internal static IMessage? Request(string name, IReadOnlyDictionary<string, object?> fields, long character)
    {
        long N(string key) => Convert.ToInt64(fields[key], CultureInfo.InvariantCulture);
        bool B(string key) => fields[key] is true;
        return name switch
        {
            "GameMapMovementRequestMessage" when fields["keyMovements"] is List<object?> { Count: > 1 } keys =>
                new MapMovementRequest { MapId = N("mapId"), KeyCells = { keys.Select(k => Convert.ToInt32(k, CultureInfo.InvariantCulture)) } },
            "GameMapMovementConfirmMessage" => new MapMovementConfirmRequest(),
            "GameMapMovementCancelMessage" => new MapMovementCancelRequest { CellId = (int)N("cellId") },
            "ChangeMapMessage" => new MapChangeRequest { MapId = checked((int)N("mapId")), AutoPilot = B("autopilot") },
            "MapInformationsRequestMessage" => new MapInformationRequest { MapId = checked((int)N("mapId")) },
            "GameRolePlayAttackMonsterRequestMessage" => new AttackMonsterRequest { MonsterGroupId = N("monsterGroupId") },
            "GameFightPlacementPositionRequestMessage" => new FightPlacementPositionRequest { EntityId = character, CellId = (int)N("cellId") },
            "GameFightReadyMessage" => new FightReadyRequest { IsReady = B("isReady") },
            "GameActionFightCastRequestMessage" => new GameActionFightCastRequest { SpellId = (int)N("spellId"), CellId = (int)N("cellId") },
            "GameFightTurnFinishMessage" => new FightTurnFinishRequest { IsAfk = false },
            "GameContextQuitMessage" => new ContextQuitRequest(),
            "NpcGenericActionRequestMessage" => new NpcGenericActionRequest { NpcActorId = checked((int)N("npcId")), NpcMapId = N("npcMapId"), NpcActionId = (int)N("npcActionId") },
            "NpcDialogReplyMessage" => new NpcDialogReplyRequest { ReplyId = checked((int)N("replyId")) },
            "LeaveDialogRequestMessage" => new DialogLeaveRequest(),
            "InteractiveUseRequestMessage" => new InteractiveUseRequest { ElementId = checked((int)N("elemId")), SkillInstanceUid = checked((int)N("skillInstanceUid")) },
            "TeleportRequestMessage" => new TeleportRequest { SourceType = (Teleporter)N("sourceType"), DestinationType = (Teleporter)N("destinationType"), MapId = N("mapId") },
            _ => null,
        };
    }

    internal static byte[] Framed(IMessage request)
    {
        using var whole = new MemoryStream();
        new GameMessage { GameRequest = new GameRequest { Uid = -1, Content = new Any { TypeUrl = Messages.Url(request.Descriptor), Value = request.ToByteString() } } }.WriteDelimitedTo(whole);
        return whole.ToArray();
    }

    /// <summary>One message of the engine's.</summary>
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> message, CancellationToken token = default)
    {
        var frame = FrameReader.Read(message, fromClient: true).Single();
        var name = schemas.NameOf(frame.Id);
        if (schemas.TryDecode(frame.Id, frame.Body.Span) is not { } fields || Request(name, fields, Character) is not { } request)
        {
            throw new InvalidOperationException($"{name} is not sent on Auralis");
        }

        var bytes = Framed(request);
        for (var limit = DateTime.UtcNow.AddSeconds(8); ; await Task.Delay(40, token))
        {
            await _gate.WaitAsync(token);
            try
            {
                if (client is null || client.Broken || Character == 0)
                {
                    throw new InvalidOperationException("the client's messages are not followed: nothing is sent");
                }

                Forget();
                if (client.Rest.Length == 0 && _sent.Count < MostAtOnce && DateTime.UtcNow - _own >= Apart)
                {
                    await server.WriteAsync(bytes, token);
                    _own = DateTime.UtcNow;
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

    private void Count()
    {
        _sent.Enqueue(DateTime.UtcNow);
        Forget();
    }

    private void Forget()
    {
        while (_sent.Count > 0 && DateTime.UtcNow - _sent.Peek() > Window)
        {
            _sent.Dequeue();
        }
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
