using A2B.Protocol;

namespace A2B.Relay;

/// <summary>One of the Zia servers: its name, its data folder (made by tools/ZiaData) and its number in the address the client connects to.</summary>
internal sealed record ZiaGame(string Name, string Folder, int[] Worlds)
{
    public static readonly ZiaGame MultiZia = new("MultiZia", "multizia", [99]);
    public static readonly ZiaGame RetroZia = new("RetroZia", "zia", [36, 98]);

    /// <summary>The server of a connection, from its address ("/ws/world/99"); null when it is neither.</summary>
    public static ZiaGame? At(string path) => int.TryParse(path.Split('/')[^1], out var world) ? new[] { MultiZia, RetroZia }.FirstOrDefault(g => g.Worlds.Contains(world)) : null;

    /// <summary>The server last played on: the app offers one choice for both, and the bot starts with that one's data.</summary>
    public static ZiaGame Last(string dataDir)
    {
        try
        {
            return File.ReadAllText(LastFile(dataDir)).Trim() == RetroZia.Folder ? RetroZia : MultiZia;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return MultiZia;
        }
    }

    public void Remember(string dataDir)
    {
        try
        {
            File.WriteAllText(LastFile(dataDir), Folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Console.WriteLine($"{Name}: not remembered as the last server: {e.Message}");
        }
    }

    private static string LastFile(string dataDir) => Path.Combine(dataDir, "zia-last.txt");
}

/// <summary>
/// The characters played on a Zia server, shown in the app as Alea's are: the server's messages have the same names and fields (checked by
/// tools/ZiaTest fields), so the same bot plays them, with the few messages ZiaUplink.cs lets through. The companions have their own (ZiaTeam.cs).
/// </summary>
internal sealed class ZiaPlayers(ZiaGame game, SchemaDecoder schemas, MapStore maps, SpellBook book)
{
    public ZiaGame Game => game;

    /// <summary>A character enters the game; null, and why, when it is on the other Zia server (the data would be wrong).</summary>
    public Player? Open(string tag, string path, ZiaUplink uplink, CancellationToken token, out string problem)
    {
        problem = string.Empty;
        if (int.TryParse(path.Split('/')[^1], out var world) && !game.Worlds.Contains(world))
        {
            var other = ZiaGame.At(path)?.Name ?? $"le serveur {world}";
            problem = $"tu joues sur {other}, mais A2B est ouvert sur {game.Name} ; ferme A2B et choisis le bon serveur";
            return null;
        }

        return new Player(tag, uplink, schemas, maps, book, token);
    }

    internal sealed class Player
    {
        private readonly string _tag;
        private readonly SchemaDecoder _schemas;
        private readonly FightBot _bot;
        private readonly ZiaTeam _team;
        private readonly CancellationTokenSource _stop;

        public Player(string tag, ZiaUplink uplink, SchemaDecoder schemas, MapStore maps, SpellBook book, CancellationToken token)
        {
            (_tag, _schemas, _stop) = (tag, schemas, CancellationTokenSource.CreateLinkedTokenSource(token));
            var slot = BotHub.Open(tag, orders: true);
            slot.Settings.Paused = true;
            slot.Settings.Mode = "farm";
            var upstream = new Upstream(uplink, schemas.IdOf("GameMapMovementRequestMessage"))
            {
                ClientConfirms = true,
                Held = uplink.Stopped,
                // Each message the bot itself sends, apart from the game's own (which pass through as "->" lines).
                Sent = (id, actor) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] SENT {schemas.NameOf(id)} ({id}) for {actor}"),
            };
            _bot = new FightBot(schemas, upstream, maps, book, Path.Combine(BotHub.DataDir, "learned.json"), text =>
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] BOT {text}");
                slot.Log(text);
            }, 1, slot);
            uplink.Plays = () => !slot.Settings.Paused;
            _team = new ZiaTeam(_bot, id =>
            {
                var name = $"{tag}-h{id}";
                var own = BotHub.Open(name);
                own.Name = "Compagnon";
                own.IsCompanion = true;
                own.Settings.Paused = false;
                own.Settings.Mode = "farm";
                (own.Settings.HumanPace, own.Settings.PaceMs) = (slot.Settings.HumanPace, slot.Settings.PaceMs);
                var hero = new FightBot(schemas, upstream, maps, book, Path.Combine(BotHub.DataDir, "learned.json"), text =>
                {
                    Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{name}] BOT {text}");
                    own.Log(text);
                }, 1, own, id, slot);
                var end = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
                _ = hero.RunAsync(end.Token);
                Console.WriteLine($"[{tag}] companion {id} plays");
                return (hero, () =>
                {
                    end.Cancel();
                    BotHub.Close(name);
                });
            });
            _ = _bot.RunAsync(_stop.Token);
        }

        /// <summary>A message went by, read as <paramref name="json"/> (null when it could not be). Following must never cut the game.</summary>
        public void Take(bool fromClient, string name, ReadOnlyMemory<byte> body, string? json)
        {
            try
            {
                if (fromClient)
                {
                    _bot.OnClient(name, body);
                }
                else if (json is not null && ZiaProtocol.Fields(json, _schemas) is { } fields)
                {
                    _team.OnServer(name, fields);
                }
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.WriteLine($"[{_tag}] {name} not followed: {e.Message}");
            }
        }

        /// <summary>A message of the server's, already read (tools/ZiaTest).</summary>
        internal void Give(string name, IReadOnlyDictionary<string, object?> fields) => _team.OnServer(name, fields);

        public void Close()
        {
            _team.Close();
            _stop.Cancel();
            BotHub.Close(_tag);
        }
    }
}
