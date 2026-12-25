namespace A2B.Relay;

/// <summary>
/// Hands the messages of one connection to the bot of the character they concern: the main character's, and the companion's, which
/// lives as long as the companion does.
/// </summary>
internal sealed class DuoLink(Upstream upstream, FightBot main, Func<long, (FightBot Bot, Action Stop)> startCompanion)
{
    private static readonly Dictionary<string, object?> None = [];

    private volatile FightBot? _companion;
    private Action? _stopCompanion;
    private long _companionId;
    private bool _fighting;
    private IReadOnlyDictionary<string, object?>? _map;

    /// <summary>A companion mode message of the server's, other than an envelope.</summary>
    public void OnControl(int id, ReadOnlySpan<byte> body)
    {
        switch (id)
        {
            case DuoState.Status when DuoState.ReadStatus(body) is { } status:
                upstream.Turn = status.Turn;
                upstream.Status = DuoState.ReadFullStatus(body);
                SetCompanion(CompanionOf(status.Played, status.Other));
                main.OnServer("duo:status", None);
                break;
            case DuoState.Begin when DuoState.ReadBinding(body) is { } binding:
                _fighting = false;
                upstream.SetDuo(binding);
                if (binding.Context == DuoState.Map)
                {
                    Both("duo:map", None);
                }

                break;
            case DuoState.Active when DuoState.ReadActive(body) is { } active:
                upstream.SetDuo(active);
                BeginFight();
                Both("duo:active", None);
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// The companion stays the same character when the player clicks its portrait (the status then names it as the one played): the main
    /// character is the one played when the companion first came.
    /// </summary>
    private long CompanionOf(long played, long other)
    {
        if (other == 0)
        {
            upstream.MainCharacter = 0;
            return 0;
        }

        if (upstream.MainCharacter != played && upstream.MainCharacter != other)
        {
            upstream.MainCharacter = played;
        }

        return upstream.MainCharacter == played ? other : played;
    }

    /// <summary>A message of the server's that the schema cannot read, given whole to the bot of the character it concerns.</summary>
    public void OnRaw(string name, ReadOnlyMemory<byte> body, long? actor)
    {
        var fields = new Dictionary<string, object?> { ["raw"] = body.ToArray() };
        var id = actor ?? upstream.Duo?.Actor ?? 0;
        (id != 0 && id == _companionId ? _companion : main)?.OnServer(name, fields);
    }

    /// <summary>The client accepted a binding: the main character may act on the map again.</summary>
    public void OnAccepted() => main.OnServer("duo:bound", None);

    /// <summary>A message of the server's, with the character its envelope names (null when it came without one).</summary>
    public void OnServer(string name, IReadOnlyDictionary<string, object?> fields, long? actor)
    {
        if (name == "CurrentMapMessage")
        {
            _map = fields;
            Both(name, fields);
            return;
        }

        if (upstream.Duo is not { } duo)
        {
            main.OnServer(name, fields);
            return;
        }

        if (name == "GameFightStartingMessage")
        {
            // It comes after the fighters were shown: the fight already began for the bots (BeginFight), only the boss is news.
            BeginFight();
            Both("duo:fight", fields);
            return;
        }

        if (actor is { } id)
        {
            (id == _companionId ? _companion : main)?.OnServer(name, fields);
            return;
        }

        if (name == "GameFightJoinMessage")
        {
            BeginFight();
        }

        if (name == "GameMapNoMovementMessage")
        {
            // It does not say whose walk was refused: the acting character's.
            (duo.Actor == _companionId && _companion is { } walker ? walker : main).OnServer(name, fields);
            return;
        }

        main.OnServer(name, fields);
        if (name.StartsWith("GameFight", StringComparison.Ordinal) || name.StartsWith("GameAction", StringComparison.Ordinal) || name.StartsWith("Challenge", StringComparison.Ordinal) || name.StartsWith("Sequence", StringComparison.Ordinal)
            || name is "GameEntitiesDispositionMessage" or "GameMapMovementMessage" or "RefreshCharacterStatsMessage" or "UpdateSpellModifierMessage")
        {
            _companion?.OnServer(name, fields);
        }
    }

    /// <summary>A message of the client's, with the character its envelope names (null when it came without one).</summary>
    public void OnClient(string name, ReadOnlyMemory<byte> body, long? actor) =>
        (actor is { } id && id == _companionId ? _companion : main)?.OnClient(name, body);

    public void Close() => SetCompanion(0);

    private void BeginFight()
    {
        if (!_fighting)
        {
            _fighting = true;
            Both("GameFightStartingMessage", new Dictionary<string, object?> { ["containsBoss"] = false });
        }
    }

    private void Both(string name, IReadOnlyDictionary<string, object?> fields)
    {
        main.OnServer(name, fields);
        _companion?.OnServer(name, fields);
    }

    private void SetCompanion(long id)
    {
        if (id == _companionId)
        {
            return;
        }

        _stopCompanion?.Invoke();
        _stopCompanion = null;
        _companion = null;
        _companionId = id;
        if (id == 0)
        {
            return;
        }

        var (bot, stop) = startCompanion(id);
        _stopCompanion = stop;
        if (_map is not null)
        {
            bot.OnServer("CurrentMapMessage", _map);
        }

        _companion = bot;
    }
}
