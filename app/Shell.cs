using A2B.App;

namespace SpBot.App;

/// <summary>
/// What only the app can do, asked by the page through /shell/… (see LocalHost): the Zia certificate, the app's updates, the Alea game.
/// Each call carries the token given in local.js, so no other page of this PC can ask.
/// </summary>
internal sealed class Shell
{
    private readonly Relays _relays;
    private readonly string _root;
    private readonly Action _restart;
    private readonly Action _openGame;
    private readonly Action _closeForUpdate;
    private Updater.Release? _newer;
    private string? _problem;
    private string? _updating;

    public Shell(Relays relays, Action openGame, Action closeForUpdate, Action restart)
    {
        _relays = relays;
        _root = relays.Root;
        _restart = restart;
        _openGame = openGame;
        _closeForUpdate = closeForUpdate;

        // Asked as soon as SpBot opens, then every three minutes: a new version is told to the player at once (21 Dec, player's choice).
        _first = Updater.FromSource(_root) ? Task.CompletedTask : CheckAsync();
        if (!Updater.FromSource(_root))
        {
            _ = WatchAsync();
        }
    }

    private readonly Task _first;

    private async Task WatchAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(3));
        while (await timer.WaitForNextTickAsync())
        {
            if (_updating is null)
            {
                await CheckAsync();
            }
        }
    }

    /// <summary>Where the start of the relays is, and whether it is over.</summary>
    public string Step { get; set; } = "Démarrage…";

    public bool Started { get; set; }

    public async Task<object?> HandleAsync(string method, string path)
    {
        switch (method, path)
        {
            case ("GET", "/shell/start"):
                return new { step = Step, done = Started };
            case ("GET", "/shell/state"):
                // The page's first question waits for the check made at the opening (a few seconds at most).
                await Task.WhenAny(_first, Task.Delay(TimeSpan.FromSeconds(8)));

                return State();
            case ("POST", "/shell/update/check"):
                await CheckAsync();
                return State();
            case ("POST", "/shell/update/install"):
                if (_newer is null)
                {
                    return new { ok = false, why = "Pas de nouvelle version." };
                }

                try
                {
                    _updating = _newer.Tag;
                    await Updater.StartAsync(_newer, _root);
                    // The installer waits for this app to close, installs, then starts it again.
                    _closeForUpdate();
                    return new { ok = true };
                }
                catch (Exception e) when (e is IOException or HttpRequestException or TaskCanceledException or System.ComponentModel.Win32Exception)
                {
                    _updating = null;
                    return new { ok = false, why = Updater.Explain(e) };
                }

            case ("POST", "/shell/cert/install"):
                // Windows asks the player to confirm (its own window, sometimes behind this one).
                return await Task.Run(ZiaCertificate.Install) is { } why ? new { ok = false, why = (string?)why } : new { ok = true, why = (string?)null };
            case ("POST", "/shell/cert/remove"):
                return new { ok = await Task.Run(ZiaCertificate.Remove) };
            case ("POST", "/shell/windows/on" or "/shell/windows/off"):
                return AlwaysOn.Choose(path.EndsWith("/on", StringComparison.Ordinal), _relays) is { } refused ? new { ok = false, why = (string?)refused } : new { ok = true, why = (string?)null };
            case ("POST", "/shell/relays/restart"):
                Started = false;
                _restart();
                return new { ok = true };
            case ("POST", "/shell/game"):
                _openGame();
                return new { ok = true };
            default:
                return null;
        }
    }

    private async Task CheckAsync()
    {
        try
        {
            var (newer, problem) = await Updater.NewerAsync(_root);

            // A check that failed keeps the version already found.
            _newer = newer ?? (problem is null ? null : _newer);
            _problem = problem;
        }
        catch (Exception e)
        {
            Updater.Log(_root, $"check failed: {e.GetType().Name} {e.Message}");
        }
    }

    private object State() => new
    {
        version = Updater.Installed(_root) is { } v ? (v == Updater.Unknown ? "inconnue" : "v" + v) : "développement",
        fromSource = Updater.FromSource(_root),
        update = _newer?.Tag,
        updating = _updating,
        problem = _problem,
        cert = new { installed = ZiaCertificate.Installed(), present = ZiaCertificate.Present() },
        withWindows = AlwaysOn.WithWindows(_relays),
        oldRelays = _relays.Old,
        ownRelays = _relays.Owns,
        game = true,
        pc = Environment.MachineName,
    };
}
