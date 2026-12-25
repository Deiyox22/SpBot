using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using A2B.Protocol;
using A2B.Relay;
using SpBot.Client;

// SpBot.Client                      opens the client's window
// SpBot.Client --page               only serves the page (http://localhost:5090)
// SpBot.Client --essai 6 c0         the bot plays that recorded fight 6 times as fast as it can, then the result in essai-c0.txt
// --donnees <folder>                the engine's data folder, when it is not above the program
const string Address = "http://localhost:5090/";
var given = Array.IndexOf(args, "--donnees");
var trial = Array.IndexOf(args, "--essai");

// Each trial has its own folder: several can run together, and beside the window.
var data = Path.Combine(AppContext.BaseDirectory, trial < 0 ? "monde" : $"monde-essai-{Environment.ProcessId}");
if (trial < 0 && await AnswersAsync())
{
    // Already open: another window on the same ground.
    Open();
    return 0;
}

if (World.Source(given >= 0 ? args[given + 1] : null) is not { } source)
{
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "erreur.txt"), "Le dossier engine/data de SpBot est introuvable.");
    return 2;
}

World.Copy(source, data);
BotHub.DataDir = data;
World.Load(source, data);
if (World.Scenes.Length == 0)
{
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, "erreur.txt"), "Aucun combat enregistré utilisable (cartes d'Alea introuvables, ou pas encore de combat).");
    return 3;
}

var schema = Path.Combine(data, "schema.json");
using (var from = typeof(Game).Assembly.GetManifestResourceStream("schema.json")!)
using (var to = File.Create(schema))
{
    from.CopyTo(to);
}

var schemas = SchemaDecoder.Load(schema);
var link = new Link(schemas, World.Maps, data, World.Leader);
var mate = new Link(schemas, World.Maps, data, World.Mate, link);
using var stop = new CancellationTokenSource();
link.Slot.Settings.Paused = true;
mate.Slot.Settings.Paused = false;
var game = new Game([link, mate], trial >= 0 ? int.TryParse(Environment.GetEnvironmentVariable("SPBOT_ESSAI_GRAINE"), out var seed) ? seed : 7 : null);
_ = link.Bot.RunAsync(stop.Token);
_ = mate.Bot.RunAsync(stop.Token);
game.Enter();
for (var i = 0; i < 100 && (link.Slot.Name != World.Team[0].Name || mate.Slot.Name != World.Team[1].Name); i++)
{
    await Task.Delay(30);
}

mate.Slot.Settings.Mode = "farm"; mate.Slot.Settings.Mule = Environment.GetEnvironmentVariable("SPBOT_ESSAI_MULE") == "1"; // Deix passes its turns, until Deixa is dead
mate.Slot.Settings.Paused = false;
link.Slot.Settings.Mode = "farm";
link.Slot.Settings.Risk = 0;
link.Slot.Settings.StopLosses = 0;
if (trial >= 0)
{
    var (count, place) = (int.Parse(args[trial + 1]), args[trial + 2]);
    game.Speed(20);
    link.Slot.SetPaused(false);
    link.Slot.Wake?.Invoke();
    game.Go(place);
    var clock = Stopwatch.StartNew();
    while (game.Wins + game.Losses < count && clock.Elapsed < TimeSpan.FromSeconds(100))
    {
        await Task.Delay(50);
    }

    var report = $"{place} {World.Scenes.First(s => s.Key == place).Name}: {game.Wins} gagnés, {game.Losses} perdus, {game.Refused} demandes refusées, {clock.Elapsed.TotalSeconds:0} s, {game.Healing}\n" + string.Join('\n', game.Wrong.GroupBy(w => w).Select(g => $"  {g.Count()} x {g.Key}"));
    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, $"essai-{place}{(Environment.GetEnvironmentVariable("SPBOT_ESSAI_STYLE") is { Length: > 0 } style ? "-style" + style.Replace(',', '_') : string.Empty)}{(Environment.GetEnvironmentVariable("SPBOT_ESSAI_SAUT") == "0" ? "-sanssaut" : string.Empty)}{(given >= 0 ? "-autre" : string.Empty)}{(Environment.GetEnvironmentVariable("SPBOT_ESSAI_SOIN") is { Length: > 0 } heal ? "-soin" + heal : string.Empty)}.txt"), report + "\n\nCombat :\n" + string.Join('\n', game.Story) + "\n\nJournal :\n" + string.Join('\n', link.Journal().Concat(mate.Journal().Select(l => l + "   [Deix]")).Order()));
    stop.Cancel();
    try
    {
        Directory.Delete(data, true);
    }
    catch (Exception e) when (e is IOException or UnauthorizedAccessException)
    {
        Console.WriteLine($"{data} n'a pas pu être supprimé : {e.Message}");
    }

    return game.Wins + game.Losses >= count && game.Refused == 0 ? 0 : 1;
}

game.Speed(1);
link.Slot.SetPaused(false);
link.Slot.Wake?.Invoke();
game.Go(World.Scenes[0].Key);
using var http = new HttpListener();
http.Prefixes.Add(Address);
http.Start();
_ = Task.Run(async () =>
{
    while (true)
    {
        game.Mind();
        await Task.Delay(120);
    }
});
if (!args.Contains("--page"))
{
    Open();
}

while (true)
{
    var ask = await http.GetContextAsync();
    _ = Task.Run(() => ServeAsync(ask));
}

async Task ServeAsync(HttpListenerContext ask)
{
    try
    {
        var path = ask.Request.Url!.AbsolutePath;
        if (path == "/suite")
        {
            ask.Response.ContentType = "text/event-stream";
            ask.Response.Headers["Cache-Control"] = "no-store";
            ask.Response.SendChunked = true;
            var (id, lines) = game.Watch();
            try
            {
                while (true)
                {
                    // A line now and then even when nothing happens: a closed window is noticed that way.
                    var line = lines.TryTake(out var next, 5000) ? "data: " + next + "\n\n" : ": \n\n";
                    await ask.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(line));
                    await ask.Response.OutputStream.FlushAsync();
                }
            }
            finally
            {
                game.Unwatch(id);
            }
        }

        if (path == "/demande" && ask.Request.HttpMethod == "POST")
        {
            // Only the client's own page may ask: another site open in the browser may not.
            if (ask.Request.Headers["Origin"] is { } origin && origin + "/" != Address)
            {
                ask.Response.StatusCode = 403;
            }
            else
            {
                using var body = await JsonDocument.ParseAsync(ask.Request.InputStream);
                game.Command(body.RootElement);
                ask.Response.StatusCode = 204;
            }
        }
        else if (path == "/journal")
        {
            ask.Response.ContentType = "text/plain; charset=utf-8";
            await ask.Response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(string.Join('\n', link.Journal().Concat(mate.Journal().Select(l => l + "   [Deix]")).Order())));
        }
        else if (path.Split('/') is [_, "map" or "monstre" or "petit" or "heros" or "sort", var number] && long.TryParse(number, out var wanted))
        {
            if (await Pictures.FindAsync(path.Split('/')[1], wanted) is { } picture)
            {
                ask.Response.ContentType = picture is [0xFF, ..] ? "image/jpeg" : picture is [0x89, ..] ? "image/png" : "image/webp";
                ask.Response.Headers["Cache-Control"] = "max-age=3600";
                await ask.Response.OutputStream.WriteAsync(picture);
            }
            else
            {
                ask.Response.StatusCode = 404;
            }
        }
        else if (path == "/")
        {
            ask.Response.ContentType = "text/html; charset=utf-8";
            ask.Response.Headers["Cache-Control"] = "no-store";
            using var page = typeof(Game).Assembly.GetManifestResourceStream("client.html")!;
            await page.CopyToAsync(ask.Response.OutputStream);
        }
        else
        {
            ask.Response.StatusCode = 404;
        }

        ask.Response.Close();
    }
    catch (Exception e) when (e is HttpListenerException or IOException or JsonException or ObjectDisposedException or KeyNotFoundException or InvalidOperationException)
    {
        ask.Response.Abort();
    }
}

static async Task<bool> AnswersAsync()
{
    try
    {
        using var web = new HttpClient { Timeout = TimeSpan.FromSeconds(1) };
        return (await web.GetStringAsync(Address)).Contains("SpBot", StringComparison.Ordinal);
    }
    catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
    {
        return false;
    }
}

static void Open()
{
    // Its own window when Edge is there, else the usual browser.
    var edge = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Microsoft", "Edge", "Application", "msedge.exe");
    Process.Start(File.Exists(edge) ? new ProcessStartInfo(edge, $"--app={Address} --window-size=1360,860") : new ProcessStartInfo(Address) { UseShellExecute = true });
}
