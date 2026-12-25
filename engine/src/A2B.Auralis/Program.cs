using System.Net.Sockets;
using System.Text;
using A2B.Auralis;
using A2B.Protocol;
using A2B.Relay;
using Dofus.Game;

// Usage: A2B.Auralis <data-dir>. Listens to Auralis on the way (hosts file: 127.0.0.1 jeu.play-auralis.com); see Relay.cs.
Console.OutputEncoding = Encoding.UTF8;
var folder = Path.Combine(args.Length > 0 ? args[0] : "data", "auralis");
Directory.CreateDirectory(folder);
var path = Path.Combine(folder, "recording.log");
if (File.Exists(path))
{
    File.Move(path, path + ".old", true);
}

// Private, as the other games' recordings: it stays on this computer.
using var recording = TextWriter.Synchronized(new StreamWriter(path, false, new UTF8Encoding(false)) { AutoFlush = true });
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };

void Say(string text) => Console.WriteLine($"{DateTime.Now:HH:mm:ss} {text}");

void Show(string tag, bool fromClient, Seen message)
{
    recording.WriteLine($"{DateTime.Now:HH:mm:ss.fff} [{tag}] {(fromClient ? "->" : "<-")} {message.Kind} {message.Name} {message.Text}");
    var news = message.Name switch
    {
        "CharacterSelectionEvent" => "personnage en jeu",
        "MapCurrentEvent" when message.Body is { } map => "carte " + map.Descriptor.FindFieldByName("map_id").Accessor.GetValue(map),
        "FightStartingEvent" => "combat",
        "FightEndEvent" => "fin du combat",
        _ => null,
    };
    if (news is not null)
    {
        Say($"[{tag}] {news}");
    }
}

Say($"Auralis : {Messages.Count} messages connus");

// The engine: its data for this game (tools/AuralisData), the message list it speaks in, and its page, on a port of its own.
var home = args.Length > 0 ? args[0] : "data";
Players? players = null;
if (File.Exists(Path.Combine(folder, "zia-maps.json")))
{
    BotHub.DataDir = folder;
    BotHub.UiDir = Path.Combine(home, "..", "ui");
    CloudLink.Home = home;
    ServerProfile.Use("Auralis", "zia", home, null);
    players = new Players(SchemaDecoder.Load(Path.Combine(home, "alea-schema.json")), new MapStore(), SpellBook.Load(Path.Combine(folder, "alea-spells.json")));
    _ = WebUi.RunAsync(int.TryParse(Environment.GetEnvironmentVariable("A2B_UI_PORT"), out var port) ? port : 5054, stop.Token);
    _ = ServerSeat.RunAsync(stop.Token);
    if (Environment.GetEnvironmentVariable("A2B_CLOUD_AS") is { Length: > 0 })
    {
        // Only as a PC of its own on the site: with the first relay's link, it would take Alea's place there.
        _ = CloudLink.RunAsync(stop.Token);
    }
}
else
{
    Say("Auralis : pas de données, j'écoute seulement");
}

try
{
    await new A2B.Auralis.Relay(Say, Show) { Resolve = A2B.Auralis.Dns.ResolveAsync, Follow = players }.RunAsync(stop.Token);
}
catch (OperationCanceledException)
{
}
catch (SocketException e)
{
    Say("un port est déjà pris par un autre programme : " + e.Message);
    return 1;
}

return 0;
