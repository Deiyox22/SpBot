using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace SpBot.App;

/// <summary>Asks before SpBot closes: the games go through it, so closing it disconnects the characters. Says who is in a fight.</summary>
internal sealed class CloseBox : Window
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(2) };
    private readonly TextBlock _text = new() { Foreground = Brush.Parse("#B9C2D6"), FontSize = 14, LineHeight = 21, TextWrapping = TextWrapping.Wrap };

    /// <summary>Stay open (also when the question is closed), keep the relays running without the window, or stop everything.</summary>
    public enum Answer
    {
        Stay,
        Keep,
        Stop,
    }

    public CloseBox(WindowIcon? icon, bool canKeep)
    {
        Title = "Fermer SpBot ?";
        Icon = icon;
        Width = canKeep ? 500 : 430;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = Brush.Parse("#12161C");
        _text.Text = Words([], canKeep);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 6, 0, 0) };
        var stay = Add("Rester", Answer.Stay, null, null);
        stay.IsCancel = stay.IsDefault = true;
        if (canKeep)
        {
            Add("Garder les jeux connectés", Answer.Keep, "#C6F04A", "#12160A");
        }

        Add(canKeep ? "Tout arrêter" : "Fermer SpBot", Answer.Stop, "#FF5D73", "#1A0A0E");
        Content = new StackPanel
        {
            Margin = new Thickness(22),
            Spacing = 14,
            Children = { new TextBlock { Text = "Fermer SpBot ?", FontSize = 20, FontWeight = FontWeight.Bold, Foreground = Brushes.White }, _text, buttons },
        };

        Button Add(string name, Answer answer, string? back, string? front)
        {
            var button = new Button { Content = name, Padding = new Thickness(16, 9), CornerRadius = new CornerRadius(10) };
            if (back is not null)
            {
                (button.Background, button.Foreground, button.FontWeight) = (Brush.Parse(back), Brush.Parse(front!), FontWeight.SemiBold);
            }

            button.Click += (_, _) => Close(answer);
            buttons.Children.Add(button);
            return button;
        }

        // Enter keeps SpBot open: closing is always a choice.
        Opened += async (_, _) =>
        {
            stay.Focus(NavigationMethod.Tab);
            _text.Text = Words(await FightingAsync(), canKeep);
        };
    }

    private static string Words(List<string> fighting, bool canKeep)
    {
        var who = fighting.Count switch
        {
            0 => string.Empty,
            1 => $"\n\nAttention : {fighting[0]} est en combat et serait déconnecté en plein combat.",
            _ => $"\n\nAttention : {string.Join(", ", fighting.SkipLast(1))} et {fighting[^1]} sont en combat et seraient déconnectés en plein combat.",
        };
        return canKeep
            ? "Garder les jeux connectés : la fenêtre se ferme, le bot continue de jouer et tes jeux restent ouverts.\n\nTout arrêter : le bot s'arrête et tes personnages sont déconnectés du jeu." + who
            : "Le bot s'arrête et tes personnages connectés par SpBot sont déconnectés du jeu." + who;
    }

    private static async Task<List<string>> FightingAsync()
    {
        var all = await Task.WhenAll(new[] { Relays.Alea, Relays.Zia, Relays.Auralis }.Where(Relays.Listens).Select(NamesAsync));
        return all.SelectMany(n => n).ToList();
    }

    private static async Task<List<string>> NamesAsync(int port)
    {
        try
        {
            using var bots = JsonDocument.Parse(await Client.GetByteArrayAsync($"http://localhost:{port}/api/bots"));
            return bots.RootElement.EnumerateArray()
                .Where(b => b.TryGetProperty("inFight", out var fight) && fight.ValueKind == JsonValueKind.True)
                .Select(b => b.GetProperty("name").GetString()!).ToList();
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or KeyNotFoundException)
        {
            return [];
        }
    }
}
