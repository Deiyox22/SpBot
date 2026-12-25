using A2B.Protocol;
using A2B.Relay;
using Google.Protobuf;

namespace A2B.Auralis;

/// <summary>The characters played on Auralis: SpBot's own engine, told what the server says by <see cref="Translator"/>. Each starts stopped.</summary>
internal sealed class Players(SchemaDecoder schemas, MapStore maps, SpellBook book)
{
    public SchemaDecoder Schemas => schemas;

    public Player Open(string tag, Uplink uplink, CancellationToken token) => new(tag, uplink, schemas, maps, book, token);

    internal sealed class Player : IDisposable
    {
        private readonly string _tag;
        private readonly Uplink _uplink;
        private readonly FightBot _bot;
        private readonly SchemaDecoder _schemas;
        private readonly Translator _translator = new();
        private readonly CancellationTokenSource _stop;

        public Player(string tag, Uplink uplink, SchemaDecoder schemas, MapStore maps, SpellBook book, CancellationToken token)
        {
            (_tag, _uplink, _schemas, _stop) = (tag, uplink, schemas, CancellationTokenSource.CreateLinkedTokenSource(token));
            Slot = BotHub.Open(tag, orders: true);
            Slot.Settings.Paused = true;
            Slot.Settings.Mode = "farm";
            Slot.Settings.RaiseStat = -1;
            var upstream = new Upstream(uplink, schemas.IdOf("GameMapMovementRequestMessage"))
            {
                // As the Dofus 3 client does: it draws every walk of its character and confirms it by itself.
                ClientConfirms = true,
                Sent = (id, actor) => Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] SENT {schemas.NameOf(id)} for {actor}"),
            };
            _bot = new FightBot(schemas, upstream, maps, book, Path.Combine(BotHub.DataDir, "learned.json"), text =>
            {
                Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] BOT {text}");
                Slot.Log(text);
            }, 1, Slot);
            _ = _bot.RunAsync(_stop.Token);
        }

        public BotHub.Slot Slot { get; }

        /// <summary>A message went by. Following must never cut the game.</summary>
        public void Take(bool fromClient, IMessage message)
        {
            try
            {
                if (fromClient)
                {
                    if (Translator.Client(message) is var (name, fields))
                    {
                        _bot.OnClient(name, _schemas.EncodeBody(name, fields));
                    }

                    return;
                }

                foreach (var (told, content) in _translator.Read(message))
                {
                    _bot.OnServer(told, content);
                }

                _uplink.Character = _translator.Me;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.WriteLine($"[{_tag}] {message.Descriptor.Name} not followed: {e.GetType().Name} {e.Message}");
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            BotHub.Close(_tag);
        }
    }
}
