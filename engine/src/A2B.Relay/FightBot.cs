using System.Globalization;
using System.Threading.Channels;
using A2B.Protocol;

namespace A2B.Relay;

/// <summary>
/// Plays dungeon fights: it places the character, readies, casts "Capture d'âmes" (spell 413) on its own cell at the
/// start of the boss fight, then kills the monsters with the two arrows it was seen using, and ends each turn.
/// </summary>
internal sealed partial class FightBot(SchemaDecoder schemas, Upstream upstream, MapStore maps, SpellBook? book, string knowledgePath, Action<string> log, int maxRuns, BotHub.Slot slot, long companionId = 0, BotHub.Slot? leader = null)
{
    private readonly Dictionary<long, HashSet<int>> _good = [];
    private const int CaptureSpell = 413;
    // Spell 32445 (4 AP, once per turn) needs a target 4 to 7 cells away; 32450 (4 AP, once per turn) 1 to 6 (game data).
    private const int IdealDistance = 5;
    private const int MinRangedDistance = 4;
    private const int SafePlacement = 6;
    private readonly HashSet<int> _castThisTurn = [];
    private static readonly int[] KillSpells = [32445, 32450];

    private readonly Channel<(string Name, IReadOnlyDictionary<string, object?> Fields)> _events = Channel.CreateUnbounded<(string, IReadOnlyDictionary<string, object?>)>();
    private readonly Dictionary<long, int> _monsters = [];
    private long _me = companionId;

    // The other characters of the fight: they block the way and the sight, and area spells spare them.
    private readonly Dictionary<long, int> _allies = [];

    /// <summary>Whether this bot plays the companion: it only fights, the main character leads on the map.</summary>
    private bool IsCompanion => leader is not null;

    private bool Paused => (slot.Settings.Paused && !FinishesFight) || leader?.Settings.Paused == true || slot.Yielding;

    private int _myCell = -1;
    private int[] _positions = [];
    private bool _inFight;
    private bool _boss;
    private bool _contextReady;
    private bool _placed;
    private bool _captured;
    private readonly Dictionary<long, int> _groups = [];
    private byte[]? _lastEntry;
    private bool _dungeonDone;
    private long _attacked;
    private long _mapId;
    private bool _mapReady;
    private string _lastState = string.Empty;
    private readonly Dictionary<long, HashSet<int>> _obstacles = [];
    private int _runs = 1;
    private CancellationToken _token;

    /// <summary>
    /// Feeds a message the server sent. The Puits des Songes (and other breach maps) is described by MapComplementaryInformationsBreachMessage,
    /// the same map message with a floor and rooms added: taken as the usual one, or the map is never "ready" there (14 Dec: the bot waited at
    /// the Puits for ever).
    /// </summary>
    public void OnServer(string name, IReadOnlyDictionary<string, object?> fields) =>
        _events.Writer.TryWrite((name == "MapComplementaryInformationsBreachMessage" ? "MapComplementaryInformationsDataMessage" : name, fields));

    /// <summary>
    /// Whether a message the client sent must not reach the server: its automatic turn end (flagged AFK) while the bot plays the fight.
    /// D3B withholds it the same way: the client's inactivity popup makes it pass the turns by itself.
    /// </summary>
    public bool Withholds(string name, IReadOnlyDictionary<string, object?>? fields) =>
        name == "GameFightTurnFinishMessage" && fields is not null && fields.TryGetValue("isAfk", out var afk) && afk is true && _inFight && !Paused;

    /// <summary>Feeds a message the client sent.</summary>
    public void OnClient(string name, ReadOnlyMemory<byte> body) =>
        _events.Writer.TryWrite(("client:" + name, new Dictionary<string, object?> { ["body"] = body.ToArray() }));

    /// <summary>Runs until the connection ends.</summary>
    public async Task RunAsync(CancellationToken token)
    {
        _token = token;
        LoadKnowledge();
        LoadGround();
        slot.Wake = Wake;
        slot.Restarted += Restarted;
        if (leader is not null)
        {
            leader.Restarted += Restarted;
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                // A watchdog: when nothing arrives for a while the bot looks at the map again, so it never waits on an event that already passed
                // (a pause lifted after the monsters appeared, a failed attempt, a walk that ended too early).
                (string Name, IReadOnlyDictionary<string, object?> Fields) received;
                using (var wait = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    wait.CancelAfter(TimeSpan.FromSeconds(6));
                    try
                    {
                        received = await _events.Reader.ReadAsync(wait.Token);
                    }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        received = ("tick", new Dictionary<string, object?>());
                    }
                }

                var (name, fields) = received;
                try
                {
                    await HandleAsync(name, fields);

                    // Whatever the event was (even none for 6 s): a placement or a turn read while the bot was waiting for something else.
                    while (await FightAsync())
                    {
                    }
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    log($"error while handling {name}: {e.Message}");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ChannelClosedException)
        {
        }
        finally
        {
            slot.Restarted -= Restarted;
            if (leader is not null)
            {
                leader.Restarted -= Restarted;
            }
        }
    }

    private bool _duoSeen;
    private DateTime _lastSent = DateTime.UtcNow;
    private DateTime _lookedAt = DateTime.UtcNow;
    private DateTime _lastClientAt = DateTime.UtcNow;

    /// <summary>
    /// Right after the player's client connects it is still loading (lists, drafts…) and the server refuses every walk; the bot waits until
    /// the client has been quiet for a moment (its steady heartbeat does not count).
    /// </summary>
    private async Task WaitClientQuietAsync()
    {
        for (var i = 0; i < 50 && DateTime.UtcNow - _lastClientAt < TimeSpan.FromSeconds(upstream.Duo is null ? 1.0 : 0.5); i++)
        {
            await Task.Delay(120, _token);
        }
    }

    private async Task HandleAsync(string name, IReadOnlyDictionary<string, object?> fields)
    {
        FollowLeaderPause();
        if (upstream.Duo is not null != _duoSeen)
        {
            _duoSeen = !_duoSeen;
            log(_duoSeen ? "companion mode on" : "companion mode off");
        }

        CheckRequests();
        if (name == "restart")
        {
            NoteRestart();
        }

        await OrderAsync();
        await LeaveOnRequestAsync();
        await NewHandAsync(name, fields);
        if (await SquadLookAsync(name))
        {
            return;
        }

        if (name is "tick" or "restart")
        {
            if (name == "tick")
            {
                await SayStillAsync();
            }

            _lookedAt = DateTime.UtcNow;
            await WearSetAsync();
            if (await CompanionAsync())
            {
                return;
            }

            if (!IsCompanion && upstream.CanAct(_me, _inFight) && !Paused && !_inFight && _mapReady && _myCell >= 0 && (!slot.Settings.Mule || MuleActs) && Environment.GetEnvironmentVariable("A2B_OBSERVE") != "1" && (name == "restart" || DateTime.UtcNow - _lastSent > TimeSpan.FromSeconds(8)))
            {
                // In the Songes the Puits has no monsters and changes no map: only this brings the bot back when it waits there.
                log(name == "restart" ? "started: looking at the map" : _groups.Count > 0 ? "idle with monsters on the map: looking again" : _mode == "dreams" ? "idle in the Songes: looking again" : _mode == "arena" ? "idle in the arena: looking again" : "idle on an empty map: hunting on");
                _attacked = 0;
                _failedGroups.Clear();
                await EnterRoomAsync();
            }

            await BankOnRequestAsync();
            return;
        }

        // Alea's own messages (named ?<id> before tools/Protocol, Alea<id> since) are the client's automatic ones (receipts, acceptations), not the player.
        if (name.StartsWith("client:", StringComparison.Ordinal) && !name.StartsWith("client:?", StringComparison.Ordinal) && !name.StartsWith("client:Alea", StringComparison.Ordinal)
            && !ClientByItself.Contains(name[7..]))
        {
            _lastClientAt = DateTime.UtcNow;
        }

        Apply(name, fields);
        Record(name, fields);
        ReportState();
        Publish();
        CheckRequests();
        await BankOnRequestAsync();
        await CloseLateBankAsync();
        await CloseLateShopAsync();
        if (await CompanionAsync() || Paused)
        {
            return;
        }

        if (Environment.GetEnvironmentVariable("A2B_OBSERVE") == "1")
        {
            // Observation only: follow the game and report, but send nothing.
            return;
        }

        if (!upstream.CanAct(_me, _inFight))
        {
            // Companion mode, and the other character acts (or the client is still loading): a later event brings the bot back here.
            return;
        }

        if (name == "SlaveSwitchContextMessage" && _inFight && ToLong(fields["masterId"]) == _me && ToLong(fields["slaveId"]) == _turnOf)
        {
            // Played once: the server may send the same message again during that turn.
            _turnOf = 0;
            await PlayCreatureTurnAsync(fields);
            return;
        }

        if (!_inFight && name != "GameFightEndMessage" && await SquadAsync())
        {
            // A follower goes where its leader goes, mule or not; its fights are played below.
            return;
        }

        if (slot.Settings.Mule && (_inFight || !MuleActs))
        {
            if (!_inFight && !IsCompanion && !Follows)
            {
                Tell("Mule : personne pour se battre", "Elle passe ses tours : il lui faut un compagnon, ou un personnage qui la suit, sans le mode Mule.");
            }

            // A mule with nobody to fight for it only follows its group: it says it is ready, passes its turn (FightAsync), closes the result panel, and never goes hunting.
            if (name == "GameFightEndMessage" && upstream.Duo is null && !Zia)
            {
                await Task.Delay(900, _token);
                await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            }

            return;
        }

        if (name == "GameFightEndMessage" && upstream.Duo is null && !Zia)
        {
            // The result panel (victory or defeat) stays open on the player's client until it is closed, and the client does not show the
            // character walking meanwhile: close it the way the client does.
            await Task.Delay(900, _token);
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        }
        else if (!IsCompanion && name is "MapComplementaryInformationsDataMessage" or "GameRolePlayShowActorMessage" or "duo:bound" && !_inFight)
        {
            await EnterRoomAsync();
        }
        else if ((_mode is "harvest" or "dreams" or "arena" || _looping || _dungeonFinished) && !IsCompanion && !_inFight && DateTime.UtcNow - _lookedAt > TimeSpan.FromSeconds(6) && DateTime.UtcNow - _lastSent > TimeSpan.FromSeconds(8))
        {
            // On a busy map something arrives all the time and the 6 silent seconds of the watchdog never come: after a failed walk the harvest
            // stood still for minutes (15 Dec, 19:55 to 19:58).
            await HandleAsync("tick", new Dictionary<string, object?>());
        }
    }

    /// <summary>Writes what the bot knows (map, my cell, monsters) whenever it changes.</summary>
    private void ReportState()
    {
        string state;
        if (_inFight)
        {
            state = $"FIGHT me@{_myCell} monsters[{string.Join(' ', _monsters.Select(m => $"{m.Key}@{m.Value}"))}] boss={_boss}";
        }
        else
        {
            state = $"MAP {_mapId} ready={_mapReady} me@{_myCell} groups[{string.Join(' ', _groups.Select(g => $"{g.Key}@{g.Value}"))}]";
        }

        if (state != _lastState)
        {
            _lastState = state;
            log("STATE " + state);
        }
    }

    /// <summary>What the client sends by itself (at each map, for its shop and hand panels), not because the player plays.</summary>
    private static readonly HashSet<string> ClientByItself =
    [
        "GameMapMovementConfirmMessage", "NewHandRequestMessage", "ShopHomeRequestMessage", "ShopArticlesSearchRequestMessage", "BasicPingMessage",
    ];

    private static long ToLong(object? value) => Convert.ToInt64(value, CultureInfo.InvariantCulture);

    private static (int X, int Y) Coords(int cell) => ((2 * (cell % 14)) + ((cell / 14) % 2), cell / 14);

    private static int Distance(int a, int b) => Pathfinder.MapDistance(a, b);

    /// <summary>The cells the character can walk on here: the map file's, plus every cell the server let it cross.</summary>
    private bool[]? WalkableNow()
    {
        // The map file is trusted as it is: the cells learned from walks were wrong (a walk's expansion crossed walls).
        return _inFight ? maps.Walkable(_mapId, true) : FloorHere();
    }

    /// <summary>The shortest walk from my cell to a free cell beside <paramref name="target"/>, or null.</summary>
    private List<int>? PathBeside(int target)
    {
        // The map files' flags did not match the walks the real client makes, so only the monsters and the
        // obstacles learned from the server's refusals block the way.
        var walkable = WalkableNow();
        var blocked = _monsters.Values.Concat(_groups.Values).Concat(_fightBlocked).Concat(_allies.Values).ToHashSet();
        if (_obstacles.TryGetValue(_mapId, out var learned))
        {
            blocked.UnionWith(learned);
        }

        blocked.Remove(_myCell);
        List<int>? best = null;
        var (tx, ty) = Pathfinder.Coords(target);
        foreach (var (dx, dy) in Pathfinder.Steps)
        {
            var cell = Pathfinder.CellAt(tx + dx, ty + dy);
            if (cell < 0 || blocked.Contains(cell) || (walkable is not null && !walkable[cell]))
            {
                continue;
            }

            var path = Pathfinder.Find(walkable, blocked, _myCell, cell, _inFight);
            if (path is not null && (best is null || path.Count < best.Count))
            {
                best = path;
            }
        }

        return best;
    }

    /// <summary>
    /// Walks along <paramref name="path"/> (at most <paramref name="maxSteps"/> steps). When the server refuses the whole walk,
    /// it goes one step at a time, and only a cell refused twice as a single step is remembered as an obstacle.
    /// </summary>
    private async Task<bool> WalkAsync(IReadOnlyList<int> path, int maxSteps)
    {
        var length = Math.Min(path.Count, maxSteps);
        if (length == 0)
        {
            return false;
        }

        if (await TryMoveAsync(path.Take(length).ToList()))
        {
            return true;
        }

        var done = 0;
        var fightAtStart = _inFight;
        for (var i = 0; i < length && _inFight == fightAtStart; i++)
        {
            if (!await TryMoveAsync([path[i]]))
            {
                await Task.Delay(250, _token);
                if (!await TryMoveAsync([path[i]]))
                {
                    MarkObstacle(path[i]);
                    break;
                }
            }

            done++;
        }

        return done > 0;
    }

    /// <summary>Re-entries tried after three refusals while a key or the bunch of keys was still available.</summary>
    private int _entryRetries;

    private bool _cancelling;
    private int _refusedInRow;

    private async Task<bool> TryMoveAsync(IReadOnlyList<int> steps)
    {
        var fighting = _inFight;
        await PaceAsync(0.8);
        if (!_inFight && !_cancelling)
        {
            // The server drops the connection when walks are asked too fast: on 10 Dec it closed it at 19:28 after 4 minutes of about 90
            // refused walks a minute, and at 19:35 after a walk asked while the new map was still loading. Wait for the map, and leave a
            // longer pause after each refusal in a row (1 s, 2 s, 4 s ... up to 30 s).
            for (var waited = 0; !_mapReady && waited < 50; waited++)
            {
                await Task.Delay(100, _token);
            }

            if (!_mapReady || _myCell < 0 || _inFight)
            {
                return false;
            }

            if (_refusedInRow > 0)
            {
                // Looking for the cell at fault (RoamAsync) takes a few questions, each shorter than the last: 4 s between them is far from the
                // 90 a minute that closed the connection.
                var pause = Math.Min(_probing ? 4_000 : 30_000, 1000 << Math.Min(_refusedInRow - 1, 5));
                log($"{_refusedInRow} walk(s) refused in a row: waiting {pause / 1000} s before asking again");
                await Task.Delay(pause, _token);
                if (!_mapReady || _myCell < 0 || _inFight)
                {
                    return false;
                }
            }
        }

        if (!_inFight && steps.Count > 1 && WalkableNow() is { } floor && ClientPath.Find(maps.Info(_mapId), floor, RefusedCells(), _myCell, steps[^1], _crowd.Values) is { Count: > 0 } same)
        {
            // Out of fights, the walk the game's own client would ask for to the same cell: the server refuses others (see ClientPath). It
            // keeps off the cells the server refused, else the way round them would be undone and the same walk refused again.
            steps = same;
        }

        _walkAsked = steps;

        log($"walking from cell {_myCell} to cell {steps[^1]} ({steps.Count} steps)");
        slot.Path = [.. steps];
        if (!_inFight && (slot.Doing.Length == 0 || slot.Doing.StartsWith("Combat", StringComparison.Ordinal)))
        {
            Tell("Se déplace", $"vers la case {steps[^1]}, {steps.Count} pas");
        }
        // An answer already waiting belongs to an earlier request (the cancel's own "no movement", a walk that timed out): taken as the answer
        // to this one, it made every walk look refused. Twix, 13 Dec 14:51: "walk refused" 1 ms after asking, 30 s pauses, stuck harvesting.
        while (_events.Reader.TryRead(out var stale))
        {
            Apply(stale.Item1, stale.Item2);
        }

        if (!fighting && _inFight)
        {
            // A protector attacked right after the gathering: no walk on the map any more.
            log("walk given up: a fight begins");
            return false;
        }

        var keys = Pathfinder.Keys(_myCell, steps);
        await SendAsync("GameMapMovementRequestMessage", new Dictionary<string, object?> { ["keyMovements"] = keys, ["mapId"] = _mapId });
        var refused = false;
        _moveRefused = false;
        var answered = await WaitAsync(
            (name, fields) =>
            {
                if (name == "GameMapNoMovementMessage")
                {
                    refused = _moveRefused = true;
                    return true;
                }

                return name == "GameMapMovementMessage" && ToLong(fields["actorId"]) == _me;
            },
            3);
        if (!_inFight && answered)
        {
            _refusedInRow = refused ? _refusedInRow + 1 : 0;
        }

        if (refused && !_inFight && !_cancelling && !_probing && !upstream.ClientConfirms)
        {
            // The server may still hold a walk that was never confirmed (a walk cut short, the player's click), and it refuses every new one
            // until it is closed: seen at 17:56 on 10 Dec, 13 refusals of a good path, then the client's own cancel and the same path went
            // through. Close it where the character stands, as the client does, and ask again once.
            log($"walk refused: closing the last walk at cell {_myCell}, then asking again");
            await SendAsync("GameMapMovementCancelMessage", new Dictionary<string, object?> { ["cellId"] = _myCell });

            // The server answers the cancel with a "no movement" of its own: read it here, not as the answer to the walk asked next.
            await WaitAsync((name, _) => name == "GameMapNoMovementMessage", 1);
            await Task.Delay(300, _token);
            if (_inFight)
            {
                return false;
            }

            _cancelling = true;
            try
            {
                return _myCell >= 0 && steps.Count > 0 && steps[^1] != _myCell && await TryMoveAsync(steps.SkipWhile(c => c == _myCell).ToList());
            }
            finally
            {
                _cancelling = false;
            }
        }

        if (!answered || refused)
        {
            return false;
        }

        if (_inFight)
        {
            // In a fight the client only acknowledges the action sequence, which it does by itself.
            await WaitAsync((name, _) => name == "SequenceEndMessage", 4);
            await Task.Delay(30, _token);
            return true;
        }

        // The server only moves the character once the client confirms the arrival, and it accepts the confirmation after the time the walk
        // takes (measured by D3B on real walks: a step lasts up to 186 ms running, 491 ms walking, i.e. on short paths). Confirming sooner
        // leaves the character where it was, and the next attack finds it far from the monsters.
        var perStep = steps.Count <= 3 ? 500 : 190;
        if (upstream.ClientConfirms)
        {
            // The client walks and confirms by itself; only when it does not (its window is asleep), the bot does.
            if (await WaitAsync((name, _) => name == "client:GameMapMovementConfirmMessage", (steps.Count * perStep / 1000.0) + 4))
            {
                await Task.Delay(250, _token);
                return !_inFight;
            }

            if (_inFight)
            {
                return false;
            }

            log("the client did not confirm the walk: the bot does");
            await SendAsync("GameMapMovementConfirmMessage", new Dictionary<string, object?>());
            await Task.Delay(300, _token);
            return true;
        }

        await Task.Delay((steps.Count * perStep) + 200, _token);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await SendAsync("GameMapMovementConfirmMessage", new Dictionary<string, object?>());
            if (await WaitAsync((name, _) => name == "BasicNoOperationMessage", 2))
            {
                break;
            }

            if (_inFight)
            {
                // A fight began meanwhile.
                return false;
            }

            // No answer: the walk was not over yet for the server, wait a little and confirm again.
            await Task.Delay(400, _token);
        }

        await ShowMeToClientAsync(steps[^1]);
        return true;
    }
    private void MarkObstacle(int cell)
    {
        if (_good.TryGetValue(_mapId, out var known) && known.Contains(cell))
        {
            // The server once let the character walk here: the refusal was something else.
            return;
        }

        if (_inFight && _monsters.ContainsValue(cell))
        {
            // A monster stands there: only for now.
            _fightBlocked.Add(cell);
            return;
        }

        if (_inFight)
        {
            _fightBlocked.Add(cell);
        }

        if (!_obstacles.TryGetValue(_mapId, out var set))
        {
            _obstacles[_mapId] = set = [];
        }

        if (set.Add(cell))
        {
            log($"cell {cell} treated as an obstacle on map {_mapId}");
            SaveKnowledge();
        }
    }

    private void LearnWalkable(IEnumerable<int> cells)
    {
        if (maps.Walkable(_mapId, false) is not null)
        {
            return;
        }

        if (!_good.TryGetValue(_mapId, out var set))
        {
            _good[_mapId] = set = [];
        }

        var added = false;
        foreach (var cell in cells)
        {
            added |= set.Add(cell);
            if (_obstacles.TryGetValue(_mapId, out var wrong) && wrong.Remove(cell))
            {
                log($"cell {cell} was wrongly treated as an obstacle");
            }
        }

        if (added)
        {
            SaveKnowledge();
        }
    }

    private void SaveKnowledge()
    {
        if (IsCompanion)
        {
            // The main character's bot keeps the file.
            return;
        }

        try
        {
            var data = new Dictionary<string, Dictionary<string, int[]>>
            {
                ["obstacles"] = _obstacles.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value.ToArray()),
                ["walkable"] = _good.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value.ToArray()),
            };
            File.WriteAllText(knowledgePath, System.Text.Json.JsonSerializer.Serialize(data));
        }
        catch (IOException)
        {
            // The knowledge is a convenience: losing a save is not worth stopping for.
        }
    }

    private void LoadKnowledge()
    {
        try
        {
            if (!File.Exists(knowledgePath))
            {
                return;
            }

            var data = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int[]>>>(File.ReadAllText(knowledgePath));
            foreach (var (map, cells) in data?.GetValueOrDefault("obstacles") ?? [])
            {
                _obstacles[long.Parse(map, CultureInfo.InvariantCulture)] = cells.ToHashSet();
            }

            foreach (var (map, cells) in data?.GetValueOrDefault("walkable") ?? [])
            {
                _good[long.Parse(map, CultureInfo.InvariantCulture)] = cells.ToHashSet();
            }

            log($"knowledge loaded: {_obstacles.Count} map(s) with obstacles, {_good.Count} with known walkable cells");
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
            log("knowledge file unreadable, starting empty");
        }
    }
    /// <summary>
    /// Reads events (keeping the state up to date) until <paramref name="done"/> holds or <paramref name="seconds"/> pass; gives up (false) as
    /// soon as a fight begins, since what was awaited on the map will not come and the fight's first messages must not be slept through.
    /// </summary>
    private async Task<bool> WaitAsync(Func<string, IReadOnlyDictionary<string, object?>, bool> done, double seconds)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));
        var fighting = _inFight;
        try
        {
            while (true)
            {
                var (name, fields) = await _events.Reader.ReadAsync(timeout.Token);
                Apply(name, fields);
                if (done(name, fields))
                {
                    return true;
                }

                if (!fighting && _inFight)
                {
                    return false;
                }
            }
        }
        catch (OperationCanceledException) when (!_token.IsCancellationRequested)
        {
            return false;
        }
    }

    private void Apply(string name, IReadOnlyDictionary<string, object?> fields)
    {
        TrackCrowd(name, fields);
        TrackZia(name, fields);
        TrackStats(name, fields);
        TrackInventory(name, fields);
        TrackArena(name, fields);
        TrackGear(name, fields);
        TrackProgress(name, fields);
        TrackBank(name, fields);
        TrackShop(name);
        TrackChallenges(name, fields);
        TrackTable(name, fields);
        TrackTourment(name, fields);
        TrackKeyRing(name, fields);
        TrackStates(name, fields);
        TrackHarvest(name, fields);
        TrackObstacles(name, fields);
        TrackDreams(name, fields);
        TrackImmunity(name, fields);
        TrackBossRules(name, fields);
        TrackBoosts(name, fields);
        TrackCreatures(name, fields);
        TrackPuppets(name, fields);
        TrackCompanion(name, fields);
        switch (name)
        {
            case "CharacterSelectedSuccessMessage" when fields["infos"] is IReadOnlyDictionary<string, object?> infos:
                _me = ToLong(infos["id"]);
                slot.Name = infos.TryGetValue("name", out var charName) ? charName?.ToString() ?? slot.Name : slot.Name;
                LoadCalibration();
                LoadOutcomes();
                slot.LoadGear(SidePath("auto-gear.json"));
                _level = infos.TryGetValue("level", out var level) ? (int)ToLong(level) : 0;
                slot.Breed = infos.TryGetValue("breed", out var breed) ? (int)ToLong(breed) : slot.Breed;
                slot.Female = infos.TryGetValue("sex", out var sex) && sex is true;
                slot.Prestige = infos.TryGetValue("Prestige", out var prestige) ? (int)ToLong(prestige) : slot.Prestige;
                EnterGame();
                break;
            case "GameFightStartingMessage":
                _inFight = true;
                slot.Path = [];
                Tell(fields["containsBoss"] is true ? "Combat contre le boss" : "Combat commence", "Se place avant le premier tour.");
                _attacked = 0;
                _boss = fields["containsBoss"] is true;
                _contextReady = false;
                // The main character's bot places the team and says it is ready: a companion of a Zia account only plays its turns.
                _placed = Zia && slot.IsCompanion;
                _captured = false;
                _myCell = -1;
                _positions = [];
                _monsters.Clear();
                _allies.Clear();
                _ruleOf.Clear();
                _kindOf.Clear();
                _hazards.Clear();
                _hazardById.Clear();
                _deadlyGround = false;
                log($"fight begins (boss={_boss})");
                if (Zia && !_placed)
                {
                    // The Zia client tells that its fight is drawn in one fight out of two only (19 Dec): after a moment, it is.
                    _ = Task.Delay(1500, _token).ContinueWith(_ => _events.Writer.TryWrite(("zia:drawn", new Dictionary<string, object?>())), TaskContinuationOptions.OnlyOnRanToCompletion);
                }

                break;
            case "GameFightPlacementPossiblePositionsMessage" when fields["positionsForChallengers"] is List<object?> cells:
                _positions = cells.Select(c => (int)ToLong(c)).ToArray();

                // In companion mode the client does not say it is ready: the server sends this once it is.
                _contextReady |= upstream.Duo is not null;
                break;
            case "GameFightShowFighterMessage" when fields["informations"] is IReadOnlyDictionary<string, object?> fighter:
                if ((fighter.GetValueOrDefault("spawnInfo") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault("alive") is false)
                {
                    // Back in a fight after a disconnection, the server shows the dead too (18 Dec: the bot attacked them).
                    _monsters.Remove(ToLong(fighter["contextualId"]));
                    break;
                }

                if (fighter.TryGetValue("creatureGenericId", out var kindId))
                {
                    _kindOf[ToLong(fighter["contextualId"])] = ToLong(kindId);
                }

                if (fighter.TryGetValue("creatureGenericId", out var kind) && RuleOfKind(ToLong(kind)) is { } rule)
                {
                    _ruleOf[ToLong(fighter["contextualId"])] = rule;
                    NoteUnmanagedBoss(rule);
                    if (rule.Invulnerable)
                    {
                        StartRecording(rule.Name.Replace(' ', '-'));
                    }
                }

                Track(ToLong(fighter["contextualId"]), fighter["disposition"] as IReadOnlyDictionary<string, object?>, fighter["$type"] as string);
                break;
            case "GameEntitiesDispositionMessage" when fields["dispositions"] is List<object?> all:
                foreach (var entry in all.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    Track(ToLong(entry["id"]), entry, null);
                }

                break;
            case "GameMapMovementMessage" when fields["keyMovements"] is List<object?> { Count: > 0 } path:
                if (ToLong(fields["actorId"]) == _me)
                {
                    // Every cell the server let the character walk over is certainly walkable.
                    LearnWalkable(Pathfinder.Expand(path.Select(k => (int)ToLong(k)).ToList()));
                }

                LearnGround(Pathfinder.Expand(path.Select(k => (int)ToLong(k)).ToList()));

                // Fighters walk along cells; the last key (direction in the high bits) is where they stop.
                Move(ToLong(fields["actorId"]), (int)(ToLong(path[^1]) & 4095));
                break;
            case "GameActionFightSlideMessage":
                Move(ToLong(fields["targetId"]), (int)ToLong(fields["endCellId"]));
                break;
            case "GameActionFightCarryCharacterMessage" or "GameActionFightThrowCharacterMessage" or "GameActionFightDropCharacterMessage" when fields.ContainsKey("cellId"):
                Move(ToLong(fields["targetId"]), (int)ToLong(fields["cellId"]));
                break;
            case "GameActionFightTeleportOnSameMapMessage":
                Move(ToLong(fields["targetId"]), (int)ToLong(fields["cellId"]));
                break;
            case "GameActionFightExchangePositionsMessage":
                var casterCell = (int)ToLong(fields["casterCellId"]);
                var targetCell = (int)ToLong(fields["targetCellId"]);
                // The two cells are where each ends up (measured: after swapping with a monster, the character stood on casterCellId).
                Move(ToLong(fields["sourceId"]), casterCell);
                Move(ToLong(fields["targetId"]), targetCell);
                break;
            case "GameActionFightSpellCastMessage" when _inFight && ToLong(fields["sourceId"]) == _me && ToLong(fields["targetId"]) == _me && ToLong(fields["destinationCellId"]) is >= 0 and < 560:
                // A spell the character casts on itself names its own cell.
                if (_myCell != (int)ToLong(fields["destinationCellId"]))
                {
                    log($"my cell is {ToLong(fields["destinationCellId"])}, not {_myCell}: corrected");
                    _myCell = (int)ToLong(fields["destinationCellId"]);
                }

                break;
            case "GameActionFightMarkCellsMessage" when fields["mark"] is IReadOnlyDictionary<string, object?> mark:
                MarkHazard(mark);
                break;
            case "GameActionFightUnmarkCellsMessage":
                ClearHazard((int)ToLong(fields["markId"]));
                break;
            case "duo:fight":
                _boss = fields["containsBoss"] is true;
                break;
            case "GameActionFightDeathMessage":
                _allies.Remove(ToLong(fields["targetId"]));
                _monsters.Remove(ToLong(fields["targetId"]));
                if (ToLong(fields["targetId"]) == _me)
                {
                    _diedThisFight = true;
                    slot.DiedInFight = true;
                    log("the character died");
                }

                break;
            case "client:GameContextReadyMessage" or "client:PronoAvailableRequestMessage" or "zia:drawn":
                // The Zia client says it with the second, which it sends once the fight is drawn.
                _contextReady = true;
                break;
            case "GameContextCreateMessage" when ToLong(fields["context"]) == 1:
                FightGone("back on the map");
                break;
            case "duo:map":
                FightGone("companion mode is back on the map");
                break;
            case "CurrentMapMessage":
                NoteNpcEntry(ToLong(fields["mapId"]));

                // A new map: forget the previous room's monsters.
                _groups.Clear();
                _attacked = 0;
                if (_mapId != ToLong(fields["mapId"]))
                {
                    // The groups of every map are numbered from -1: a failure here says nothing about the next map.
                    _failedGroups.Clear();
                    _suspects.Clear();
                    _leavesRoom = false;
                    _arrivedAt = DateTime.UtcNow;
                    SaveGround();
                }

                _mapId = ToLong(fields["mapId"]);
                _mapReady = false;
                _refusedInRow = 0;
                _myCell = -1;
                break;
            case "GameMapNoMovementMessage":
                // The server tells where the character really stands, as map coordinates (in a fight too: the bot's own count can drift).
                var row = (int)(ToLong(fields["cellX"]) - ToLong(fields["cellY"]));
                var col = (int)ToLong(fields["cellX"]) - ((row + 1) / 2);
                if (row is >= 0 and < 40 && col is >= 0 and < 14)
                {
                    _myCell = (row * 14) + col;
                }

                break;
            case "GameContextRemoveElementMessage":
                _groups.Remove(ToLong(fields["id"]));
                break;
            case "GameRolePlayShowActorMessage" when fields["informations"] is IReadOnlyDictionary<string, object?> shown && NoteNpcShown(shown):
                LearnStanding(shown);
                RememberMyActor(fields, shown);
                if (shown["$type"] is string shownType && shownType.Contains("GroupMonster", StringComparison.Ordinal)
                    && shown["disposition"] is IReadOnlyDictionary<string, object?> shownWhere)
                {
                    _groups[ToLong(shown["contextualId"])] = (int)ToLong(shownWhere["cellId"]);
                    _groupSig[ToLong(shown["contextualId"])] = Signature(shown);
                }

                break;
            case "MapExitCellsMessage":
                NoteExitCells(fields);
                break;
            case "client:InteractiveUseRequestMessage":
                _clientDoorAt = DateTime.UtcNow;
                LearnDoor((byte[])fields["body"]!);
                break;
            case "client:NpcGenericActionRequestMessage":
                NoteNpcTalk((byte[])fields["body"]!);
                break;
            case "client:ChangeMapMessage":
                NoteClientChangeMap((byte[])fields["body"]!);
                break;
            case "client:NpcDialogReplyMessage":
                NoteNpcReply((byte[])fields["body"]!);
                NoteBlopReply((byte[])fields["body"]!);
                NoteHallReply((byte[])fields["body"]!);
                break;
            case "client:DungeonLaunchRequestMessage":
                // Remember how the player entered the dungeon, to enter it again later.
                _lastEntry = (byte[])fields["body"]!;
                _lastEntryName = "DungeonLaunchRequestMessage";
                _entryByHand = true;
                log($"dungeon entry noted ({_lastEntry.Length} bytes)");
                break;
            case "client:TourmentLaunchRequestMessage":
                // A Tourment the player launched: the loop enters it again the same way (tier and push level).
                _lastEntry = (byte[])fields["body"]!;
                _lastEntryName = "TourmentLaunchRequestMessage";
                _entryByHand = true;
                log($"Tourment entry noted ({_lastEntry.Length} bytes)");
                break;
            case "MapComplementaryInformationsDataMessage" when fields["actors"] is List<object?> actors:
                ReadInteractives(fields);
                _mapReady = true;
                _groups.Clear();
                foreach (var actor in actors.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    LearnStanding(actor);
                    NoteNpcActor(actor);
                    if (ToLong(actor["contextualId"]) == _me && actor["disposition"] is IReadOnlyDictionary<string, object?> mine)
                    {
                        _myCell = (int)ToLong(mine["cellId"]);
                        RememberMyActor(fields, actor);
                    }

                    if (actor["$type"] is string t && t.Contains("GroupMonster", StringComparison.Ordinal)
                        && actor["disposition"] is IReadOnlyDictionary<string, object?> where)
                    {
                        _groups[ToLong(actor["contextualId"])] = (int)ToLong(where["cellId"]);
                        _groupSig[ToLong(actor["contextualId"])] = Signature(actor);
                    }
                }

                break;
            case "GameFightEndMessage":
                Record("GameFightEndMessage", fields);
                StopRecording();
                RecordOutcome(fields);
                _inFight = false;
                _allies.Clear();
                NoteDungeonFight(Won(fields));
                if (_boss)
                {
                    NoteBossEnd(Won(fields));
                }
                else
                {
                    NoteRoomEnd(Won(fields));
                }

                log("fight over");
                NoteFightForOdds();
                SaveNet();
                slot.Plan = [];
                slot.Aim = -1;
                slot.Path = [];
                Tell(Won(fields) ? "Combat gagné" : "Combat perdu", _boss ? "C'était le boss." : string.Empty);
                break;
            default:
                break;
        }

        // The turns first: nothing the others do with the event may keep the fight from being played.
        TrackFight(name, fields);
        TrackWaves(name, fields);
        TrackSquad(name, fields);
        TrackLooks(name, fields);
    }

    private void Move(long id, int cell)
    {
        if (id == _me)
        {
            _myCell = cell;
        }
        else if (_allies.ContainsKey(id))
        {
            _allies[id] = cell;
        }
        else if (_monsters.ContainsKey(id))
        {
            _monsters[id] = cell;
        }
        else if (_groups.ContainsKey(id))
        {
            _groups[id] = cell;
        }
    }

    private void Track(long id, IReadOnlyDictionary<string, object?>? disposition, string? type)
    {
        if (disposition is null || !disposition.TryGetValue("cellId", out var cellValue))
        {
            return;
        }

        var cell = (int)ToLong(cellValue);
        if (id == _me)
        {
            _myCell = cell;
        }
        else if (id > 0 && _inFight)
        {
            _allies[id] = cell;
        }
        else if (_controlled.Contains(id))
        {
            _allies[id] = _creatures[id] = cell;
        }
        else if (id < 0 && (type is null || type.Contains("Monster", StringComparison.Ordinal) || _monsters.ContainsKey(id)))
        {
            _monsters[id] = cell;
        }
    }

    private async Task EnterRoomAsync()
    {
        if (!_mapReady || _myCell < 0)
        {
            // The map's actors have not all arrived: later events will bring the bot back here.
            return;
        }

        if (!IsCompanion && HandDue && HandBlocked() is null)
        {
            // Its Nouvelle Main comes first: begun at the next event (NewHandAsync), before another fight, Songe or dungeon.
            return;
        }

        NoteLanding();
        await CloseLateBankAsync();
        await CloseLateShopAsync();
        if (_mode == "dreams")
        {
            // The Songes: no monster hunting, the run's rooms are fought from the Puits (see FightBot.Dreams.cs).
            await DreamsAsync();
            return;
        }

        if (_mode == "arena")
        {
            // The soul stones: no monster on the map is attacked (see FightBot.Arena.cs).
            await ArenaAsync();
            return;
        }

        if (await ChooseBlopAsync() || await AskForMinototAsync())
        {
            return;
        }

        if (!await WaitForGroupsAsync())
        {
            return;
        }

        if (!await ReadyOnZiaAsync())
        {
            return;
        }

        NoteBossLost();
        NoteThrownOut();
        if (await StopAfterDungeonAsync())
        {
            return;
        }

        NoteReturn();

        // Before anything here (an attack, a resource, leaving the map), the followers catch up.
        if (!await GatherSquadAsync())
        {
            if (!_inFight && !Paused && _mapReady)
            {
                // The map changed while waiting for the followers: treat the new one.
                await EnterRoomAsync();
            }

            return;
        }

        if (BankDue())
        {
            await BankAsync();
            if (_inFight || !_mapReady || _myCell < 0)
            {
                return;
            }
        }

        // The harvest mode gathers the chosen jobs' resources, and leaves the monsters alone.
        if (_mode == "harvest" && !BotHub.IsDungeonMap(_mapId))
        {
            await HarvestAsync();
            return;
        }

        // Zia: a dungeon entered through its NPC, in a loop (outside: on the way to the NPC, or speaking to it).
        if (await ZiaDungeonAsync())
        {
            return;
        }

        FollowChoice();

        // Enough keys on a farm map: go and play the dungeon, whatever monsters are around.
        var start = await MaybeStartDungeonAsync();

        // Dungeon mode does ONLY its dungeon: with no key and no bunch of keys, it stops instead of farming monsters.
        // (To farm the key and then do the dungeon, the Auto mode is the one to use.)
        if (_mode == "dungeon" && !start && !_looping && !_dungeonDone && !_inFight && !BotHub.IsDungeonMap(_mapId))
        {
            log("DUNGEON no key and no bunch of keys: the dungeon mode never farms, stopping");
            slot.SetPaused(true, "Mode Donjon : aucune clé ni trousseau — le mode Donjon ne farme pas. Choisis Auto pour farmer la clé puis faire le donjon.");
            return;
        }

        if (_mode == "table" && !start && !_looping && !_dungeonDone && !BotHub.IsDungeonMap(_mapId))
        {
            // La Table only plays its dungeons: stopped, or still waiting for the server, it leaves the monsters around alone.
            return;
        }

        // Thrown out by the boss's end, or sent to another dungeon: the next one is entered, the monsters around are left alone.
        var enters = start || (_dungeonDone && (_looping || _dungeonFinished) && _mode is "auto" or "dungeon" or "route" or "table" && (_leavesRoom || !BotHub.IsDungeonMap(_mapId)));

        // Auto mode out of the zone where its key drops: on the way there, the monsters here are left alone.
        if (!enters && await TravelAsync())
        {
            return;
        }

        if (!enters && await AskTheHallAsync())
        {
            return;
        }

        if (!enters && await NothingHereAsync())
        {
            return;
        }

        if (_groups.Count > 0 && !enters)
        {
            // A room of the dungeon: attack its monster group.
            var group = NextGroup();
            if (group == _attacked)
            {
                return;
            }

            _attacked = group;
            _attackedSig = _groupSig.GetValueOrDefault(group, string.Empty);
            var map = _mapId;
            await WaitClientQuietAsync();

            // A set asked for goes on here, between two fights: a bot that chains fights never waits idle for the tick.
            await WearSetAsync();
            await Task.Delay(200, _token);
            for (var attempt = 1; attempt <= 3 && !_inFight && _mapId == map; attempt++)
            {
                await CloseLateBankAsync();
        await CloseLateShopAsync();

                // The server answers nothing to an attack from 3 cells away (D3B measured it), and a group walks 1 to 4 cells at a time:
                // walk onto its cell, wherever it goes meanwhile.
                var reached = await RoamAsync(() => _groups.TryGetValue(group, out var cell) ? [cell] : []);
                if (_inFight || _mapId != map || !_groups.TryGetValue(group, out var groupCell))
                {
                    break;
                }

                if (!reached && Distance(_myCell, groupCell) > 2)
                {
                    log($"monster group {group} is out of reach");
                    break;
                }

                log($"attacking monster group {group} (try {attempt})");
                TellAttack(group);
                await SendAsync("GameRolePlayAttackMonsterRequestMessage", new Dictionary<string, object?> { ["monsterGroupId"] = group });
                if (await WaitAsync((name, _) => name is "GameFightStartingMessage" or "CurrentMapMessage", 3))
                {
                    break;
                }

                log("no fight started");
            }

            if (!_inFight && _mapId != map)
            {
                // The map changed while waiting: treat the new room.
                await EnterRoomAsync();
            }
            else if (!_inFight && (_failedGroups.Add(group) | true) && (_groups.Count == 0 || _groups.Keys.Any(g => !_failedGroups.Contains(g) && !Skips(g))))
            {
                // This group could not be reached, or someone else took it: try another one.
                _attacked = 0;
                await EnterRoomAsync();
            }
            else if (!_inFight)
            {
                // Every group left is out of reach: hunt elsewhere, and come back to it later.
                _failedGroups.Clear();
                _attacked = 0;
                var before = _mapId;
                await ExploreAsync();
                if (_mapId == before && !_inFight)
                {
                    // Through the events, not straight back to EnterRoomAsync: there, a stop asked by the player or a missing companion went
                    // unseen for as long as the monsters stayed out of reach.
                    await Task.Delay(3000, _token);
                    _events.Writer.TryWrite(("duo:bound", new Dictionary<string, object?>()));
                }
            }
        }
        else if (_dungeonDone && _mode == "route")
        {
            // The route: its next dungeon, or a stop at its end.
            _dungeonDone = false;
            await NextRouteAsync();
        }
        else if (_dungeonDone && _mode == "table")
        {
            // La Table: the next of its dungeons, or a stop when none is left.
            _dungeonDone = false;
            await NextTableAsync();
        }
        else if (_dungeonDone && _lastEntry is not null && _mode is "auto" or "dungeon" && TeamKeys < KeysPerRun && !(_mode == "dungeon" ? OpensWithoutKey(_dungeonId) : KeyRing))
        {
            _dungeonDone = false;
            _looping = false;

            if (_mode == "dungeon")
            {
                // The dungeon loop only plays the dungeon: out of keys, it leaves and stops, it does not go farming.
                log("DUNGEON no key left: the dungeon loop is over");
                await ExitDungeonAsync();
                if (slot.Settings.BuyKeys && !Zia)
                {
                    // Out of the dungeon, the start of the next loop buys the keys, or stops the bot if none could be bought.
                    log("DUNGEON keys are to be bought at the auction house");
                }
                else
                {
                    const string reason = "plus de clé, donjon en boucle terminé";
                    slot.SetPaused(true, reason);
                    log($"stopped by itself: {reason}");
                }
            }
            else
            {
                log("AUTO no key left: the dungeon loop is over; back to farming");
                await ExitDungeonAsync();
            }
        }
        else if (_dungeonDone && _lastEntry is not null && _mode is "auto" or "dungeon")
        {
            if (WaitsToRetry)
            {
                return;
            }

            ChooseEntry();
            var dungeon = _dungeonId;
            if (!_entryByHand && TourmentClosed(dungeon))
            {
                _dungeonDone = false;
                _looping = false;
                var closed = $"{BotHub.DungeonName(dungeon)} n'est pas ouvert en Tourment";
                log($"TOURMENT stop: {closed}");
                slot.SetPaused(true, closed);
                return;
            }

            if (!await SquadMayEnterAsync(dungeon, _lastEntryName == "TourmentLaunchRequestMessage"))
            {
                return;
            }

            _dungeonDone = false;
            _runs++;

            // Soon after the boss, then later if the server did not take the character in (it used to wait 6 s every time).
            var map = _mapId;
            var refusals = 0;
            foreach (var wait in (int[])[1000, 2000, 3000])
            {
                await Task.Delay(wait, _token);
                if (_mapId != map || _inFight)
                {
                    break;
                }

                if (StopsBeforeEntry || _dungeonId != dungeon)
                {
                    _dungeonDone = true;
                    _runs--;
                    LookAgain();
                    return;
                }

                log($"entering the dungeon again (run {_runs}, keys held {KeysHeld}){EntryText(dungeon)}");
                await upstream.InjectAsync(schemas.IdOf(_lastEntryName), _lastEntry, _me, false, _token);
                if (await WaitAsync((name, _) => name == "CurrentMapMessage", 3))
                {
                    break;
                }

                log("the dungeon did not open: trying again a little later");
                refusals++;
                if (TourmentGivesUp(dungeon))
                {
                    break;
                }
            }

            // Refused at every try: no key left, even when the server's list says the dungeon opens without one (13 Dec, 15:08: Laboratoire
            // de Nileza, 0 keys, three refusals, then the bot went farming in dungeon mode). Only three real refusals count: at 15:23 a
            // "current map" answer after a lost boss fight, on the same map, stopped the bot with the Trousseau illimité active.
            if (refusals == 0 || _mapId != map)
            {
                _entryRetries = 0;
            }

            if (refusals >= 3 && _mapId == map && !_inFight && !slot.Settings.Paused && _lastEntryName != "TourmentLaunchRequestMessage")
            {
                // Ask the server where the bunch of keys stands now (its dungeon finder says it, to the second), rather than guess from
                // the refusals: with the Trousseau on, or keys still in the bag, a refusal is not "no key left", so try again a little later.
                _keyRingAsked = DateTime.MinValue;
                await RefreshKeyRingAsync();
                if (KeyRing || KeysHeld > 0)
                {
                    RetryLater(++_entryRetries + 2, "Le donjon refuse de s'ouvrir", $"{BotHub.DungeonName(dungeon)}, {(KeyRing ? "trousseau actif" : $"{KeysHeld} clé(s) en sac")}");
                    _dungeonDone = true;
                    _runs--;
                    return;
                }

                _entryRetries = 0;
                _looping = false;
                _canOpen.Remove(dungeon);
                if (_mode == "dungeon")
                {
                    log("DUNGEON no key left: the dungeon no longer opens, the dungeon loop is over");
                    await ExitDungeonAsync();
                    const string reason = "plus de clé, donjon en boucle terminé";
                    slot.SetPaused(true, reason);
                    log($"stopped by itself: {reason}");
                }
                else
                {
                    log("AUTO no key left: the dungeon no longer opens; back to farming");
                    await ExitDungeonAsync();
                }
            }
        }
        else if (_dungeonDone)
        {
            _dungeonDone = false;
            _looping = false;
            log("dungeon complete");
            await ExitDungeonAsync();
        }
        else
        {
            // No monster group on this map: hunt on the next one of the zone.
            await WaitClientQuietAsync();
            await ExploreAsync();
        }
    }

    private async Task PlaceAsync()
    {
        _positions = _positions.Where(p => !_allies.ContainsValue(p)).DefaultIfEmpty(_myCell).ToArray();

        // The main spell is a ranged one: start about 6 cells from the nearest monster, not in melee.
        var best = _positions.OrderBy(p => Math.Abs(_monsters.Values.Min(m => Distance(p, m)) - IdealDistance)).First();
        if (book is not null && _spells.Count > 0)
        {
            // Start on the cell from which the first turn's casts would kill the most, and be hit the least.
            // What is left of the last fight's points says nothing: the first turn has them all.
            var ap = _turnTotal.TryGetValue(ApStat, out var fullAp) && fullAp > 0 ? fullAp : Math.Max(IsCompanion ? 6 : 12, (long)Stat(1));
            var mp = _turnTotal.TryGetValue(MpStat, out var fullMp) && fullMp > 0 ? fullMp : IsCompanion ? 3 : 6;
            _apLeft = ap;
            _castCount.Clear();
            var clock = System.Diagnostics.Stopwatch.StartNew();

            // Never start close to an enemy: only the cells at least SafePlacement away are considered (the farthest ones when none is).
            var apart = _positions.Where(c => _monsters.Values.Min(m => Distance(c, m)) >= (Zia ? 1 : WantedRange > 0 ? Math.Min(WantedRange, SafePlacement) : SafePlacement)).ToList();
            if (apart.Count == 0)
            {
                var farthest = _positions.Max(c => _monsters.Values.Min(m => Distance(c, m)));
                apart = _positions.Where(c => _monsters.Values.Min(m => Distance(c, m)) == farthest).ToList();
            }

            // The whole first turn is searched from the most promising cells, walks included.
            _threat.Clear();
            var found = apart.OrderByDescending(Value).Take(6).TakeWhile((_, i) => i == 0 || clock.ElapsedMilliseconds < 250).Select(c => (Cell: c, Turn: FindBest(c, ap, mp, 0))).OrderByDescending(c => Evaluate(c.Turn)).First();
            best = found.Cell;
            log($"placement: {apart.Count} cells compared with {ap} AP and {mp} MP in {clock.ElapsedMilliseconds} ms, first turn {(Cleared(found.Turn) ? "wins the fight" : "does not clear the field")}");
        }

        await Task.Delay(200, _token);
        log($"placement: cell {best}");
        if (best != _myCell)
        {
            // The server answers with everyone's cell once the character has moved.
            await SendAsync("GameFightPlacementPositionRequestMessage", new Dictionary<string, object?> { ["cellId"] = best });
            await WaitAsync((name, _) => name == "GameEntitiesDispositionMessage", 1);
            await Task.Delay(100, _token);
        }

        await WaitSquadInFightAsync();
        await PaceAsync(2.0);
        await SendAsync("GameFightReadyMessage", new Dictionary<string, object?> { ["isReady"] = true });
    }

    /// <summary>
    /// In a fight, when the player wants it (on by default), a pause like a player's: about <c>factor</c> times the chosen delay, more or less
    /// at random (0.6 to 1.5 times), so that the bot does not play faster than a person would.
    /// </summary>
    private Task PaceAsync(double factor)
    {
        var settings = slot.Settings;
        if (!_inFight || !settings.HumanPace || settings.PaceMs <= 0)
        {
            return Task.CompletedTask;
        }

        var ms = settings.PaceMs * factor * (0.6 + (Random.Shared.NextDouble() * 0.9));
        return Task.Delay(TimeSpan.FromMilliseconds(Math.Min(ms, 8000)), _token);
    }

    private async Task PlayTurnAsync()
    {
        await Task.Delay(50, _token);
        if (await GiveUpIfHopelessAsync())
        {
            return;
        }

        // A player looks at the fight before playing.
        await PaceAsync(1.6);
        // The bosses of a soul stone cannot be captured again (the server starts the spell at 63 turns of rest).
        if (_boss && !_captured && !Carrying && !IsCompanion && _mode != "arena" && !Zia)
        {
            _captured = true;
            log("casting Capture d'âmes");
            await CastAsync(CaptureSpell, _myCell);
        }

        _castThisTurn.Clear();
        StartTurn();
        StartChallengeTurn();
        if (book is not null && _spells.Count > 0 && _myCell >= 0)
        {
            // A boss' protection first (FightBot.BossActions.cs): pull its totems, touch it, summon, heal...
            DrainFightEvents();
            await PutDownAsync();
            await PlayBossSpellsAsync();
            await PlayBossActionsAsync();
            await PushOutOfTheWayAsync();
            if (_monsters.Keys.All(m => !CanHurtNow(m)))
            {
                await ThrowBesideAsync();
                await PutDownAsync();
                await PushBesideAsync();
            }

            await BoostAsync(first: true);
            await HealAsync(first: true);
            var searched = await PlaySearchedTurnAsync();
            if (searched == 0 && _challenges.Count > 0 && _monsters.Count > 0 && _castCount.Count == 0)
            {
                // Keeping the challenges leaves nothing to do this turn (Statue with the enemy out of reach): drop them now and play.
                log($"challenges dropped: nothing to do this turn while keeping {string.Join(", ", _challenges.Keys.Select(c => Followed.GetValueOrDefault(c, c.ToString(System.Globalization.CultureInfo.InvariantCulture))))}");
                _challenges.Clear();
                searched = await PlaySearchedTurnAsync();
            }

            if (_deadNow)
            {
                // The game ended the turn with it: every cast asked for now would be another character's.
                log($"dead during its own turn ({searched} casts)");
                return;
            }

            if (!_inFight)
            {
                // The fight ended during the turn: nothing more to play, and the next fight is not to wait for it.
                log($"fight ended during the turn ({searched} casts)");
                return;
            }

            for (var moved = 0; moved < 3 && searched == 0 && await UnblockAsync(); moved++)
            {
                searched = await PlaySearchedTurnAsync();
            }

            if (searched == 0)
            {
                searched = await TryAnywayAsync();
            }

            while (_inFight && await NextWaveAsync())
            {
                await PlayBossActionsAsync();
                searched += await PlaySearchedTurnAsync();
            }

            if (!_inFight)
            {
                return;
            }

            await ThrowBesideAsync();
            await PushBesideAsync();
            await PlaceBossesAsync();
            await HealAsync(first: false);
            await BoostAsync(first: false);
            if (!await StandForOpeningAsync() && !await StandForStatesAsync() && !await StandOnShoveMarkAsync())
            {
                await StepToSafetyAsync();
            }

            EndChallengeTurn(searched);
            log($"end of turn ({searched} casts, {_apLeft} AP and {MpLeft} MP left)");
            await EndTurnAsync();
            return;
        }

        if (book is not null && _spells.Count > 0)
        {
            await PositionAsync();
        }
        else
        {
            await BackOffAsync();
        }

        var total = 0;
        for (var round = 0; round < 3 && (_monsters.Count > 0 || await NextWaveAsync()); round++)
        {
            var landed = await CastRoundAsync();
            total += landed;
            if (landed > 0 || _monsters.Count == 0)
            {
                // Spells landed: go on, a later round may still find a target.
                continue;
            }

            if (_apLeft < 2)
            {
                // No AP left for any spell: moving would only expose the character.
                break;
            }

            // Nothing could be cast: look again for a cell from which something can, then close in if there is none.
            var before = _myCell;
            await PositionAsync();
            if (_myCell != before)
            {
                continue;
            }

            var nearest = _monsters.OrderBy(m => Distance(_myCell, m.Value)).First();
            var path = PathBeside(nearest.Value);
            if (path is not { Count: > 0 } || !await WalkAsync(path, 3))
            {
                break;
            }
        }

        log($"end of turn ({total} casts)");
        await EndTurnAsync();
    }

    /// <summary>Moves away (3 steps at most) when a monster is too close for the ranged spell.</summary>
    private async Task BackOffAsync()
    {
        if (_monsters.Count == 0 || _myCell < 0 || _monsters.Values.Min(m => Distance(_myCell, m)) >= MinRangedDistance)
        {
            return;
        }

        var occupied = _monsters.Values.Concat(_fightBlocked).Concat(_allies.Values).ToHashSet();
        if (_obstacles.TryGetValue(_mapId, out var learned))
        {
            occupied.UnionWith(learned);
        }

        occupied.Remove(_myCell);
        List<int>? bestPath = null;
        var bestScore = int.MaxValue;
        for (var cell = 0; cell < 560; cell++)
        {
            if (occupied.Contains(cell) || cell == _myCell || Distance(_myCell, cell) > 3)
            {
                continue;
            }

            var nearest = _monsters.Values.Min(m => Distance(cell, m));
            if (nearest < MinRangedDistance)
            {
                continue;
            }

            var score = Math.Abs(nearest - IdealDistance);
            if (score >= bestScore)
            {
                continue;
            }

            var path = Pathfinder.Find(WalkableNow(), occupied, _myCell, cell, true);
            if (path is { Count: > 0 and <= 3 })
            {
                bestScore = score;
                bestPath = path;
            }
        }

        if (bestPath is null)
        {
            return;
        }

        log("backing off to shoot from a distance");
        await WalkAsync(bestPath, 3);
    }

    /// <summary>Casts the kill spells on the monsters until nothing more can be cast; returns how many casts landed.</summary>
    private async Task<int> CastRoundAsync()
    {
        if (book is not null && _spells.Count > 0)
        {
            return await PlanRoundAsync();
        }

        var landed = 0;
        var failed = new HashSet<(int Spell, long Target)>();
        for (var casts = 0; casts < 12 && _monsters.Count > 0; casts++)
        {
            var done = false;
            foreach (var target in _monsters.OrderBy(m => Distance(_myCell, m.Value)).ToList())
            {
                // The 32445 arrow was only ever accepted from a distance; the 32450 one also point-blank.
                var spells = Distance(_myCell, target.Value) >= MinRangedDistance ? KillSpells : KillSpells.Reverse().ToArray();
                foreach (var spell in spells)
                {
                    // Both arrows can be cast once per turn (game data), so a second try would only be refused.
                    if (failed.Contains((spell, target.Key)) || !_monsters.ContainsKey(target.Key) || _castThisTurn.Contains(spell))
                    {
                        continue;
                    }

                    if (await CastAsync(spell, target.Value))
                    {
                        _castThisTurn.Add(spell);
                        done = true;
                        landed++;
                        break;
                    }

                    failed.Add((spell, target.Key));
                }

                if (done)
                {
                    break;
                }
            }

            if (!done)
            {
                break;
            }
        }

        return landed;
    }

    // Spells the server refused this turn because of the character's state (message 116, "Impossible dans votre état actuel").
    private readonly HashSet<int> _stateRefused = [];

    /// <summary>The turns each spell was refused that way since it last landed: from <see cref="StateRefusalsMost"/> on it is not tried again
    /// (21 Dec: 23750 refused 14 times out of 14, each time in place of a spell that works).</summary>
    private readonly Dictionary<int, int> _stateRefusals = [];
    private const int StateRefusalsMost = 3;

    private static bool IsStateRefusal(string name, IReadOnlyDictionary<string, object?> fields) =>
        name == "TextInformationMessage" && fields.GetValueOrDefault("msgId") is { } id && ToLong(id) == 116;

    private async Task<bool> CastAsync(int spell, int cell)
    {
        if (ArmsFull(spell))
        {
            _stateRefused.Add(spell);
            return false;
        }

        _castSpell = (spell, DateTime.UtcNow);
        await PaceAsync(1.0);
        var apBefore = _apLeft;
        await SendAsync("GameActionFightCastRequestMessage", new Dictionary<string, object?> { ["spellId"] = spell, ["cellId"] = cell });
        var cast = false;
        var stateRefusal = false;
        var paid = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(_token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            while (true)
            {
                var (name, fields) = await _events.Reader.ReadAsync(timeout.Token);
                Apply(name, fields);
                stateRefusal |= IsStateRefusal(name, fields);
                if (name == "GameActionFightNoSpellCastMessage")
                {
                    // "Impossible dans votre état actuel" comes with the refusal, before or just after it: the character's state forbids the
                    // spell, wherever it aims. Without this the bot tried it on every cell in turn (13 Dec, 14:30: Muspel refused 9 times).
                    stateRefusal = stateRefusal || await WaitAsync(IsStateRefusal, 0.4);
                    if (stateRefusal && _stateRefused.Add(spell))
                    {
                        if (!Carrying)
                        {
                            _stateRefusals[spell] = _stateRefusals.GetValueOrDefault(spell) + 1;
                        }

                        log($"spell {spell} refused in the character's present state: not cast again this turn");
                        SpellRefusedByState();
                    }

                    return false;
                }

                // The weapon is spell 0, and the game tells its blow by another message: without this the bot waited 5 s and thought it refused (24 Dec, 10:32).
                if (ToLong(fields.GetValueOrDefault("sourceId") ?? 0L) == _me && (spell == 0 ? name == "GameActionFightCloseCombatMessage" : name == "GameActionFightSpellCastMessage" && ToLong(fields["spellId"]) == spell))
                {
                    cast = true;
                    _stateRefusals.Remove(spell);
                    _stateRefusedInRow = 0;
                }

                if (cast && paid == 0 && name == "GameActionFightPointsVariationMessage" && ToLong(fields["sourceId"]) == _me && ToLong(fields["targetId"]) == _me && ToLong(fields["delta"]) < 0)
                {
                    // The first points the caster loses after its cast are the AP it paid.
                    paid = (int)-ToLong(fields["delta"]);
                }

                if (cast && name == "SequenceEndMessage")
                {
                    await Task.Delay(30, _token);
                    LearnApCost(spell, paid);
                    var cost = paid > 0 ? paid : LevelOf(spell) is { } level ? ApCost(spell, level) : 0;

                    // The characteristics sent with the cast may already count it: never take it off twice.
                    _apLeft = _apLeft == apBefore - (2 * cost) ? apBefore - cost : Math.Min(_apLeft, apBefore - cost);
                    return true;
                }
            }
        }
        catch (OperationCanceledException) when (!_token.IsCancellationRequested)
        {
            return cast;
        }
    }

    private Task SendAsync(string message, IReadOnlyDictionary<string, object?> values)
    {
        _lastSent = DateTime.UtcNow;
        var id = schemas.IdOf(message);

        // A turn can outlive its fight by a moment: what only exists in a fight must never be sent to the map.
        var inFight = _inFight || message.StartsWith("GameFight", StringComparison.Ordinal) || message.StartsWith("GameActionFight", StringComparison.Ordinal);
        return upstream.InjectAsync(id, schemas.EncodeBody(message, values), _me, inFight, _token);
    }
}

internal sealed partial class FightBot
{
    /// <summary>The client's side of the connection, to show it what the bot did (see <see cref="ShowMeToClientAsync"/>).</summary>
    internal ClientWriter? ToClient { get; set; }

    /// <summary>
    /// The character as the server last showed it to the client (the bytes of its GameRolePlayActorInformations), the map it is on, and where
    /// its cell is in those bytes.
    /// </summary>
    private (byte[] Bytes, long Map, int CellAt)? _myActor;

    /// <summary>Keeps the bytes of the character's own actor, from a message that holds them (see SchemaDecoder's "$raw").</summary>
    private void RememberMyActor(IReadOnlyDictionary<string, object?> message, IReadOnlyDictionary<string, object?> actor)
    {
        if (message.GetValueOrDefault("$raw") is not byte[] raw || actor.GetValueOrDefault("$at") is not int at || actor.GetValueOrDefault("$end") is not int end
            || actor["disposition"] is not IReadOnlyDictionary<string, object?> disposition || disposition.GetValueOrDefault("$at") is not int dispositionAt
            || end > raw.Length || at >= end)
        {
            return;
        }

        // The disposition starts with its type id (2 bytes), then the cell (a short): checked against the decoded cell before it is trusted.
        var cellAt = dispositionAt + 2 - at;
        var bytes = raw[at..end];
        if (cellAt + 2 > bytes.Length || (short)((bytes[cellAt] << 8) | bytes[cellAt + 1]) != ToLong(disposition["cellId"]))
        {
            return;
        }

        _myActor = (bytes, _mapId, cellAt);
    }

    /// <summary>
    /// The client does not draw a walk it did not ask for: after the bot's walk, it still shows the character on the old cell, and a click of the
    /// player then starts from there and is refused. Shows the character again, on <paramref name="cell"/>, to the client alone, with the
    /// message the server itself uses to show an actor; the server sees nothing.
    /// </summary>
    private async Task ShowMeToClientAsync(int cell)
    {
        if (ToClient is null || _myActor is not { } mine || mine.Map != _mapId || cell < 0)
        {
            return;
        }

        var bytes = (byte[])mine.Bytes.Clone();
        bytes[mine.CellAt] = (byte)(cell >> 8);
        bytes[mine.CellAt + 1] = (byte)cell;
        if (!await ToClient.SendAsync(schemas.IdOf("GameRolePlayShowActorMessage"), bytes, _token))
        {
            log("could not show the character's new cell to the client (the server kept talking)");
        }
    }
}
