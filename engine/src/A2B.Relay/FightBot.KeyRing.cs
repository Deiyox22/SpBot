namespace A2B.Relay;

/// <summary>
/// Alea's Trousseau de clefs (bunch of keys): while it is active, a dungeon opens without its key. The server says so in its dungeon
/// finder's catalogue (DungeonFinderCatalogMessage: trousseauActive, trousseauSecondsLeft), which it sends when asked, as the client does
/// when the finder opens (DungeonPartyFinderAvailableDungeonsRequestMessage, empty).
/// </summary>
internal sealed partial class FightBot
{
    private DateTime _keyRingUntil = DateTime.MinValue;
    private DateTime _keyRingAsked = DateTime.MinValue;
    private bool _keyRingKnown;

    /// <summary>The dungeons the server says the character can open now ("owned": a key in the bag or in its Trousseau de clefs item).</summary>
    private readonly HashSet<int> _canOpen = [];

    /// <summary>Whether the bunch of keys is active now.</summary>
    private bool KeyRing => DateTime.UtcNow < _keyRingUntil;

    /// <summary>Whether <paramref name="dungeon"/> opens now without a key from the bag: the timed bunch of keys is on, or the server lists it as owned.</summary>
    private bool OpensWithoutKey(int dungeon) => KeyRing || _canOpen.Contains(dungeon);

    private void TrackKeyRing(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name != "DungeonFinderCatalogMessage" || fields.GetValueOrDefault("trousseauActive") is not bool active)
        {
            return;
        }

        if (fields.GetValueOrDefault("entries") is List<object?> entries)
        {
            var before = _canOpen.Count;
            _canOpen.Clear();
            foreach (var entry in entries.OfType<IReadOnlyDictionary<string, object?>>())
            {
                if (entry.GetValueOrDefault("owned") is true && entry.GetValueOrDefault("enabled") is not false)
                {
                    _canOpen.Add((int)ToLong(entry["dungeonId"]));
                }
            }

            if (before != _canOpen.Count)
            {
                log($"KEYS the server lists {_canOpen.Count} dungeons the character can open (keys and Trousseau de clefs)");
            }
        }

        var seconds = fields.GetValueOrDefault("trousseauSecondsLeft") is { } left ? ToLong(left) : 0;
        var until = active && seconds > 0 ? DateTime.UtcNow.AddSeconds(seconds) : DateTime.MinValue;
        var was = KeyRing;
        _keyRingUntil = until;
        if (!_keyRingKnown || was != KeyRing)
        {
            log(KeyRing ? $"KEYS bunch of keys active: {seconds / 60} min left, dungeons open without their key" : "KEYS bunch of keys inactive");
        }

        _keyRingKnown = true;
        slot.KeyRing = KeyRing ? $"Actif, {Math.Max(1, seconds / 60)} min restantes" : "Inactif";
    }

    /// <summary>Asks the server where the bunch of keys stands (at most once a minute), and waits a little for the answer.</summary>
    private async Task RefreshKeyRingAsync()
    {
        if (DateTime.UtcNow - _keyRingAsked < TimeSpan.FromMinutes(1) || _inFight)
        {
            return;
        }

        _keyRingAsked = DateTime.UtcNow;
        await SendAsync("DungeonPartyFinderAvailableDungeonsRequestMessage", new Dictionary<string, object?>());
        await WaitAsync((name, _) => name == "DungeonFinderCatalogMessage", 2);
    }
}
