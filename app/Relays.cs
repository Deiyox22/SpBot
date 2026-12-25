using System.Diagnostics;

namespace SpBot.App;

/// <summary>
/// The relays (the bot's engine, in SpBot\engine): Alea on 5050, Zia on 5052 and, where it is there, Auralis on 5054 (its own program), started without a window and on their own:
/// they can outlive the app (<see cref="AlwaysOn"/>), and one that stops by itself is started again three seconds later.
/// A relay that already answers is used as it is; one that is not SpBot's (the A2B app open) is never stopped.
/// </summary>
internal sealed class Relays
{
    public static readonly int Alea = Port("SPBOT_PORT_ALEA", 5050);
    public static readonly int Zia = Port("SPBOT_PORT_ZIA", 5052);
    public static readonly int Auralis = Port("SPBOT_PORT_AURALIS", 5054);
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(2) };
    private Process? _build;

    public Relays(string root) => Root = root;

    /// <summary>The engine folder: src\A2B.Relay (from the source) or relay\A2B.Relay.exe (installed).</summary>
    public string Root { get; }

    /// <summary>Whether this SpBot plays Auralis: its program and its data are there (not in the installed version yet).</summary>
    public bool HasAuralis => File.Exists(Path.Combine(Root, "data", "auralis", "zia-maps.json"))
        && (Directory.Exists(Path.Combine(Root, "src", "A2B.Auralis")) || File.Exists(Path.Combine(Root, "relay", "A2B.Auralis.exe")));

    public IReadOnlyDictionary<int, string> Names
    {
        get
        {
            var names = new Dictionary<int, string> { [Alea] = "Relais Alea", [Zia] = "Relais Zia" };
            if (HasAuralis)
            {
                names[Auralis] = "Relais Auralis";
            }

            return names;
        }
    }

    /// <summary>Whether SpBot's own relays run (then the hosts file is SpBot's to set too).</summary>
    public bool Owns
    {
        get
        {
            var mine = Mine("A2B.Relay");
            mine.ForEach(p => p.Dispose());
            return mine.Count > 0;
        }
    }

    /// <summary>Whether the bot's code changed since the relays now running were built: they take it when they are started again.</summary>
    public bool Old => FromSource && ((Owns && !Built("A2B.Relay")) || (HasAuralis && Listens(Auralis) && !Built("A2B.Auralis")));

    /// <summary>The SpBot folder (the one holding web/), from where the app runs: SpBot\app\bin\… when built from the source.</summary>
    public static string Home()
    {
        if (Environment.GetEnvironmentVariable("SPBOT_HOME") is { Length: > 0 } home)
        {
            return home;
        }

        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "web", "index.html")))
        {
            folder = folder.Parent;
        }

        return folder?.FullName ?? AppContext.BaseDirectory;
    }

    /// <summary>The bot's engine lives in SpBot\engine (its code or relay\A2B.Relay.exe once installed, its data and logs); before the switch it was the A2B folder beside SpBot.</summary>
    public static string Find(string home)
    {
        var engine = Path.Combine(home, "engine");
        return Environment.GetEnvironmentVariable("SPBOT_RELAY_ROOT") ?? (Directory.Exists(engine) ? engine : Path.Combine(Path.GetDirectoryName(home)!, "A2B"));
    }

    private static int Port(string name, int usual) => int.TryParse(Environment.GetEnvironmentVariable(name), out var port) ? port : usual;

    /// <summary>The relays that run from this engine folder, whoever started them.</summary>
    private List<Process> Mine(params string[] programs)
    {
        var folder = Path.GetFullPath(Root) + Path.DirectorySeparatorChar;
        var mine = new List<Process>();
        foreach (var process in programs.SelectMany(Process.GetProcessesByName))
        {
            try
            {
                if (process.MainModule?.FileName.StartsWith(folder, StringComparison.OrdinalIgnoreCase) == true)
                {
                    mine.Add(process);
                    continue;
                }
            }
            catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }

            process.Dispose();
        }

        return mine;
    }

    /// <summary>Whether something listens there: known at once, where asking a closed port takes Windows about two seconds.</summary>
    public static bool Listens(int port) =>
        System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(l => l.Port == port);

    public static async Task<bool> AnswersAsync(int port)
    {
        if (!Listens(port))
        {
            return false;
        }

        try
        {
            using var answer = await Client.GetAsync($"http://localhost:{port}/api/server");
            return answer.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            return false;
        }
    }

    /// <summary>Starts what does not run yet (built from the source if needed). Says where it is; false when Alea and Zia could not.</summary>
    public async Task<bool> EnsureAsync(Action<string> say)
    {
        var done = await EnsureMainAsync(say);
        if (done && HasAuralis && !await AnswersAsync(Auralis) && await StartAuralisAsync(say) is { } why)
        {
            // The other games do not wait for it.
            say(why);
        }

        return done;
    }

    /// <summary>Whether Auralis can go through SpBot now.</summary>
    public async Task<bool> PlaysAuralisAsync() => HasAuralis && await AnswersAsync(Auralis);

    /// <summary>Auralis's relay. Null when it answers, else what went wrong.</summary>
    private async Task<string?> StartAuralisAsync(Action<string> say)
    {
        if (FromSource && !Built("A2B.Auralis"))
        {
            say("Préparation d'Auralis (son code a changé)…");
            if (!await BuildAsync("A2B.Auralis"))
            {
                return "Auralis n'a pas pu être préparé : voir engine\\logs\\spbot-relay-build.log dans le dossier de SpBot.";
            }
        }

        say("Démarrage du relais Auralis…");
        Start(Auralis);
        for (var i = 0; i < 100; i++)
        {
            await Task.Delay(200);
            if (await AnswersAsync(Auralis))
            {
                say("Relais lancés par SpBot.");
                return null;
            }
        }

        return "Le relais Auralis n'a pas démarré : voir engine\\logs\\spbot-relay-auralis.log dans le dossier de SpBot.";
    }

    private async Task<bool> EnsureMainAsync(Action<string> say)
    {
        var alea = await AnswersAsync(Alea);
        var zia = await AnswersAsync(Zia);
        if (alea && zia)
        {
            return Said(true, Owns ? "Le bot tournait déjà en arrière-plan." : "Relais déjà lancés (app A2B ouverte) : SpBot s'en sert.");
        }

        if (NeedsA2BData)
        {
            // A2B just closed: its second relay may still answer for a moment. Its files are only taken once both are gone
            // (started without data, the relay stops at once).
            for (var i = 0; i < 15 && (alea || zia); i++)
            {
                say("A2B se ferme…");
                await Task.Delay(1000);
                alea = await AnswersAsync(Alea);
                zia = await AnswersAsync(Zia);
            }

            if (alea || zia)
            {
                return Said(false, "A2B est encore ouvert : ferme-le, puis relance SpBot pour reprendre tes personnages.");
            }

            say("Reprise des données d'A2B…");
            say(await Task.Run(TakeA2BData));
        }

        if (!alea && !zia && FromSource && !Built("A2B.Relay"))
        {
            say("Préparation du bot (son code a changé)…");
            if (!await BuildAsync("A2B.Relay"))
            {
                return Said(false, "Le bot n'a pas pu être préparé : voir engine\\logs\\spbot-relay-build.log dans le dossier de SpBot.");
            }
        }

        if (!alea)
        {
            say("Démarrage du relais Alea…");
            Start(Alea);
        }

        if (!zia)
        {
            Start(Zia);
        }

        for (var i = 0; i < 225 && !alea && !await AnswersAsync(Alea); i++)
        {
            await Task.Delay(200);
        }

        return await AnswersAsync(Alea)
            ? Said(true, "Relais lancés par SpBot.")
            : Said(false, "Le relais Alea n'a pas démarré : voir engine\\logs\\spbot-relay-alea.log dans le dossier de SpBot.");

        bool Said(bool done, string text)
        {
            say(text);
            return done;
        }
    }

    /// <summary>Stops SpBot's own relays, whoever started them, and no other.</summary>
    public void StopOwn()
    {
        // First what would start them again.
        foreach (var mark in Marks("*"))
        {
            File.Delete(mark);
        }

        if (_build is { } build)
        {
            Kill(build);
        }

        foreach (var process in Mine("A2B.Relay", "A2B.Auralis"))
        {
            Kill(process);
            process.Dispose();
        }
    }

    private static void Kill(Process process)
    {
        try
        {
            process.Kill(true);
            process.WaitForExit(5000);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or AggregateException)
        {
        }
    }

    /// <summary>One file a relay started: without it, the relay is not started again when it stops.</summary>
    private string[] Marks(string port)
    {
        var logs = Path.Combine(Root, "logs");
        return Directory.Exists(logs) ? Directory.GetFiles(logs, $"relais-{port}-*.on") : [];
    }

    /// <summary>
    /// The first time the engine starts from SpBot\engine, with no relay running (the A2B app closed): A2B's data is
    /// copied in (the player's files, and what the bot learned), so the characters, settings, history and what the bot learned carry on. A2B's folder is left as it is, as a backup.
    /// </summary>
    private string TakeA2BData()
    {
        try
        {
            Copy(Path.Combine(OldA2B, "data"), Path.Combine(Root, "data"));
            File.WriteAllText(Marker, DateTime.Now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            return "Données d'A2B reprises (personnages, réglages, historique).";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "Données d'A2B pas reprises : " + e.Message;
        }
    }

    private string Marker => Path.Combine(Root, "data", ".depuis-a2b");

    /// <summary>The A2B folder beside SpBot's.</summary>
    private string OldA2B => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(Root))!)!, "A2B");

    private bool NeedsA2BData => !File.Exists(Marker) && Directory.Exists(Path.Combine(OldA2B, "data")) && OldA2B != Path.GetFullPath(Root);

    /// <summary>What the bot keeps learning: A2B's copy wins over the one SpBot came with.</summary>
    private static readonly HashSet<string> Learned = new(StringComparer.OrdinalIgnoreCase) { "learned.json", "map-links.json", "ground.json", "calibration.json", "harvest-learned.json", "exit-doors.json", "monster-hits.json", "npc-maps.json", "npc-dungeons.json" };

    /// <summary>Copies A2B's files that SpBot does not have (the player's characters, settings, history) and what the bot learned; the game's tables SpBot came with stay.</summary>
    private static void Copy(string from, string to)
    {
        if (!Directory.Exists(from))
        {
            return;
        }

        Directory.CreateDirectory(to);
        foreach (var file in Directory.GetFiles(from))
        {
            var target = Path.Combine(to, Path.GetFileName(file));
            if (!File.Exists(target) || Learned.Contains(Path.GetFileName(file)))
            {
                File.Copy(file, target, true);
            }
        }

        foreach (var dir in Directory.GetDirectories(from))
        {
            Copy(dir, Path.Combine(to, Path.GetFileName(dir)));
        }
    }

    private bool FromSource => Directory.Exists(Path.Combine(Root, "src", "A2B.Relay"));

    /// <summary>Where a program's source is built, from the engine folder.</summary>
    private static string Output(string project) => $"src\\{project}\\bin\\Debug\\net10.0\\{project}.exe";

    /// <summary>Says when the source was last built: built again only once a file is newer (it took ten seconds at each start).</summary>
    private string Stamp(string project) => Path.Combine(Root, "src", project, "bin", ".spbot-built");

    private bool Built(string project)
    {
        if (!File.Exists(Stamp(project)) || !File.Exists(Path.Combine(Root, Output(project))))
        {
            return false;
        }

        // Auralis holds the engine's code too; the others hold nothing of Auralis.
        var other = project == "A2B.Relay" ? "A2B.Auralis" : null;
        var at = File.GetLastWriteTimeUtc(Stamp(project));
        var source = Path.Combine(Root, "src");
        return Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories)
            .Where(f => !Path.GetRelativePath(source, f).Split(Path.DirectorySeparatorChar).Any(p => p is "bin" or "obj" || p == other))
            .All(f => File.GetLastWriteTimeUtc(f) < at);
    }

    private async Task<bool> BuildAsync(string project)
    {
        // A file changed while it builds is newer than the build: the next start takes it.
        var began = DateTime.UtcNow;
        Directory.CreateDirectory(Path.Combine(Root, "logs"));
        var start = new ProcessStartInfo("cmd.exe", $"/c \"dotnet build src\\{project} -v q --nologo -p:NuGetAudit=false >logs\\spbot-relay-build.log 2>&1\"") { WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true };
        if (Process.Start(start) is not { } build)
        {
            return false;
        }

        // Stopped with the relays when the app is closed meanwhile.
        _build = build;
        await build.WaitForExitAsync();
        _build = null;
        if (build.ExitCode != 0)
        {
            return false;
        }

        await File.WriteAllTextAsync(Stamp(project), string.Empty);
        File.SetLastWriteTimeUtc(Stamp(project), began);
        return true;
    }

    private void Start(int port)
    {
        var game = port == Auralis ? "auralis" : port == Zia ? "zia" : "alea";
        var log = $"spbot-relay-{game}.log";
        var project = port == Auralis ? "A2B.Auralis" : "A2B.Relay";
        Directory.CreateDirectory(Path.Combine(Root, "logs"));
        foreach (var old in Marks(port.ToString(System.Globalization.CultureInfo.InvariantCulture)))
        {
            File.Delete(old);
        }

        // Started again when it stops by itself, for as long as its mark is there; the log of the time before is kept beside.
        var mark = $"logs\\relais-{port}-{Guid.NewGuid():N}.on";
        File.WriteAllText(Path.Combine(Root, mark), string.Empty);
        var relay = (FromSource ? Output(project) : $"relay\\{project}.exe") + (port == Auralis ? " data" : " data 51.210.165.32 127.0.0.1 3461,3462 3");
        var command = $"for /l %i in (1,0,2) do (if not exist {mark} exit) & (move /y logs\\{log} logs\\{log}.old >nul 2>&1) & ({relay} >logs\\{log} 2>&1) & (ping -n 4 127.0.0.1 >nul)";
        var start = new ProcessStartInfo("cmd.exe", "/c \"" + command + "\"") { WorkingDirectory = Root, UseShellExecute = false, CreateNoWindow = true };
        start.Environment["A2B_SERVER"] = game;
        start.Environment["A2B_UI_PORT"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (game != "alea")
        {
            start.Environment["A2B_CLOUD_AS"] = game;
        }

        start.Environment["A2B_ZIA"] = "auto";
        start.Environment["A2B_KEY"] = "15093";
        start.Environment["A2B_KEYS"] = "10";
        start.Environment["A2B_DUNGEON"] = "75";
        start.Environment["A2B_MODE"] = "auto";
        Process.Start(start)?.Dispose();
    }
}
