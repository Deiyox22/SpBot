namespace A2B.Relay;

/// <summary>
/// The companions (« héros ») of a Zia account: up to several characters fight beside the main one, on the same connection. The server hands
/// each one's turn to the player with SlaveSwitchContextMessage, which brings its spells and its characteristics. Each gets a bot of its own,
/// fed with what the fight shows and started at its first turn; the main character's bot keeps the map.
/// </summary>
internal sealed class ZiaTeam(FightBot main, Func<long, (FightBot Bot, Action Stop)> start)
{
    private sealed class Hero(FightBot bot, Action stop)
    {
        public FightBot Bot { get; } = bot;

        public Action Stop { get; } = stop;

        /// <summary>The start of its turn, kept until its spells and characteristics of that turn are known.</summary>
        public IReadOnlyDictionary<string, object?>? Turn { get; set; }

        public bool Ready { get; set; }
    }

    private readonly Dictionary<long, Hero> _heroes = [];

    // The fight so far: a companion met at its first turn reads it from the beginning.
    private readonly List<(string Name, IReadOnlyDictionary<string, object?> Fields)> _fight = [];
    private readonly Dictionary<long, IReadOnlyDictionary<string, object?>> _fighters = [];
    private IReadOnlyDictionary<string, object?>? _map;
    private IReadOnlyDictionary<string, object?>? _turn;
    private long _me;
    private bool _fighting;

    /// <summary>How many companions have played.</summary>
    public int Count => _heroes.Count;

    private readonly Lock _gate = new();
    private IReadOnlyDictionary<string, object?>? _mine;

    public void OnServer(string name, IReadOnlyDictionary<string, object?> fields)
    {
        lock (_gate)
        {
            Read(name, fields);
        }
    }

    /// <summary>
    /// The main character's turn starts once the server says it may be played (GameFightTurnStartPlayingMessage): its points of the new turn
    /// come between the two. Should that message not come, the turn starts all the same.
    /// </summary>
    private void Hold(IReadOnlyDictionary<string, object?> turn)
    {
        _mine = turn;
        _ = Task.Delay(1500).ContinueWith(_ =>
        {
            lock (_gate)
            {
                if (ReferenceEquals(_mine, turn))
                {
                    PlayMine();
                }
            }
        }, TaskScheduler.Default);
    }

    private void PlayMine()
    {
        if (_mine is { } turn)
        {
            _mine = null;
            main.OnServer("GameFightTurnStartMessage", turn);
        }
    }

    /// <summary>The action and movement points (and the rest) as RefreshCharacterStatsMessage gives them on Alea at each turn.</summary>
    private static Dictionary<string, object?> Points(long id, IReadOnlyDictionary<string, object?> stats) => new()
    {
        ["fighterId"] = id, ["stats"] = new Dictionary<string, object?> { ["characteristics"] = new Dictionary<string, object?> { ["characteristics"] = stats.GetValueOrDefault("characteristics") } },
    };

    private void Read(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name == "CharacterSelectedSuccessMessage" && fields.GetValueOrDefault("infos") is IReadOnlyDictionary<string, object?> infos)
        {
            _me = Id(infos, "id");
        }

        if (name == "HeroPartyMembersMessage" && fields.GetValueOrDefault("members") is List<object?> members)
        {
            // The whole team, the main character included.
            main.Heroes = Math.Max(0, members.Count - 1);
        }

        if (name == "SlaveSwitchContextMessage" && Id(fields, "masterId") == _me && Id(fields, "slaveId") is var slave && slave > 0 && slave != _me)
        {
            // A character, not a creature of the fight (those have numbers below 0, and the main character's bot plays them).
            Give(slave, fields);
            return;
        }

        if (name == "GameFightTurnStartMessage" && Id(fields, "id") == _me && _me != 0)
        {
            Hold(fields);
        }
        else
        {
            main.OnServer(name, fields);
        }

        if (name == "CharacterStatsListMessage" && _me != 0 && fields.GetValueOrDefault("stats") is IReadOnlyDictionary<string, object?> mine)
        {
            main.OnServer("RefreshCharacterStatsMessage", Points(_me, mine));
        }

        if (name == "GameFightTurnStartPlayingMessage")
        {
            PlayMine();
        }
        else if (name is "GameFightEndMessage" or "GameFightTurnEndMessage")
        {
            _mine = null;
        }

        switch (name)
        {
            case "CurrentMapMessage":
                _map = fields;
                All(name, fields);
                return;
            case "GameFightStartingMessage":
                (_fighting, _turn) = (true, null);
                _fight.Clear();
                _fighters.Clear();
                break;
            case "GameFightShowFighterMessage" when fields.GetValueOrDefault("informations") is IReadOnlyDictionary<string, object?> fighter:
                _fighters[Id(fighter, "contextualId")] = fighter;
                break;
            case "GameFightTurnStartMessage":
                _turn = fields;
                if (_heroes.TryGetValue(Id(fields, "id"), out var next))
                {
                    next.Turn = fields;
                    Begin(next);
                    return;
                }

                break;
            case "GameFightTurnStartPlayingMessage" when _turn is not null && _heroes.TryGetValue(Id(_turn, "id"), out var playing):
                // Its turn may be played now, whether or not its characteristics were sent again.
                playing.Ready = true;
                Begin(playing);
                return;
            case "GameFightTurnEndMessage":
                _turn = null;
                if (_heroes.TryGetValue(Id(fields, "id"), out var done))
                {
                    (done.Turn, done.Ready) = (null, false);
                }

                break;
        }

        if (!_fighting || !OfTheFight(name))
        {
            return;
        }

        All(name, fields);
        if (name == "GameFightEndMessage")
        {
            _fighting = false;
            _fight.Clear();
        }
        else if (_fight.Count < 20_000)
        {
            _fight.Add((name, fields));
        }
    }

    public void Close()
    {
        foreach (var hero in _heroes.Values)
        {
            hero.Stop();
        }

        _heroes.Clear();
    }

    private static long Id(IReadOnlyDictionary<string, object?> fields, string key) => Convert.ToInt64(fields.GetValueOrDefault(key) ?? 0L, System.Globalization.CultureInfo.InvariantCulture);

    private static bool OfTheFight(string name) =>
        name.StartsWith("GameFight", StringComparison.Ordinal) || name.StartsWith("GameAction", StringComparison.Ordinal) || name.StartsWith("Challenge", StringComparison.Ordinal) || name.StartsWith("Sequence", StringComparison.Ordinal)
        || name is "GameEntitiesDispositionMessage" or "GameMapMovementMessage" or "GameMapNoMovementMessage" or "RefreshCharacterStatsMessage" or "UpdateSpellModifierMessage" or "SlaveSwitchContextMessage" or "TextInformationMessage";

    private void All(string name, IReadOnlyDictionary<string, object?> fields)
    {
        foreach (var (id, hero) in _heroes)
        {
            // Whose walk was refused is not said: the one whose turn it is.
            if (name == "GameMapNoMovementMessage" && (_turn is null || Id(_turn, "id") != id))
            {
                continue;
            }

            hero.Bot.OnServer(name, fields);
        }
    }

    private static void Begin(Hero hero)
    {
        if (hero is { Ready: true, Turn: { } turn })
        {
            (hero.Turn, hero.Ready) = (null, false);
            hero.Bot.OnServer("GameFightTurnStartMessage", turn);
        }
    }

    /// <summary>The player may play this companion: what it is, what it casts, then its turn if it is under way.</summary>
    private void Give(long id, IReadOnlyDictionary<string, object?> fields)
    {
        var known = _heroes.TryGetValue(id, out var hero);
        if (hero is null)
        {
            var (bot, stop) = start(id);
            _heroes[id] = hero = new Hero(bot, stop);
            var shown = _fighters.GetValueOrDefault(id);
            bot.OnServer("CharacterSelectedSuccessMessage", new Dictionary<string, object?>
            {
                ["infos"] = new Dictionary<string, object?>
                {
                    ["id"] = id, ["name"] = shown?.GetValueOrDefault("name") ?? "Compagnon", ["level"] = shown?.GetValueOrDefault("level") ?? 1L,
                    ["breed"] = shown?.GetValueOrDefault("breed") ?? 0L, ["sex"] = shown?.GetValueOrDefault("sex") ?? false,
                },
            });
            if (_map is not null)
            {
                bot.OnServer("CurrentMapMessage", _map);
            }
        }

        hero.Bot.OnServer("SpellListMessage", new Dictionary<string, object?> { ["spells"] = fields.GetValueOrDefault("slaveSpells") ?? new List<object?>() });
        if (!known)
        {
            foreach (var (name, past) in _fight)
            {
                // The turns gone by are over: only the one under way counts, given below.
                if (name is not "GameFightTurnStartMessage")
                {
                    hero.Bot.OnServer(name, past);
                }
            }

            if (_turn is not null && Id(_turn, "id") == id)
            {
                hero.Turn = _turn;
            }
        }

        if (fields.GetValueOrDefault("slaveStats") is IReadOnlyDictionary<string, object?> stats)
        {
            hero.Bot.OnServer("CharacterStatsListMessage", new Dictionary<string, object?> { ["stats"] = stats });
            hero.Bot.OnServer("RefreshCharacterStatsMessage", Points(id, stats));
        }

        hero.Ready = true;
        Begin(hero);
    }
}
