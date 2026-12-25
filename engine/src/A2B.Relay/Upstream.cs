using A2B.Protocol;

namespace A2B.Relay;

/// <summary>
/// The game server side of one connection. Every client message is renumbered here, so the messages the bot
/// injects and the ones the client sends keep one consecutive counter.
/// </summary>
internal sealed class Upstream(Stream stream, int walkRequestId)
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private uint _counter;

    /// <summary>Nothing may be sent now (a Zia server's anti-bot question is open: the player answers it): the bot waits.</summary>
    public Func<bool> Held { get; init; } = () => false;

    /// <summary>This client draws every walk of its character, asked by it or not, and confirms the arrival by itself (the Zia client).</summary>
    public bool ClientConfirms { get; init; }

    /// <summary>Told of each message of the bot's own once it is sent (its id, the character it acts for): the journals' "SENT" lines.</summary>
    public Action<int, long>? Sent { get; init; }

    private DuoState? _duoState;

    /// <summary>Completed, then replaced, at each change of <see cref="_duo"/>: the bot waits on it for its character's moment.</summary>
    private TaskCompletionSource _duoChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private DuoState? _duo
    {
        get => Volatile.Read(ref _duoState);
        set
        {
            Volatile.Write(ref _duoState, value);
            Interlocked.Exchange(ref _duoChanged, new(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
        }
    }

    /// <summary>Companion mode as it stands, or null when the client plays one character the ordinary way.</summary>
    public DuoState? Duo => _duo;

    /// <summary>The server named the character that acts now, the context (map or fight) and the revision its messages must carry.</summary>
    public void SetDuo(DuoState state) => _duo = state;

    /// <summary>The character the player leads with in companion mode (the first one played), 0 before the server named it.</summary>
    public long MainCharacter { get; set; }

    /// <summary>The counter of changes of character of the last status message.</summary>
    public uint Turn { get; set; }

    /// <summary>The last status of companion mode the server sent, null before the first.</summary>
    public DuoStatus? Status { get; set; }

    /// <summary>
    /// Asks the server where companion mode stands, as the client does when its companion panel opens: never in an envelope. False while the
    /// client is between two bindings, when nothing may be sent.
    /// </summary>
    public async Task<bool> AskCompanionAsync(CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_duo is { } duo && duo is not { Ready: true, Context: DuoState.Map })
            {
                return false;
            }

            await WriteAsync(DuoState.Ask, ReadOnlyMemory<byte>.Empty, token);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Asks the server to play <paramref name="target"/> now, as a click on its portrait does: the request goes in the envelope of the character
    /// played. False when companion mode is not ready on the map.
    /// </summary>
    public async Task<bool> SwitchToAsync(long target, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (_duo is not { Ready: true, Context: DuoState.Map } duo || target == 0 || duo.Actor == target)
            {
                return false;
            }

            await WriteAsync(DuoState.FromClient, duo.Wrap(DuoState.Switch, duo.SwitchBody(target, Turn)), token);
            return true;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Whether a message of <paramref name="actor"/> would be taken now; always so outside companion mode.</summary>
    public bool CanAct(long actor, bool inFight) => !Held() && (_duo is not { } duo || duo.Allows(actor, inFight));

    /// <summary>Forwards a message the client sent.</summary>
    public async Task ForwardAsync(Frame frame, CancellationToken token)
    {
        await _gate.WaitAsync(token);
        try
        {
            if (frame.Id == DuoState.Request && _duo is null)
            {
                // From here the server answers with the first binding; nothing may be sent in between.
                _duo = new DuoState(DuoState.Map, 0, 0, false);
            }
            else if (frame.Id == DuoState.Accept && _duo is { } bound && DuoState.ReadBinding(frame.Body.Span) is { } accepted && accepted.Revision == bound.Revision)
            {
                _duo = bound with { Ready = true };
            }
            else if (frame.Id == walkRequestId)
            {
                // The client walks without the envelope: companion mode is over.
                _duo = null;
            }

            await WriteAsync(frame.Id, frame.Body, token);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Sends a message of the bot's own for <paramref name="actor"/>, in the companion envelope when that mode is on. Throws when it is not
    /// that character's moment, which ends the action under way: the server closes the connection on a message it does not expect.
    /// </summary>
    public async Task InjectAsync(int id, ReadOnlyMemory<byte> body, long actor, bool inFight, CancellationToken token)
    {
        // At the start of a turn the bot reads the turn before the client has taken the new binding (its acceptance goes through ForwardAsync):
        // the first action of the turn was refused (11 Dec, 12:30 and 12:31, message 917 and 7746), and the character lost its turn. Wait for
        // that acceptance, or any other change of binding; 5 s at most, when it is really not this character's moment.
        Task? deadline = null;
        while (true)
        {
            var changed = Volatile.Read(ref _duoChanged).Task;
            if (_duo is not { } pending || pending.Allows(actor, inFight) || await Task.WhenAny(changed, deadline ??= Task.Delay(5000, token)) == deadline)
            {
                break;
            }
        }

        await _gate.WaitAsync(token);
        try
        {
            if (_duo is not { } duo)
            {
                await WriteAsync(id, body, token);
                Sent?.Invoke(id, actor);
                return;
            }

            if (!duo.Allows(actor, inFight))
            {
                throw new InvalidOperationException($"companion mode: not the moment of character {actor}, message {id} not sent");
            }

            await WriteAsync(DuoState.FromClient, duo.Wrap(id, body.Span), token);
            Sent?.Invoke(id, actor);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task WriteAsync(int id, ReadOnlyMemory<byte> body, CancellationToken token)
    {
        await stream.WriteAsync(FrameWriter.Write(id, ++_counter, body.Span, fromClient: true), token);
    }
}
