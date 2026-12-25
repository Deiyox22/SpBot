namespace A2B.Relay;

/// <summary>
/// The "route" mode: the dungeons the player listed (Settings.Route), each played once, one after the other, then a stop.
/// Settings.RouteStep is the one under way; it moves on when its boss is beaten, or when it cannot be opened, and is saved,
/// so a restart goes on where the route was.
/// </summary>
internal sealed partial class FightBot
{
    private readonly List<string> _routeMissed = [];

    /// <summary>Bosses beaten since the route last began: a route where nothing could be done is not played again.</summary>
    private int _routeWins;

    private List<int> Route => slot.Settings.Route;

    /// <summary>Out of a dungeon, in the "route" mode: starts the route's dungeon under way, or stops when the route is over.</summary>
    private bool MaybeStartRoute()
    {
        if (_looping || _dungeonDone || BotHub.IsDungeonMap(_mapId) || _inFight)
        {
            return false;
        }

        if (slot.Settings.RouteStep >= Route.Count && !EndOfRoute(true))
        {
            return false;
        }

        _looping = true;
        _runs = 0;
        _dungeonDone = true;
        log($"ROUTE starting at step {slot.Settings.RouteStep + 1} of {Route.Count}: " + string.Join(" > ", Route.Select(BotHub.DungeonName)));
        return true;
    }

    /// <summary>A boss beaten in the "route" mode: its dungeon is done, the route goes on with the next one.</summary>
    private void NoteRouteBoss(bool won)
    {
        if (_mode != "route" || slot.Settings.RouteStep >= Route.Count || Route[slot.Settings.RouteStep] != _dungeonId)
        {
            return;
        }

        log($"ROUTE {BotHub.DungeonName(_dungeonId)} {(won ? "done" : "lost against its boss: the route goes on")} ({slot.Settings.RouteStep + 1}/{Route.Count})");
        _routeWins += won ? 1 : 0;
        if (!won)
        {
            _routeMissed.Add(BotHub.DungeonName(_dungeonId) + " (perdu)");
        }

        slot.Settings.RouteStep++;
        slot.SaveSettings();
    }

    /// <summary>Whether the character won the fight that just ended (GameFightEndMessage, its own result).</summary>
    private bool Won(IReadOnlyDictionary<string, object?> fields) =>
        fields.GetValueOrDefault("results") is List<object?> results
        && results.OfType<IReadOnlyDictionary<string, object?>>().FirstOrDefault(r => r.TryGetValue("id", out var id) && ToLong(id) == _me) is { } mine
        && ToLong(mine["outcome"]) == 2;

    /// <summary>Launches the route's dungeon under way, from anywhere (the server takes the character in); skips one that does not open.</summary>
    private async Task NextRouteAsync()
    {
        while (slot.Settings.RouteStep < Route.Count || (Route.Count > 0 && EndOfRoute(_routeWins > 0)))
        {
            var next = Route[slot.Settings.RouteStep];
            slot.Settings.DungeonId = next;
            if (BotHub.KeyOf(next) is > 0 and var key)
            {
                slot.Settings.KeyGid = key;
            }

            slot.Route = $"{slot.Settings.RouteStep + 1}/{Route.Count} : {BotHub.DungeonName(next)}";
            if (KeysFor(next) == 0 && !OpensWithoutKey(next))
            {
                log($"ROUTE {BotHub.DungeonName(next)}: no key and no Trousseau de clefs for it, skipped");
                _routeMissed.Add(BotHub.DungeonName(next) + " (pas de clé)");
                slot.Settings.RouteStep++;
                slot.SaveSettings();
                continue;
            }

            if (TourmentClosed(next))
            {
                log($"ROUTE {BotHub.DungeonName(next)}: not open in Tourment, skipped");
                _routeMissed.Add(BotHub.DungeonName(next) + " (pas ouvert en Tourment)");
                slot.Settings.RouteStep++;
                slot.SaveSettings();
                continue;
            }

            if (!await SquadMayEnterAsync(next, TourmentTierWanted > 0))
            {
                _dungeonDone = true;
                return;
            }

            _runs++;
            var (entryId, _) = EntryFor(next);
            var map = _mapId;
            foreach (var wait in (int[])[1000, 2000, 3000])
            {
                await Task.Delay(wait, _token);
                if (_mapId != map || _inFight)
                {
                    return;
                }

                if (StopsBeforeEntry)
                {
                    _dungeonDone = true;
                    _runs--;
                    LookAgain();
                    return;
                }

                log($"ROUTE entering {BotHub.DungeonName(next)} ({slot.Settings.RouteStep + 1}/{Route.Count}), keys held {KeysFor(next)}{(OpensWithoutKey(next) ? ", opens without a bag key" : string.Empty)}{EntryText(next)}");
                await upstream.InjectAsync(entryId, _lastEntry, _me, false, _token);
                if (await WaitAsync((name, _) => name == "CurrentMapMessage", 3))
                {
                    return;
                }
            }

            log($"ROUTE {BotHub.DungeonName(next)} did not open: skipped");
            _routeMissed.Add(BotHub.DungeonName(next) + " (refusé)");
            slot.Settings.RouteStep++;
            slot.SaveSettings();
        }

        if (Route.Count == 0)
        {
            EndOfRoute(false);
        }

        if (BotHub.IsDungeonMap(_mapId))
        {
            await ExitDungeonAsync();
        }
    }

    /// <summary>
    /// The route is over: what the player chose for then (Settings.RouteThen): play it again ("loop", true is returned), go farming
    /// ("farm") or to the auto mode ("auto"), or stop ("stop") saying what could not be done.
    /// </summary>
    private bool EndOfRoute(bool again)
    {
        var then = slot.Settings.RouteThen;
        var missed = _routeMissed.Count > 0 ? " (pas faits : " + string.Join(", ", _routeMissed) + ")" : string.Empty;
        if (then == "loop" && again && Route.Count > 0 && !slot.Settings.Paused)
        {
            log($"ROUTE over{missed}: playing it again from the first dungeon");
            slot.Settings.RouteStep = 0;
            slot.SaveSettings();
            _routeWins = 0;
            _routeMissed.Clear();
            return true;
        }

        _looping = false;
        if (slot.Settings.Paused)
        {
            return false;
        }

        if (then is "farm" or "auto" && Route.Count > 0)
        {
            slot.Route = $"Parcours terminé{missed}, passage en {(then == "farm" ? "Farm" : "Auto")}.";
            log($"ROUTE over{missed}: switching to the {then} mode");
            _routeMissed.Clear();
            slot.Settings.RouteStep = 0;
            slot.Settings.Mode = then;
            slot.SaveSettings();
            return false;
        }

        var reason = Route.Count == 0
            ? "Parcours vide : ajoute des donjons dans l'ordre voulu."
            : "Parcours terminé" + (_routeMissed.Count > 0 ? " (pas faits : " + string.Join(", ", _routeMissed) + ")" : string.Empty) + ".";
        slot.Route = reason;
        _routeMissed.Clear();
        log("ROUTE stop: " + reason);
        slot.SetPaused(true, reason);
        return false;
    }
}
