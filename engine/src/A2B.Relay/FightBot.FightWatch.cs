namespace A2B.Relay;

/// <summary>
/// What is due in a fight: the placement, then each of the character's turns. Both are kept as "to do" when their message is read, whoever
/// reads it, and looked at after every event and every silent 6 seconds. Before, they were only done when the right message came to the main
/// loop: a resource protector's attack read during a walk was left waiting until some chat message woke the bot (16 Dec, 18:04: 29 s).
/// </summary>
internal sealed partial class FightBot
{
    // The client is given this long to say it is ready, and the server to name the cells; the fight starts by itself after 30 s.
    private static readonly TimeSpan PlacementLate = TimeSpan.FromSeconds(10);

    private DateTime _fightBegan = DateTime.MinValue;

    // The character's turn is under way, and nobody has played it yet: set once a turn, cleared before playing, so a turn is never played twice.
    private bool _turnOpen;
    private bool _turnToPlay;

    private DateTime _dueSince = DateTime.MinValue;
    private string _notPlaying = string.Empty;

    // The bot stopped itself (bag full, a limit reached) and the protector of its last resource attacked: it ends that fight, then stays stopped.
    private bool _finishFight;

    /// <summary>A turn found on coming back into a fight is played from then on, once the fight's state (resume, turn list) is read.</summary>
    private DateTime _turnFrom = DateTime.MinValue;

    /// <summary>When the character came back into a fight under way.</summary>
    private DateTime _rejoinedAt = DateTime.MinValue;

    /// <summary>Wakes the bot after a moment, as an event would: what waits for that moment is then done without waiting for the 6 s watchdog.</summary>
    private async Task WakeAsync(int ms)
    {
        try
        {
            await Task.Delay(ms, _token);
            _events.Writer.TryWrite(("tick", new Dictionary<string, object?>()));
        }
        catch (OperationCanceledException)
        {
        }
    }

    private bool FinishesFight => _inFight && _finishFight && slot.StopReason.Length > 0;

    private void TrackFight(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightStartingMessage":
                _fightBegan = DateTime.UtcNow;
                _turnOpen = _turnToPlay = false;
                _dueSince = DateTime.MinValue;
                _notPlaying = string.Empty;
                _finishFight = _mode == "harvest" && slot.Settings.Paused && slot.StopReason.Length > 0 && DateTime.UtcNow - slot.PausedAt < TimeSpan.FromSeconds(15);
                if (_finishFight)
                {
                    log($"FIGHT stopped ({slot.StopReason}) but attacked while gathering: this fight is played, then the bot stays stopped");
                }

                break;
            case "GameFightStartMessage":
                // Too late to place the character.
                _placed = true;
                break;
            case "GameFightJoinMessage" when fields.GetValueOrDefault("isFightStarted") is true:
                // Back in a fight already under way (a reconnection, 19 Dec 19:56): no placement to wait for.
                _placed = true;
                _rejoinedAt = DateTime.UtcNow;
                break;
            case "GameFightTurnStartPlayingMessage" when _inFight && !_turnOpen:
                // The character's own turn, told by this alone: on coming back into a fight (no GameFightTurnStartMessage then, and the
                // turn was let run out while the bot waited for a placement), and on Zia for some turns. Played at once; on coming back,
                // once the fight's state has arrived (a moment later, with a wake-up so as not to wait for the next event).
                _placed = true;
                _turnOpen = _turnToPlay = true;
                _dueSince = DateTime.MinValue;
                _turnOf = _turnRunning = _me;
                if (DateTime.UtcNow - _rejoinedAt < TimeSpan.FromSeconds(20))
                {
                    log("FIGHT back in the fight on this character's turn: playing it");
                    _turnFrom = DateTime.UtcNow.AddSeconds(1.5);
                    _ = WakeAsync(1600);
                }

                break;
            case "GameFightNewRoundMessage":
                _turnOpen = _turnToPlay = false;
                break;
            case "GameFightTurnStartMessage":
                _placed = true;
                if (ToLong(fields["id"]) != _me)
                {
                    _turnOpen = _turnToPlay = false;
                }
                else if (!_turnOpen)
                {
                    if (!_inFight)
                    {
                        // The end told was the other character's (it left the fight): this one is still in it.
                        log("FIGHT still on for this character: its turn comes");
                        _inFight = true;
                    }

                    _turnOpen = _turnToPlay = true;
                    _dueSince = DateTime.MinValue;
                }

                break;
            case "GameFightTurnEndMessage" when ToLong(fields["id"]) == _me:
            case "GameFightEndMessage":
                _turnOpen = _turnToPlay = false;
                break;
        }
    }

    /// <summary>Does what is due in the fight, if anything. Returns whether something was done.</summary>
    private async Task<bool> FightAsync()
    {
        if (!_inFight || (_placed && !_turnToPlay) || Environment.GetEnvironmentVariable("A2B_OBSERVE") == "1" || DateTime.UtcNow < _turnFrom)
        {
            return false;
        }

        if (_dueSince == DateTime.MinValue)
        {
            _dueSince = DateTime.UtcNow;
        }

        var why = WhyNotPlaying();
        if (why.Length > 0)
        {
            if (why != _notPlaying)
            {
                _notPlaying = why;
                log($"FIGHT not playing: {why}");
                Tell("En combat, mais ne joue pas", why);
            }

            return false;
        }

        if (!upstream.CanAct(_me, true))
        {
            return false;
        }

        _notPlaying = string.Empty;
        if (!_placed)
        {
            var known = _monsters.Count > 0 && _myCell >= 0;
            if (!(known && _contextReady && _positions.Length > 0))
            {
                if (DateTime.UtcNow - _fightBegan < PlacementLate)
                {
                    return false;
                }

                log($"FIGHT placement late (client ready={_contextReady}, monsters={_monsters.Count}, my cell={_myCell}, cells={_positions.Length}): going on with what is known");
            }

            _placed = true;
            ReportState();
            Publish();
            try
            {
                if (slot.Settings.Mule || !known)
                {
                    if (slot.Settings.Mule)
                    {
                        await PrepareGearAsync();
                    }

                    await Task.Delay(200, _token);
                    await SendAsync("GameFightReadyMessage", new Dictionary<string, object?> { ["isReady"] = true });
                }
                else
                {
                    await PrepareGearAsync();
                    await PlaceAsync();
                }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log($"FIGHT error while placing: {e.Message}; ready where it stands");
                await SendAsync("GameFightReadyMessage", new Dictionary<string, object?> { ["isReady"] = true });
            }

            return true;
        }

        _turnToPlay = false;
        // Its turn comes: it is alive, if need be again.
        _deadNow = false;
        if (MulePasses())
        {
            log("mule: passing the turn");
            Tell("Passe son tour", "Mode mule activé : il ne joue pas ses combats, même attaqué en récoltant.");
            await PaceAsync(1.2);
            await SendAsync("GameFightTurnFinishMessage", new Dictionary<string, object?> { ["isAfk"] = false });
            return true;
        }

        try
        {
            await PlayTurnAsync();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log($"FIGHT error during the turn: {e.Message}");
            if (_inFight && _turnOpen)
            {
                await SendAsync("GameFightTurnFinishMessage", new Dictionary<string, object?> { ["isAfk"] = false });
            }
        }

        if (_inFight && !_diedThisFight && _monsters.Count > 0 && _castCount.Count == 0 && _castThisTurn.Count == 0
            && !slot.Doing.StartsWith("Abandonne", StringComparison.Ordinal))
        {
            why = book is null ? "les données des sorts manquent"
                : _spells.Count == 0 ? "la liste des sorts du personnage n'est pas arrivée : reconnecte-le"
                : "aucun de ses sorts ne pouvait toucher un monstre à ce tour";
            log($"FIGHT turn ended without a cast: {why} ({_spells.Count} spells known, {_monsters.Count} monster(s))");
            Tell("Tour passé sans lancer de sort", why);
        }

        return true;
    }

    /// <summary>Why the bot leaves the fight to the player (empty when it plays it).</summary>
    private string WhyNotPlaying()
    {
        if (Paused)
        {
            return slot.Yielding ? "une Nouvelle Main est en cours"
                : !slot.Settings.Paused ? "le personnage principal est en pause"
                : slot.StopReason.Length > 0 ? $"le bot s'est arrêté ({slot.StopReason})"
                : "le bot est en pause";
        }

        // In companion mode the hand passes from one character to the other all the time: only said when it lasts.
        return !upstream.CanAct(_me, true) && DateTime.UtcNow - _dueSince > TimeSpan.FromSeconds(8) ? "mode compagnon : le jeu attend l'autre personnage" : string.Empty;
    }
}
