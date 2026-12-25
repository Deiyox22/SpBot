namespace A2B.Relay;

/// <summary>
/// Buys the dungeon's key at the auction house when the character has none left, up to a price per key and a budget per day the player set.
/// Alea only, and only the steps the client was seen taking (20 Dec, 100 keys bought by hand): ".hdv 1" opens the buying window from
/// anywhere, the key's lots are listed, one lot of 1 is bought at its price, the list is asked again, and the window is closed.
/// Only the character the client plays on the map can buy: a companion's keys stay the player's to get.
/// </summary>
internal sealed partial class FightBot
{
    private const string ShopCommand = ".hdv 1";
    private DateTime _shopNext = DateTime.MinValue;
    private bool _shopOpen;
    private bool _shopping;

    /// <summary>Why the last keys wanted were not bought, for the player.</summary>
    private string _shopWhy = string.Empty;
    private DateTime _shopAsked = DateTime.MinValue;

    private void TrackShop(string name)
    {
        _shopOpen = name == "ExchangeStartedBidBuyerMessage" || (_shopOpen && name is not ("ExchangeLeaveMessage" or "CurrentMapMessage" or "GameFightStartingMessage"));
    }

    /// <summary>What is left of today's budget for keys (the day is the computer's).</summary>
    private long ShopBudgetLeft()
    {
        var set = slot.Settings;
        var today = DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        if (set.KeySpentDay != today)
        {
            (set.KeySpentDay, set.KeySpent) = (today, 0);
        }

        return Math.Max(0, (long)set.KeyBudget - set.KeySpent);
    }

    /// <summary>Whether the bot should go and buy keys now: the player wants it, it is free on the map, and it has fewer than it needs.</summary>
    private bool ShopDue(long needed) =>
        slot.Settings.BuyKeys && !Zia && !IsCompanion && needed > 0 && _keyGid > 0 && slot.Settings.KeyPriceMax > 0 && !_inFight && _mapReady
        && !_shopping && DateTime.UtcNow >= _shopNext && !BotHub.IsDungeonMap(_mapId) && upstream.CanAct(_me, false);

    /// <summary>Buys up to <paramref name="wanted"/> keys of the dungeon, the cheapest lots first; returns how many were bought.</summary>
    private async Task<int> BuyKeysAsync(long wanted)
    {
        _shopWhy = string.Empty;
        var budget = ShopBudgetLeft();
        var most = slot.Settings.KeyPriceMax;
        if (budget < 1)
        {
            log($"SHOP today's budget for keys ({slot.Settings.KeyBudget}) is spent: no key bought");
            _shopWhy = $"budget du jour dépensé ({slot.Settings.KeyBudget:N0} kamas)";
            _shopNext = DateTime.UtcNow.AddMinutes(30);
            return 0;
        }

        _shopping = true;
        var bought = 0;
        long spent = 0;
        try
        {
            await WaitClientQuietAsync();
            log($"SHOP buying up to {wanted} {KeyName(_keyGid)} at {most} kamas each at most (budget left today {budget})");
            _shopNext = DateTime.UtcNow.AddMinutes(10);
            _shopAsked = DateTime.UtcNow;
            await SendAsync("ChatClientMultiMessage", new Dictionary<string, object?> { ["content"] = ShopCommand, ["channel"] = 0 });
            if (!await WaitAsync((name, _) => _inFight || name == "ExchangeStartedBidBuyerMessage", 8) || _inFight)
            {
                log("SHOP the auction house did not open: trying again in 10 minutes");
                _shopWhy = "l'hôtel de vente ne s'est pas ouvert";
                return 0;
            }

            await Task.Delay(600, _token);
            List<(long Uid, long Price)> lots = [];
            HashSet<long> refused = [];

            // The Table's stake is paid after the keys: both must be affordable, or the keys would be bought for nothing.
            var stake = _mode == "table" ? _tourmentStake.GetValueOrDefault(_table?.Tourment ?? 0) : 0;
            while (bought < wanted)
            {
                lots = await ListLotsAsync();
                var lot = lots.Where(l => l.Price > 0 && !refused.Contains(l.Uid)).OrderBy(l => l.Price).FirstOrDefault();
                if (lot.Uid == 0)
                {
                    log(bought == 0 ? $"SHOP no {KeyName(_keyGid)} for sale" : "SHOP no more key for sale");
                    _shopWhy = refused.Count > 0 ? "achat refusé par le jeu" : "aucune clé en vente";
                    break;
                }

                if (lot.Price > most || spent + lot.Price > budget)
                {
                    log(lot.Price > most
                        ? $"SHOP the cheapest {KeyName(_keyGid)} costs {lot.Price} kamas, above the {most} set"
                        : $"SHOP the next key ({lot.Price} kamas) would go past today's budget");
                    _shopWhy = lot.Price > most ? $"clé à {lot.Price:N0} kamas, au-dessus de ton prix maximum ({most:N0})" : $"clé à {lot.Price:N0} kamas, il reste {budget - spent:N0} de budget aujourd'hui";
                    break;
                }

                // 24 December, 17:07: about 16 000 kamas in hand for a key at 33 333, the rest in the bank; the refusal read "absente ou trop chère".
                var cost = _mode == "table" ? (lot.Price * (wanted - bought)) + stake : lot.Price;
                if (_kamas > 0 && _kamas < cost)
                {
                    log($"SHOP not enough kamas on the character: {_kamas} for {cost}");
                    _shopWhy = $"pas assez de kamas sur le personnage : {_kamas:N0}, il en faut {cost:N0}{(stake > 0 ? " avec la mise" : string.Empty)}";
                    break;
                }

                long done = 0;
                await SendAsync("ExchangeBidHouseBuyMessage", new Dictionary<string, object?> { ["uid"] = lot.Uid, ["qty"] = 1, ["price"] = (double)lot.Price });
                var answered = await WaitAsync((name, fields) =>
                {
                    if (name == "ExchangeBidHouseBuyResultMessage" && ToLong(fields["uid"]) == lot.Uid)
                    {
                        done = fields["bought"] is true ? 1 : -1;
                        return true;
                    }

                    return _inFight;
                }, 6);
                if (!answered || done != 1 || _inFight)
                {
                    log($"SHOP the lot at {lot.Price} kamas was not bought{(answered ? string.Empty : " (no answer)")}");
                    _shopWhy = "achat refusé par le jeu";
                    if (answered && !_inFight && refused.Add(lot.Uid) && refused.Count < 3)
                    {
                        // Sold to someone else meanwhile: the next cheapest.
                        continue;
                    }

                    break;
                }

                bought++;
                spent += lot.Price;
                slot.Settings.KeySpent += lot.Price;
                await Task.Delay(400, _token);
            }

            if (_shopOpen && !_inFight)
            {
                await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
                await WaitAsync((name, _) => name is "ExchangeLeaveMessage", 4);
            }

            if (bought > 0)
            {
                _shopNext = DateTime.UtcNow.AddMinutes(2);
                slot.SaveSettings();
            }

            log($"SHOP {bought} {KeyName(_keyGid)} bought for {spent} kamas (today {slot.Settings.KeySpent}/{slot.Settings.KeyBudget})");
            return bought;
        }
        finally
        {
            _shopping = false;
        }
    }

    /// <summary>The key's lots for sale (one key each, the price of a lot of 1): what the client sees once it asked for the key.</summary>
    private async Task<List<(long Uid, long Price)>> ListLotsAsync()
    {
        List<(long Uid, long Price)> lots = [];
        await SendAsync("ExchangeBidHouseListMessage", new Dictionary<string, object?> { ["objectGID"] = _keyGid, ["follow"] = true });
        await WaitAsync((name, fields) =>
        {
            if (name != "ExchangeTypesItemsExchangerDescriptionForUserMessage" || ToLong(fields["objectGID"]) != _keyGid)
            {
                return _inFight;
            }

            foreach (var lot in (fields["itemTypeDescriptions"] as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>())
            {
                if (lot.GetValueOrDefault("prices") is List<object?> { Count: > 0 } prices && prices[0] is not null)
                {
                    lots.Add((ToLong(lot["objectUID"]), (long)Convert.ToDouble(prices[0], System.Globalization.CultureInfo.InvariantCulture)));
                }
            }

            return true;
        }, 6);
        return lots;
    }

    /// <summary>
    /// The window the bot asked for may open after it stopped waiting: it is closed, or the character stays stuck in it. One the player
    /// opened by hand is left alone.
    /// </summary>
    private async Task CloseLateShopAsync()
    {
        if (_shopOpen && !_shopping && !_inFight && DateTime.UtcNow - _shopAsked < TimeSpan.FromSeconds(60) && upstream.CanAct(_me, false))
        {
            (_shopOpen, _shopAsked) = (false, DateTime.MinValue);
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        }
    }
}
