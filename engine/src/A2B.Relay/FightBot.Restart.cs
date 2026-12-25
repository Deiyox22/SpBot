namespace A2B.Relay;

/// <summary>
/// What sets the bot going again: the player starting it after a pause, a fight left without its end being told, a dungeon lost or given up,
/// a refusal of the server's. Nothing here waits in silence: each wait has its reason in the window and in the log. On 17 Dec the bot,
/// started again outside a finished dungeon, stood still for good: every message it acts on had come while it was stopped.
/// </summary>
internal sealed partial class FightBot
{
    private const int AbandonsBeforeStop = 3;

    private static readonly int[] RetrySeconds = [5, 10, 20, 40, 80, 160, 300];

    /// <summary>A fight of a dungeon was lost or left: outside, the dungeon is over.</summary>
    private bool _dungeonLost;

    private (int Dungeon, int Count) _abandons;

    /// <summary>Until when nothing is launched, after refusals.</summary>
    private DateTime _launchNotBefore = DateTime.MinValue;

    private DateTime _mapAsked = DateTime.MinValue;
    private DateTime _stillSince = DateTime.MinValue;
    private DateTime _stillLogged = DateTime.MinValue;
    private string _stillWhy = string.Empty;

    private void Restarted() => _events.Writer.TryWrite(("restart", new Dictionary<string, object?>()));

    /// <summary>The player started the bot: what it waited for is forgotten, and it looks at once.</summary>
    private void NoteRestart()
    {
        _attacked = 0;
        _failedGroups.Clear();
        ForgetArena();
        _launchNotBefore = DateTime.MinValue;
        _abandons = default;
        _bossLostAt = DateTime.UtcNow;
        _entryRetries = _dreamStartRefused = _dreamLaunchRefused = 0;
        Tell(_inFight ? "Reprend le combat" : "Repart", _inFight ? "Joue à son prochain tour." : "Regarde où il en est.");
        if (_inFight || IsCompanion || Follows)
        {
            return;
        }

        FollowChoice();
        if (BotHub.IsDungeonMap(_mapId) || !(_looping || _dungeonFinished))
        {
            return;
        }

        // Outside, whatever happened meanwhile: the next dungeon is entered from here.
        log("DUNGEON started again outside: entering the next one");
        if (_mode is "dungeon" or "auto" && _lastEntry is not null)
        {
            _looping = true;
            _dungeonDone = true;
        }
        else
        {
            _looping = _dungeonDone = _dungeonFinished = false;
        }
    }

    /// <summary>Waits longer after each refusal in a row (5 s to 5 min) and says why; returns the seconds.</summary>
    private int RetryLater(int refusals, string doing, string why)
    {
        var seconds = RetrySeconds[Math.Clamp(refusals - 1, 0, RetrySeconds.Length - 1)];
        _launchNotBefore = DateTime.UtcNow.AddSeconds(seconds);
        log($"RETRY in {seconds} s (refusal {refusals}): {why}");
        Tell(doing, $"{why} : nouvel essai dans {seconds} s.");
        return seconds;
    }

    private bool WaitsToRetry => DateTime.UtcNow < _launchNotBefore;

    /// <summary>The character is back on the map although no end of its fight was told (it left the fight, or the message was missed).</summary>
    private void FightGone(string how)
    {
        if (!_inFight)
        {
            return;
        }

        log($"FIGHT over without its end being told ({how}): counted as lost");
        Apply("GameFightEndMessage", new Dictionary<string, object?>
        {
            ["duration"] = 0L,
            ["results"] = new List<object?> { new Dictionary<string, object?> { ["$type"] = "FightResultPlayerListEntry", ["id"] = (double)_me, ["outcome"] = 0L } },
        });
    }

    /// <summary>At the end of a fight: a dungeon lost, and the fights given up in a row against the same dungeon.</summary>
    private void NoteDungeonFight(bool won)
    {
        _dungeonLost = !won && _mode != "dreams" && (_looping || BotHub.IsDungeonMap(_mapId));
        _lostTo = _dungeonLost ? (NamesOf(_monsters.Keys.Where(_kindOf.ContainsKey).Select(m => _kindOf[m])), _leftWhy.StartsWith("Abandonné", StringComparison.Ordinal)) : (string.Empty, false);
        if (won && _boss)
        {
            _abandons = default;
        }

        if (!_dungeonLost || IsCompanion || Follows || !_leftWhy.StartsWith("Abandonné", StringComparison.Ordinal))
        {
            return;
        }

        var dungeon = _lastEntry is null ? _dungeonId : EntryDungeon();
        _abandons = (dungeon, _abandons.Dungeon == dungeon ? _abandons.Count + 1 : 1);
        var who = NamesOf(_monsters.Keys.Where(_kindOf.ContainsKey).Select(m => _kindOf[m]));
        log($"DUNGEON fight left in {BotHub.DungeonName(dungeon)} ({_abandons.Count}/{AbandonsBeforeStop} in a row): {who} cannot be hurt");
        if (_abandons.Count >= AbandonsBeforeStop)
        {
            // Each entry costs a key: CheckRequests stops the bot with this reason.
            _abandons = default;
            _unmanagedBoss = $"{AbandonsBeforeStop} abandons de suite dans {BotHub.DungeonName(dungeon)} : le bot ne peut pas blesser {who}";
        }
    }

    /// <summary>Thrown out of a dungeon by a lost fight, its boss's or not: that dungeon is over.</summary>
    private void NoteThrownOut()
    {
        if (!_dungeonLost || BotHub.IsDungeonMap(_mapId))
        {
            return;
        }

        _dungeonLost = false;
        if (_looping && !_dungeonDone)
        {
            log("DUNGEON thrown out by a lost fight: this dungeon is over");
            _dungeonDone = _dungeonFinished = true;
        }
    }

    /// <summary>
    /// Nothing has happened for a while. What keeps the bot from looking at the map is said, and the map is asked for again when it never came.
    /// </summary>
    private async Task SayStillAsync()
    {
        var acts = upstream.CanAct(_me, _inFight);
        var why = Paused || IsCompanion || _me == 0 ? string.Empty
            : _inFight ? (_turnOpen || !acts ? $"en combat, tour {(_turnOpen ? "ouvert" : "d'un autre")}" : "en combat, attend son tour")
            : !acts ? "le jeu n'a pas rendu la main au personnage"
            : !_mapReady || _myCell < 0 ? "la carte n'est pas arrivée"
            : string.Empty;
        if (why != _stillWhy)
        {
            (_stillWhy, _stillSince, _stillLogged) = (why, DateTime.UtcNow, DateTime.MinValue);
        }

        var still = DateTime.UtcNow - _stillSince;
        if (why.Length == 0 || still < TimeSpan.FromSeconds(_inFight ? 60 : 12))
        {
            return;
        }

        if (DateTime.UtcNow - _stillLogged > TimeSpan.FromSeconds(60))
        {
            // Enough to tell afterwards why it stood still (17 Dec: two such stops left no trace).
            _stillLogged = DateTime.UtcNow;
            var duo = upstream.Duo;
            log($"STILL for {still.TotalSeconds:0} s: {why} (mode {_mode}, map {_mapId} ready={_mapReady} cell={_myCell}, fight={_inFight} placed={_placed} monsters={_monsters.Count}, "
                + $"looping={_looping} done={_dungeonDone} finished={_dungeonFinished}, songe active={_dream.Active} control={_dream.CanControl} fightDone={_dream.FightDone}, "
                + $"duo={(duo is null ? "no" : $"context {duo.Context} ready={duo.Ready} main acts={duo.Actor == _me}")})");
            Tell("Attend", $"{char.ToUpperInvariant(why[0])}{why[1..]}.");
        }

        if (!_inFight && acts && _mapId > 0 && DateTime.UtcNow - _mapAsked > TimeSpan.FromSeconds(30))
        {
            _mapAsked = DateTime.UtcNow;
            log($"asking for map {_mapId} again");
            await SendAsync("MapInformationsRequestMessage", new Dictionary<string, object?> { ["mapId"] = _mapId });
        }
    }
}
