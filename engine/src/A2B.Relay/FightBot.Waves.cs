namespace A2B.Relay;

/// <summary>
/// The fights whose monsters come in waves. As the game's client reads them: GameFightNewWaveMessage tells the wave's number, its team and
/// the turns before the next one, then GameFightSynchronizeMessage, the list of all the fighters, holds the monsters of the new wave; they
/// are in no other message (recorded on 17 Dec in the Fabrique de Malléfisk, both messages twice in a row). The bot read neither: once the first wave was dead it saw no monster, and passed every turn.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>How long an empty field is looked at before the turn ends. The server ends a won fight about 1.2 s after the last death (17 Dec).</summary>
    private const double EmptyFieldSeconds = 3;

    private int _wave;

    private void TrackWaves(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _wave = 0;
                break;
            case "GameFightNewWaveMessage" when _inFight:
                _wave = (int)ToLong(fields["id"]);
                log($"WAVE {_wave} of team {ToLong(fields["teamId"])}, next one in {ToLong(fields["nbTurnBeforeNextWave"])} turn(s)");
                break;
            case "GameFightSynchronizeMessage" when _inFight && fields.GetValueOrDefault("fighters") is List<object?> fighters:
                ReadFighters([.. fighters.OfType<IReadOnlyDictionary<string, object?>>()]);
                break;
        }
    }

    /// <summary>The list of all the fighters: the enemies not seen yet come in, the dead go, the others are where it says.</summary>
    private void ReadFighters(List<IReadOnlyDictionary<string, object?>> fighters)
    {
        static IReadOnlyDictionary<string, object?>? Spawn(IReadOnlyDictionary<string, object?> fighter) => fighter.GetValueOrDefault("spawnInfo") as IReadOnlyDictionary<string, object?>;
        static long? TeamOf(IReadOnlyDictionary<string, object?>? fighter) => fighter is not null && Spawn(fighter)?.GetValueOrDefault("teamId") is { } team ? ToLong(team) : null;

        var myTeam = TeamOf(fighters.Find(f => ToLong(f["contextualId"]) == _me));
        var arrived = new List<long>();
        foreach (var fighter in fighters)
        {
            var id = ToLong(fighter["contextualId"]);
            if (Spawn(fighter)?.GetValueOrDefault("alive") is false)
            {
                _monsters.Remove(id);
                _allies.Remove(id);
                continue;
            }

            if ((fighter.GetValueOrDefault("disposition") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault("cellId") is not { } at || ToLong(at) is not (>= 0 and < 560))
            {
                // Hidden, or not on the field yet.
                continue;
            }

            if (id >= 0 || _monsters.ContainsKey(id))
            {
                Track(id, fighter["disposition"] as IReadOnlyDictionary<string, object?>, null);
                continue;
            }

            // Our own summons have negative ids too: without both teams known, only a monster nobody on our side summoned is an enemy.
            if (_creatures.ContainsKey(id) || _ourSummons.Contains(id) || (myTeam is not null && TeamOf(fighter) == myTeam))
            {
                continue;
            }

            // Read as the message that shows one fighter is: its kind, its rule, its life and its resistances.
            Apply("GameFightShowFighterMessage", new Dictionary<string, object?> { ["informations"] = fighter });
            if (_monsters.ContainsKey(id))
            {
                arrived.Add(id);
                if ((fighter.GetValueOrDefault("stats") as IReadOnlyDictionary<string, object?>)?.GetValueOrDefault("summoned") is true)
                {
                    _summoned.Add(id);
                }
            }
        }

        if (arrived.Count > 0)
        {
            // What was worked out without them no longer holds.
            _threat.Clear();
            _damageMemo.Clear();
            _hopelessTurns = 0;
            log($"WAVE {arrived.Count} new monster(s) on the field: {string.Join(' ', arrived.Select(m => $"{m}@{_monsters[m]}"))}");
        }
    }

    /// <summary>
    /// No monster left during the character's turn: either the fight ends or a wave comes in. Waits for one of the two; true when monsters
    /// came and the same turn goes on, with the points left.
    /// </summary>
    private async Task<bool> NextWaveAsync()
    {
        if (!_inFight || !_turnOpen || _diedThisFight || _monsters.Count > 0)
        {
            return false;
        }

        await WaitAsync((_, _) => !_inFight || !_turnOpen || _monsters.Count > 0, EmptyFieldSeconds);
        if (!_inFight || !_turnOpen || _diedThisFight || _monsters.Count == 0)
        {
            return false;
        }

        // The rest of what comes with the wave: recorded on 17 Dec, each monster is invulnerable until its own first turn begins.
        await WaitAsync((_, _) => !_inFight || !_turnOpen, 0.3);
        log($"WAVE the turn goes on with {_apLeft} AP and {MpLeft} MP");
        return _inFight && _turnOpen;
    }

    /// <summary>Ends the character's turn, unless the fight or the turn ended by itself meanwhile.</summary>
    private async Task EndTurnAsync()
    {
        await PaceAsync(0.7);
        DrainFightEvents();
        if (_inFight && _turnOpen)
        {
            await SendAsync("GameFightTurnFinishMessage", new Dictionary<string, object?> { ["isAfk"] = false });
        }
    }
}
