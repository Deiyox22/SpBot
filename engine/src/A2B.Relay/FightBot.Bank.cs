namespace A2B.Relay;

/// <summary>
/// Puts the resources and the consumables in the bank once the bag is full. On Alea the bank opens from anywhere with the chat command
/// ".banque"; the rest is what the client was seen sending: the list of the piles to move, then the closing of the window.
/// </summary>
internal sealed partial class FightBot
{
    private const string BankCommand = ".banque";
    private const int Consumable = 1;
    private const int Resource = 2;
    private const int Equipment = 0;

    // The gear that goes to the bank when the player wants it: what is worn on the body, never tools, pets, Dofus or trophies.
    private static readonly HashSet<string> GearTypes =
    [
        "Amulette", "Anneau", "Bottes", "Cape", "Ceinture", "Chapeau", "Bouclier", "Arc", "Arbalète", "Baguette", "Bâton", "Dague", "Épée", "Faux", "Hache", "Lance", "Marteau", "Pelle",
        "Amulette 2.0", "Anneau 2.0", "Bottes 2.0", "Cape 2.0", "Ceinture 2.0", "Chapeau 2.0", "Armes 2.0",
    ];

    // Most of the bag may be gear, which stays: below this share of the bag the trip to the bank is not worth it, unless the bag is full.
    private const int WorthPercent = 5;

    // What the player put in the shortcut bar (potions…) is there to be used: it stays in the bag.
    private readonly HashSet<long> _shortcuts = [];
    private DateTime _bankNext = DateTime.MinValue;
    private DateTime _bankAsked = DateTime.MinValue;
    private bool _bankOpen;

    private void TrackBank(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name == "ShortcutBarContentMessage" && ToLong(fields["barType"]) == 0 && fields["shortcuts"] is List<object?> shortcuts)
        {
            _shortcuts.Clear();
            foreach (var shortcut in shortcuts.OfType<IReadOnlyDictionary<string, object?>>().Where(s => s.ContainsKey("itemUID")))
            {
                _shortcuts.Add(ToLong(shortcut["itemUID"]));
            }
        }

        _bankOpen = name == "ExchangeStartedWithStorageMessage" || (_bankOpen && name is not ("ExchangeLeaveMessage" or "CurrentMapMessage" or "GameFightStartingMessage"));
    }

    /// <summary>
    /// The piles to put in the bank: resources and consumables that weigh something, and the gear not worn if the player wants it, except the
    /// keys, the Dofus, the shortcuts, and (when <paramref name="exact"/>) the gear the auto-equip would wear or put back.
    /// </summary>
    private List<(long Uid, long Weight)> Stash(bool exact)
    {
        var keep = exact ? KeptGear() : [];
        var stash = new List<(long Uid, long Weight)>();
        foreach (var (uid, pile) in _items)
        {
            var item = ItemBook.Of(pile.Gid);
            var wanted = item.Category is Consumable or Resource || (slot.Settings.BankGear && item.Category == Equipment && GearTypes.Contains(item.Type) && !keep.Contains(uid));
            if (wanted && item.Weight > 0 && item.Type != "Clef" && _gear.TryGetValue(uid, out var held) && held.Position == GearPicker.Bag
                && !_shortcuts.Contains(uid) && !(pile.Gid == GuardianStone && _mode == "arena") && !IsKey(pile.Gid) && !ItemBook.IsDofus(pile.Gid))
            {
                stash.Add((uid, item.Weight * pile.Quantity));
            }
        }

        return stash;
    }

    /// <summary>The pieces the auto-equip wears now or would put on, and the former gear it puts back.</summary>
    private HashSet<long> KeptGear()
    {
        var keep = slot.GearBefore?.Values.ToHashSet() ?? [];
        try
        {
            _gearPicker ??= GearPicker.Load(Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-gear.json"));
            if (slot.AutoGear && _gearPicker is not null && _level > 0)
            {
                keep.UnionWith(_gearPicker.Best(_gear.Values, _level, _gearRefused).Values.Select(i => i.Uid));
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or System.Text.Json.JsonException or KeyNotFoundException)
        {
            log($"BANK the gear could not be sorted ({e.Message}): no gear goes to the bank this time");
            return _items.Keys.ToHashSet();
        }

        return keep;
    }

    /// <summary>Whether the bag has reached the share the player chose, and the bank would lighten it.</summary>
    private bool BankDue()
    {
        if (IsCompanion || slot.Settings.BankPods <= 0 || _podsMax <= 0 || _pods * 100 < _podsMax * slot.Settings.BankPods || DateTime.UtcNow < _bankNext)
        {
            return false;
        }

        var weight = Stash(false).Sum(s => s.Weight);
        return weight * 100 >= _podsMax * WorthPercent || (weight > 0 && _pods >= _podsMax);
    }

    /// <summary>Goes to the bank when the player asked for it from the interface, even while the bot is stopped.</summary>
    private async Task BankOnRequestAsync()
    {
        if (slot.BankNow && !IsCompanion && !_inFight && _mapReady && upstream.CanAct(_me, false))
        {
            slot.BankNow = false;
            await BankAsync();
        }
    }

    private async Task BankAsync()
    {
        if (Stash(true).Count == 0)
        {
            log("BANK nothing to put in the bank");
            return;
        }

        await WaitClientQuietAsync();
        log($"BANK opening the bank (bag {_pods}/{_podsMax})");
        _bankNext = DateTime.UtcNow.AddMinutes(5);
        _bankAsked = DateTime.UtcNow;
        await SendAsync("ChatClientMultiMessage", new Dictionary<string, object?> { ["content"] = BankCommand, ["channel"] = 0 });
        // Only the bank's own window counts: a map change on its way (the dungeon's last fight sends the character out) used to end the
        // wait, the bank was said shut, and it opened a moment later and was closed by the next NPC talk, nothing put in it (20 Dec).
        if (await WaitAsync((name, _) => _inFight || name is "ExchangeStartedWithStorageMessage", 8) && !_inFight)
        {
            await DepositAsync();
            return;
        }

        log("BANK the bank did not open: trying again in 5 minutes");
    }

    /// <summary>The bank may open after the bot stopped waiting for it: it must be used and closed, or the character stays stuck in it.</summary>
    private async Task CloseLateBankAsync()
    {
        if (_bankOpen && !_inFight && DateTime.UtcNow - _bankAsked < TimeSpan.FromSeconds(60) && upstream.CanAct(_me, false))
        {
            await DepositAsync();
        }
    }

    /// <summary>The bank is open: moves the piles, then closes it whatever happened.</summary>
    private async Task DepositAsync()
    {
        _bankAsked = DateTime.MinValue;
        var before = _pods;
        var piles = Stash(true).Select(s => s.Uid).ToList();
        var answered = true;
        await Task.Delay(500, _token);
        foreach (var part in piles.Chunk(50))
        {
            await SendAsync("ExchangeObjectTransfertListFromInvMessage", new Dictionary<string, object?> { ["ids"] = part.Select(uid => (object?)uid).ToList() });
            answered = await WaitAsync((name, _) => name == "InventoryWeightMessage", 6);
            if (!answered)
            {
                break;
            }

            await Task.Delay(300, _token);
        }

        await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        await WaitAsync((name, _) => name is "ExchangeLeaveMessage", 4);
        if (!answered)
        {
            log("BANK the bank did not answer: trying again in 5 minutes");
            return;
        }

        _bankNext = DateTime.UtcNow.AddMinutes(1);
        log($"BANK {piles.Count} pile(s) put in the bank, bag {before} -> {_pods}/{_podsMax}");
        if (slot.Settings.BankPods > 0 && _podsMax > 0 && _pods * 100 >= _podsMax * slot.Settings.BankPods)
        {
            log($"BANK the bag is still {_pods * 100 / _podsMax} % full{(slot.Settings.BankGear ? string.Empty : ", mostly of gear")}");
        }
    }
}
