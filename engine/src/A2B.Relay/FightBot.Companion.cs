using System.Buffers.Binary;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The companion each character last played with, kept in data/companions.json: a new connection (after a cut, the client comes back by
/// itself in 2 seconds but without the companion) and even a restart of A2B find it again.
/// </summary>
internal static class CompanionBook
{
    private static readonly Lock Gate = new();
    private static readonly Dictionary<long, DateTime> SeenAt = [];
    private static readonly HashSet<long> Dismissed = [];
    private static Dictionary<long, long>? _last;

    private static string File => Path.Combine(BotHub.DataDir, "companions.json");

    public static long Of(long leader)
    {
        lock (Gate)
        {
            return Dismissed.Contains(leader) ? 0 : Last().GetValueOrDefault(leader);
        }
    }

    /// <summary>Whether the player sent the companion away in the game: the bot does not bring it back until the player says otherwise.</summary>
    public static bool IsDismissed(long leader)
    {
        lock (Gate)
        {
            return Dismissed.Contains(leader);
        }
    }

    /// <summary>Whether the companion was there a moment ago: brought back even when the bot is stopped.</summary>
    public static bool LostJustNow(long leader)
    {
        lock (Gate)
        {
            return SeenAt.TryGetValue(leader, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(10);
        }
    }

    public static void Seen(long leader, long companion)
    {
        lock (Gate)
        {
            if (Dismissed.Contains(leader))
            {
                return;
            }

            SeenAt[leader] = DateTime.UtcNow;
            if (Last().GetValueOrDefault(leader) != companion)
            {
                Last()[leader] = companion;
                Save();
            }
        }
    }

    public static void Dismiss(long leader)
    {
        lock (Gate)
        {
            Dismissed.Add(leader);
            SeenAt.Remove(leader);
            if (Last().Remove(leader))
            {
                Save();
            }
        }
    }

    public static void Allow(long leader)
    {
        lock (Gate)
        {
            Dismissed.Remove(leader);
        }
    }

    private static Dictionary<long, long> Last()
    {
        if (_last is null)
        {
            try
            {
                _last = System.IO.File.Exists(File) ? JsonSerializer.Deserialize<Dictionary<long, long>>(System.IO.File.ReadAllText(File)) : null;
            }
            catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
            {
            }
        }

        return _last ??= [];
    }

    private static void Save()
    {
        try
        {
            System.IO.File.WriteAllText(File, JsonSerializer.Serialize(_last));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// Puts the companion back by itself. The steps are the client's own (its code, and the recording of 16 Dec, 17:55): 12200 asks where the mode
/// stands; when the server answers that it may, the client switches to companion mode by itself (12206, 12209); then 12202 names the companion.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>The tries made before playing on alone (about a minute); then one every three minutes, between fights.</summary>
    private const int CompanionHoldTries = 5;

    private static readonly TimeSpan CompanionPause = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan CompanionLongPause = TimeSpan.FromMinutes(3);

    private Dictionary<long, int>? _companionRoster;
    private int _companionTries;
    private bool _companionForced;
    private DateTime _companionNext = DateTime.MinValue;

    /// <summary>The Songe under way takes no companion any more: asked again once it is over, before the next one.</summary>
    private bool _companionAfterRun;

    private void TrackCompanion(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (IsCompanion)
        {
            return;
        }

        switch (name)
        {
            case "CharactersListMessage" when fields.GetValueOrDefault("characters") is System.Collections.IEnumerable characters:
                slot.Account = [.. characters.OfType<IReadOnlyDictionary<string, object?>>().Where(c => c.ContainsKey("id") && c.ContainsKey("name"))
                    .Select(c => new BotHub.AccountCharacter(ToLong(c["id"]), c["name"]?.ToString() ?? string.Empty, (int)ToLong(c.GetValueOrDefault("level") ?? 0)))];
                break;
            case "Alea12201" when fields.GetValueOrDefault("characterIds") is System.Collections.IEnumerable ids && fields.GetValueOrDefault("eligibilityReasons") is System.Collections.IEnumerable reasons:
                _companionRoster = ids.Cast<object?>().Select(ToLong).Zip(reasons.Cast<object?>().Select(r => (int)ToLong(r))).ToDictionary(p => p.First, p => p.Second);
                break;
            case "duo:status" when _me != 0 && PartnerNow() is var partner and not 0:
                CompanionBook.Seen(_me, partner);
                break;
            case "client:Alea12203" when _me != 0:
                log("COMPANION sent away by the player: not brought back");
                CompanionBook.Dismiss(_me);
                break;
            case "client:Alea12202" when _me != 0 && fields.GetValueOrDefault("body") is byte[] { Length: 12 } body:
                // Chosen in the game: the bot keeps to that choice.
                CompanionBook.Allow(_me);
                if (slot.Settings.CompanionId > 0)
                {
                    slot.Settings.CompanionId = BinaryPrimitives.ReadInt64BigEndian(body);
                    slot.SaveSettings();
                }

                break;
            default:
                break;
        }
    }

    /// <summary>The companion there now, 0 without one.</summary>
    private long PartnerNow() => upstream.Status is not { } status ? 0 : status.Other == _me ? status.Played : status.Other;

    /// <summary>The companion to have: the one chosen in the settings, else the last one played with; 0 for none.</summary>
    private long CompanionWanted()
    {
        var chosen = slot.Settings.CompanionId;
        var wanted = chosen < 0 || CompanionBook.IsDismissed(_me) ? 0 : chosen > 0 ? chosen : CompanionBook.Of(_me);
        return wanted == _me ? 0 : wanted;
    }

    /// <summary>
    /// Out of fights, brings back the companion that is missing, or changes it for the one chosen. Returns whether the bot must wait for it
    /// before doing anything else (a fight started alone would be fought alone).
    /// </summary>
    private async Task<bool> CompanionAsync()
    {
        if (IsCompanion || _me == 0)
        {
            return false;
        }

        if (slot.CompanionAsked)
        {
            slot.CompanionAsked = false;
            CompanionBook.Allow(_me);
            (_companionForced, _companionTries, _companionNext) = (true, 0, DateTime.MinValue);
        }

        // A follower's account plays alone (see FightBot.Follow.cs).
        if (_inFight || !_mapReady || _myCell < 0 || Follows || upstream.Status is { Supported: false } or { Vip: false })
        {
            return false;
        }

        // No status yet: the server says nothing by itself for the first half minute of a connection (18 Dec, 17:35: a Songe was begun alone
        // meanwhile, and a Songe begun takes no companion). BringCompanionAsync asks for it.
        if (_companionAfterRun && !_dream.Active)
        {
            (_companionAfterRun, _companionTries, _companionNext) = (false, 0, DateTime.MinValue);
        }

        var (wanted, present) = (CompanionWanted(), PartnerNow());
        if (wanted == 0 || wanted == present || (present != 0 && slot.Settings.CompanionId <= 0))
        {
            (_companionForced, _companionTries, _companionNext) = (false, 0, DateTime.MinValue);
            slot.CompanionNote = string.Empty;
            return false;
        }

        if (slot.Settings.Paused && !_companionForced && !CompanionBook.LostJustNow(_me))
        {
            return false;
        }

        var now = DateTime.UtcNow;
        if (_companionNext == DateTime.MinValue)
        {
            // The client has just come in: it finishes loading first.
            _companionNext = now + TimeSpan.FromSeconds(_companionForced ? 0 : 4);
        }

        if (now < _companionNext)
        {
            return _companionTries < CompanionHoldTries;
        }

        // Between two Songes, a companion refused where the defeat left the character is asked again from the Puits, where the bot goes anyway.
        var betweenDreams = _mode == "dreams" && _dreamKnown && !_dream.Active && !Paused;
        if (betweenDreams && _companionTries > 0 && _mapId != DreamWellMap && DateTime.UtcNow - _dreamTeleportAt > TimeSpan.FromSeconds(30))
        {
            await DreamTeleportAsync();
            LookAgain();
            return !_inFight;
        }

        var who = slot.Account.FirstOrDefault(c => c.Id == wanted)?.Name ?? "le compagnon";
        _companionTries++;
        slot.CompanionNote = $"Remet {who} en compagnon…";
        log($"COMPANION bringing {who} ({wanted}) back, try {_companionTries}");
        string why;
        try
        {
            why = await BringCompanionAsync(wanted);
        }
        catch (InvalidOperationException)
        {
            why = "le jeu n'était pas prêt";
        }
        catch (Exception e) when (e is not (OperationCanceledException or IOException))
        {
            // Whatever it is, the pauses between two tries must hold.
            log($"COMPANION error: {e.Message}");
            why = "erreur du bot";
        }

        // What arrived meanwhile was read above: this event makes the bot look at the map again.
        _events.Writer.TryWrite(("duo:bound", new Dictionary<string, object?>()));
        if (why.Length == 0)
        {
            log($"COMPANION {who} is back");
            (_companionForced, _companionTries, _companionNext) = (false, 0, DateTime.MinValue);
            slot.CompanionNote = string.Empty;
            return true;
        }

        if (_mode == "dreams" && _dream.Active && (why == CompanionReason(11) || why == CompanionReason(22)))
        {
            _companionAfterRun = true;
            _companionTries = CompanionHoldTries;
        }

        if (betweenDreams && why == CompanionReason(11) && _companionTries is >= 2 and < CompanionHoldTries)
        {
            // Refused twice for the place: 50 s were lost on 5 tries (20 Dec). The next Songe starts without it.
            _companionTries = CompanionHoldTries;
        }

        var waits = _companionTries < CompanionHoldTries;
        _companionNext = DateTime.UtcNow + (!waits ? CompanionLongPause : betweenDreams ? TimeSpan.FromSeconds(2) : CompanionPause);
        slot.CompanionNote = $"{who} n'est pas là : {why}. Nouvel essai {(_companionAfterRun ? "à la fin du Songe" : waits ? "dans un instant" : "dans 3 minutes")}.";
        log(waits ? $"COMPANION {who} not back yet: {why}" : $"COMPANION {who} not back, playing alone for now: {why}");
        return waits;
    }

    /// <summary>One try; empty when the companion is there, else why it is not.</summary>
    private async Task<string> BringCompanionAsync(long wanted)
    {
        await WaitClientQuietAsync();
        if (await AskCompanionsAsync() is { Length: > 0 } refused)
        {
            return refused;
        }

        if (PartnerNow() is var present and not 0)
        {
            if (present == wanted)
            {
                return string.Empty;
            }

            if (upstream.Status is not { } before || (before.Permissions & DuoStatus.Dismiss) == 0)
            {
                return CompanionReason(upstream.Status?.Reason ?? 0);
            }

            var away = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(away, before.Revision);
            await upstream.InjectAsync(DuoState.DetachPartner, away, _me, false, _token);
            if (!await WaitAsync((_, _) => PartnerNow() == 0, 15))
            {
                return "l'ancien compagnon n'est pas parti";
            }

            if (await AskCompanionsAsync() is { Length: > 0 } again)
            {
                return again;
            }
        }

        if (upstream.Status is not { } status || (status.Permissions & DuoStatus.Recruit) == 0)
        {
            return CompanionReason(upstream.Status?.Reason ?? 0);
        }

        if (_companionRoster is not { } roster || !roster.TryGetValue(wanted, out var reason))
        {
            return "il n'est pas dans la liste des compagnons du compte";
        }

        if (reason != 0)
        {
            return CompanionReason(reason);
        }

        var body = new byte[12];
        BinaryPrimitives.WriteInt64BigEndian(body, wanted);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(8), status.Revision);
        await upstream.InjectAsync(DuoState.AttachPartner, body, _me, false, _token);
        await WaitAsync((name, _) => PartnerNow() == wanted || (name == "duo:status" && upstream.Status?.Reason is > 0), 15);
        return PartnerNow() == wanted ? string.Empty : CompanionReason(upstream.Status?.Reason ?? 0);
    }

    /// <summary>
    /// Asks the server where companion mode stands and which characters may come. The first time of a connection, the client then switches to
    /// that mode by itself, which loads the character again: waited for. Empty when all is ready.
    /// </summary>
    private async Task<string> AskCompanionsAsync()
    {
        _companionRoster = null;
        var first = upstream.Duo is null;
        if (!await upstream.AskCompanionAsync(_token))
        {
            return "le jeu charge encore";
        }

        bool Ready() => upstream.Duo is { Ready: true, Context: DuoState.Map } && upstream.Status is { Scoped: true } && _companionRoster is not null && _mapReady && _myCell >= 0;
        await WaitAsync((name, _) => Ready() || (first && upstream.Duo is null && name == "duo:status" && upstream.Status?.Reason is > 0), first ? 20 : 8);
        return Ready() ? string.Empty : upstream.Status?.Reason is > 0 and var reason ? CompanionReason(reason) : "le jeu n'a pas ouvert le mode compagnon";
    }

    /// <summary>Why the server refuses a companion (the client's own list of reasons).</summary>
    private static string CompanionReason(int reason) => reason switch
    {
        1 or 2 or 3 => "le mode compagnon n'est pas disponible",
        4 => "le VIP est terminé",
        6 => "il n'est pas sur ce compte",
        8 => "il est mort",
        9 => "il est en prison",
        10 => "sa classe n'est pas permise",
        11 => "impossible à cet endroit",
        12 => "le personnage est occupé",
        13 or 21 => "le groupe est plein",
        22 => "impossible dans cette salle",
        23 => "il a une Nouvelle Main à finir",
        24 => "il est connecté ailleurs",
        25 => "il est inscrit en arène",
        0 => "le serveur n'a pas répondu",
        _ => $"refus du serveur ({reason})",
    };
}
