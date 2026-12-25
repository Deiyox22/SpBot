namespace A2B.Relay;

/// <summary>
/// The end of a dungeon and the next entry: "Après ce donjon" (Settings.StopAfterDungeon), and the dungeon or the mode changed by the
/// player while the loop runs. Both were wrong on 17 Dec: the boss's win took the character straight outside, where the stop was not
/// looked at, and the next entry was the one remembered when the loop started, whatever dungeon had been chosen since.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>A boss was fought (won, or lost and the dungeon over) and nothing was entered since; _dungeonDone alone is also set to enter the first dungeon.</summary>
    private bool _dungeonFinished;

    /// <summary>Zia's dungeon mode: the last map looked at was inside a dungeon.</summary>
    private bool _wasInZiaDungeon;

    /// <summary>The mode the dungeon loop was started in.</summary>
    private string _loopMode = string.Empty;

    /// <summary>Whether <see cref="_lastEntry"/> is a launch of the player's own, kept as it is (Tourment tier, stake) for that dungeon.</summary>
    private bool _entryByHand;

    /// <summary>The key <see cref="_keysAtStart"/> counts.</summary>
    private int _keysAtStartOf;

    private bool _looping
    {
        get;
        set
        {
            field = value;
            if (value)
            {
                _loopMode = _mode;
                _dungeonFinished = false;
            }
        }
    }

    /// <summary>Whether the player asked, before the next entry, for the bot to stop.</summary>
    private bool StopsBeforeEntry => slot.Settings.Paused || (_dungeonFinished && slot.Settings.StopAfterDungeon);

    /// <summary>At the end of a boss fight: a Songe's boss ends no dungeon, nor does one met in the world.</summary>
    private void NoteDungeonBoss() => _dungeonFinished = _mode != "dreams" && (_looping || BotHub.IsDungeonMap(_mapId));

    /// <summary>"Après ce donjon": the boss is fought; the character leaves when it is still inside, and the bot stops. True when it did.</summary>
    private async Task<bool> StopAfterDungeonAsync()
    {
        var inside = BotHub.IsDungeonMap(_mapId) || OnExitMap;
        if (_mode == "zdungeon")
        {
            // Zia names no boss in its fights (21 Dec, Donjon des Forgerons: runs went on after "Après ce donjon"): there, a dungeon is over
            // once the character is back outside, won or lost.
            _dungeonFinished |= !inside && _wasInZiaDungeon;
            _wasInZiaDungeon = inside;
        }

        if (!_dungeonFinished || !slot.Settings.StopAfterDungeon || (inside && _groups.Count > 0 && !_leavesRoom))
        {
            return false;
        }

        _dungeonDone = _dungeonFinished = _looping = false;
        log("DUNGEON over: stopping after this dungeon, as asked");
        if (inside)
        {
            await ExitDungeonAsync();
        }

        const string reason = "donjon terminé";
        slot.SetPaused(true, reason);
        log($"stopped by itself: {reason}");
        Publish();
        return true;
    }

    /// <summary>Outside, the loop follows what the player changed since it started: the mode, or the dungeon.</summary>
    private void FollowChoice()
    {
        if (!_looping || BotHub.IsDungeonMap(_mapId))
        {
            return;
        }

        if (_loopMode != _mode)
        {
            log($"DUNGEON the mode is now {_mode}: the loop of the {_loopMode} mode is over");
            _looping = _dungeonDone = _dungeonFinished = false;
            Publish();
        }
        else if (!_dungeonDone && !_entryByHand && _mode is "auto" or "dungeon" && _lastEntry is not null && EntryDungeon() != _dungeonId)
        {
            // The entry under way was for the other dungeon: the one chosen now is entered.
            _dungeonDone = true;
        }
    }

    /// <summary>The next entry is for the dungeon chosen now; the player's own launch is kept when it is for that one.</summary>
    private void ChooseEntry()
    {
        var before = EntryDungeon();
        if (before != _dungeonId)
        {
            log($"DUNGEON {BotHub.DungeonName(_dungeonId)} is chosen now, no longer {BotHub.DungeonName(before)}");
            _runs = 0;
        }

        if (before != _dungeonId || !_entryByHand)
        {
            EntryFor(_dungeonId);
        }
    }

    /// <summary>The dungeon of the last entry: a var short at the start of both launches.</summary>
    private int EntryDungeon()
    {
        var value = 0;
        for (var i = 0; _lastEntry is { } body && i < body.Length && i < 3; i++)
        {
            value |= (body[i] & 0x7F) << (7 * i);
            if ((body[i] & 0x80) == 0)
            {
                break;
            }
        }

        return (ushort)value;
    }

    /// <summary>Looks at the map again through the events, so that a stop or a change is seen first.</summary>
    private void LookAgain() => _events.Writer.TryWrite(("duo:bound", new Dictionary<string, object?>()));

    /// <summary>The keys gained are counted for the key followed: another one starts from what is held (it showed -55 after a change).</summary>
    private void CountKeysFrom(long held)
    {
        if (_keysAtStart >= 0 && _keysAtStartOf != _keyGid)
        {
            _keysAtStart = held;
        }

        _keysAtStartOf = _keyGid;
    }
}
