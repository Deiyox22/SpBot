using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2B.Relay;

/// <summary>
/// The offer's limit: how many servers an account plays at once. The site decides (a2b_seat), for all the account's PCs together; it is
/// off during the beta, and then every server is allowed. Asked when a character starts, then every minute while one plays. When the site
/// does not answer, its last answer holds, and with none the bot plays: a player is never stopped because the site is down.
/// A refused server's characters stop with the reason shown, after their fight when they are in one.
/// </summary>
internal static class ServerSeat
{
    private static readonly TimeSpan Turn = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan EveryWhenOff = TimeSpan.FromMinutes(5);

    public static async Task RunAsync(CancellationToken token)
    {
        var playing = false;
        var limited = false;
        var why = string.Empty;
        var next = DateTime.MinValue;
        var ending = new HashSet<BotHub.Slot>();
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(Turn, token);
                var on = BotHub.Slots.Values.Where(s => !s.IsCompanion && !s.Settings.Paused).ToList();
                var starts = on.Count > 0 && !playing;
                var stops = on.Count == 0 && playing;
                playing = on.Count > 0;
                if (starts || (stops && limited) || (playing && DateTime.UtcNow >= next))
                {
                    var answer = await CloudLink.SeatAsync(ServerProfile.Current.Name, playing, token);
                    if (answer is not null)
                    {
                        limited = answer["limited"]?.GetValue<bool>() == true;
                        why = answer["allowed"]?.GetValue<bool>() == false ? Reason(answer) : string.Empty;
                    }

                    next = DateTime.UtcNow + (limited || answer is null ? Every : EveryWhenOff);
                }

                Hold(on, why, ending);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
            {
                Console.WriteLine($"site: offer not read ({e.Message})");
                next = DateTime.UtcNow + Every;
            }
        }
    }

    /// <summary>Stops the characters of a refused server; one in a fight ends it first, then stops with the same reason.</summary>
    private static void Hold(List<BotHub.Slot> on, string why, HashSet<BotHub.Slot> ending)
    {
        if (why.Length == 0)
        {
            foreach (var slot in ending)
            {
                slot.Settings.StopAfterFight = false;
            }

            ending.Clear();
            return;
        }

        foreach (var slot in on.Where(s => s.Current.InFight))
        {
            slot.Settings.StopAfterFight = true;
            if (ending.Add(slot))
            {
                slot.Log("BOT offer: stops after this fight. " + why);
            }
        }

        foreach (var slot in on.Where(s => !s.Current.InFight).Concat(ending.Where(s => s.Settings.Paused)).ToList())
        {
            ending.Remove(slot);
            slot.SetPaused(true, why);
            slot.Log("BOT offer: stopped. " + why);
        }
    }

    private static string Reason(JsonNode answer)
    {
        var count = answer["servers"]?.GetValue<int>() ?? 0;
        var used = string.Join(" et ", (answer["used"] as JsonArray ?? []).Select(s => s?.GetValue<string>()));
        return answer["why"]?.GetValue<string>() switch
        {
            "link" => "Connecte SpBot à ton compte (menu du compte), puis relance.",
            "none" => "Ton compte n'a pas d'offre en cours. Choisis-en une sur le site, puis relance.",
            _ => $"Ton offre permet {count} serveur{(count > 1 ? "s" : string.Empty)} à la fois, et {used} {(count > 1 ? "tournent" : "tourne")} déjà. Arrête {(count > 1 ? "l'un des deux" : used)}, puis relance.",
        };
    }
}
