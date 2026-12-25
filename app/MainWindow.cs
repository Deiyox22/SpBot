using A2B.App;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;

namespace SpBot.App;

/// <summary>
/// One window, one page: the website's page in its local mode, served by <see cref="LocalHost"/>. Everything the player sees and does
/// is in the page (the same on the site); the window only starts what the page needs (relays, hosts file) and stops it when closed.
/// </summary>
internal sealed class MainWindow : Window
{
    private readonly NativeWebView _web = new();
    private readonly TextBlock _status = new() { Foreground = Brush.Parse("#9AA3B2"), HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap, MaxWidth = 420 };
    private readonly Border _splash;
    private readonly Relays _relays;
    private readonly LocalHost _host;
    private readonly Shell _shell;
    private readonly GameView _game = new(0);
    private readonly Grid _gameBox = new() { IsVisible = false, RowDefinitions = new RowDefinitions("Auto,*") };
    private bool _hosts;

    /// <summary>The player said yes (or an update closes the app): no more question.</summary>
    private bool _sure;
    private bool _asking;

    /// <summary>The relays go on without the window.</summary>
    private bool _keep;

    public MainWindow()
    {
        Title = "SpBot";
        Width = 1280;
        Height = 820;
        MinWidth = 380;
        MinHeight = 500;
        Background = Brush.Parse("#0B0E12");
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://SpBot.App/Assets/logo.ico")));

        var folder = Relays.Home();
        _relays = new Relays(Relays.Find(folder));
        _shell = new Shell(_relays, () => Avalonia.Threading.Dispatcher.UIThread.Post(ShowGame), () => Avalonia.Threading.Dispatcher.UIThread.Post(CloseNow), () => Avalonia.Threading.Dispatcher.UIThread.Post(async () => await RestartAsync()));
        _host = new LocalHost(Path.Combine(folder, "web"), _relays.Names, _shell.HandleAsync);

        _web.EnvironmentRequested += (_, e) =>
        {
            if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
            {
                windows.UserDataFolder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpBot", "webview");
            }
        };
        // The web view is a window of its own, always over the rest: kept to a point until the page is there, else it hides the start's message (black screen).
        (_web.Width, _web.Height) = (1, 1);
        _web.NavigationCompleted += (_, _) =>
        {
            (_web.Width, _web.Height) = (double.NaN, double.NaN);
            _splash!.IsVisible = false;
        };

        _status.Text = "Démarrage…";
        _splash = new Border
        {
            Background = Background,
            Child = new StackPanel
            {
                Spacing = 14,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { new TextBlock { Text = "SpBot", FontSize = 34, FontWeight = FontWeight.Black, Foreground = Brushes.White, HorizontalAlignment = HorizontalAlignment.Center }, _status },
            },
        };
        // The Alea game, over the page when asked (Jouer à Alea in the page's menu); the bar on top goes back to the page.
        var back = new Button { Content = "← Retour à SpBot", Margin = new Thickness(8, 6), Padding = new Thickness(12, 4) };
        back.Click += (_, _) => { _gameBox.IsVisible = false; _web.IsVisible = true; };
        var bar = new DockPanel { Background = Brush.Parse("#12161C"), Children = { back, new TextBlock { Text = "Alea · le bot joue par le relais Alea", Foreground = Brush.Parse("#9AA3B2"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0) } } };
        DockPanel.SetDock(back, Dock.Left);
        _gameBox.Children.Add(bar);
        _gameBox.Children.Add(_game.Surface);
        Grid.SetRow(_game.Surface, 1);
        Content = new Panel { Children = { _web, _gameBox, _splash } };

        Opened += async (_, _) => await StartAsync();
        Closing += OnClosing;
        Closed += (_, _) => Stop();
    }

    private void CloseNow()
    {
        _sure = true;
        Close();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        // Windows shutting down is not held back.
        if (_sure || e.CloseReason is WindowCloseReason.OSShutdown or WindowCloseReason.ApplicationShutdown)
        {
            return;
        }

        e.Cancel = true;
        if (_asking)
        {
            return;
        }

        _asking = true;
        var answer = await new CloseBox(Icon, _relays.Owns).ShowDialog<CloseBox.Answer>(this);
        _asking = false;
        _keep = answer == CloseBox.Answer.Keep;
        if (answer != CloseBox.Answer.Stay)
        {
            CloseNow();
        }
    }

    private async Task StartAsync()
    {
        if (await UpdateFirstAsync())
        {
            return;
        }

        try
        {
            _host.Start();
        }
        catch (System.Net.HttpListenerException e)
        {
            _status.Text = "La page ne peut pas être servie : " + e.Message;
            return;
        }

        // The page at once: it says itself where the start is (/shell/start).
        _web.Source = new Uri(_host.Url);
        await EnsureAsync();
    }

    /// <summary>
    /// At the opening, a newer version is installed before anything starts (21 Dec, player's choice: told and left for later, it was not
    /// installed). True when the installer took over and the app closes; false when SpBot opens as usual (up to date, or the update failed).
    /// </summary>
    private async Task<bool> UpdateFirstAsync()
    {
        var root = _relays.Root;
        if (Updater.FromSource(root))
        {
            return false;
        }

        Say("Recherche de mise à jour…");
        var check = Updater.NewerAsync(root);
        if (await Task.WhenAny(check, Task.Delay(TimeSpan.FromSeconds(10))) != check || (await check).Newer is not { } newer)
        {
            return false;
        }

        try
        {
            Say($"Mise à jour vers {newer.Tag}…");
            await Updater.StartAsync(newer, root, (done, total, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                Say(total > 0 ? $"Mise à jour vers {newer.Tag} : {done * 100 / total} %" : $"Mise à jour vers {newer.Tag} : {done / 1048576} Mo")));
            Say($"Installation de {newer.Tag}… SpBot se rouvre tout seul.");
            await Task.Delay(800);
            CloseNow();
            return true;
        }
        catch (Exception e) when (e is IOException or HttpRequestException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            Updater.Log(root, $"update at the opening failed: {e.Message}");
            Say("Mise à jour impossible : " + Updater.Explain(e));
            await Task.Delay(4000);
            return false;
        }
    }

    /// <summary>Starts the relays if needed; the page follows it (/shell/start).</summary>
    private async Task EnsureAsync()
    {
        _shell.Started = false;
        await _relays.EnsureAsync(Say);
        if (_relays.Owns)
        {
            // The games go through the relays only while SpBot runs them (the A2B app does the same when it runs them).
            var auralis = await _relays.PlaysAuralisAsync();
            _hosts = HostsFile.UseAll(auralis) || (HostsFile.AllowOnce() && HostsFile.UseAll(auralis));
            AlwaysOn.SetEntry(AlwaysOn.WithWindows(_relays));
        }

        _shell.Started = true;
    }

    /// <summary>Stops SpBot's relays and starts them again, with the bot's newest code.</summary>
    private async Task RestartAsync()
    {
        _shell.Started = false;
        Say("Redémarrage du bot…");
        await Task.Run(_relays.StopOwn);
        await EnsureAsync();
    }

    private void Say(string text)
    {
        _status.Text = text;
        _shell.Step = text;
    }

    /// <summary>Shows the Alea game (loaded the first time). The page stays hidden behind, still running.</summary>
    private void ShowGame()
    {
        _game.EnsureLoaded();
        _web.IsVisible = false;
        _gameBox.IsVisible = true;
    }

    private void Stop()
    {
        _host.Dispose();
        if (_keep)
        {
            // Until Windows stops: the next sign-in starts them again or puts the games back.
            AlwaysOn.SetEntry(true);
            return;
        }

        if (_hosts)
        {
            HostsFile.Use(null);
        }

        _relays.StopOwn();
        AlwaysOn.SetEntry(AlwaysOn.WithWindows(_relays));
    }

}
