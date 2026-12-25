namespace A2B.Relay;

/// <summary>
/// A boss lost. Alea leaves the character in the boss's room, and the group comes back a second later: it is fought again, the dungeon is
/// not over. On 20 Dec (15:03, Laboratoire de Nileza) the defeat counted as the end of the dungeon, and the bot paid another entry.
/// The dungeon is only over when the character was thrown out, when its Tourment run ended with the defeat, or when nothing comes back.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>
    /// In the route and Table modes, which have other dungeons to play: defeats before going on with the next one. Two, asked by the player on
    /// 24 December: with five, the bot spent a minute on each defeat against the Tengu Givrefoux.
    /// </summary>
    private const int BossTries = 2;

    /// <summary>The defeats in each dungeon of the Table since its last win, whether the character stayed in the room or was thrown out.</summary>
    private readonly Dictionary<int, int> _tableLosses = [];

    /// <summary>How long a boss's room may stay empty after a defeat (another team can have taken the group).</summary>
    private static readonly TimeSpan BossBack = TimeSpan.FromSeconds(45);

    private bool _bossLost;
    private int _bossLosses;
    private DateTime _bossLostAt = DateTime.MinValue;
    private long _bossLostMap;

    /// <summary>Given up from inside the room: the next dungeon is entered, the group of this one is left alone.</summary>
    private bool _leavesRoom;

    /// <summary>At the end of a fight in a room before the boss's: in the Table and route modes its defeats count like the boss's.</summary>
    private void NoteRoomEnd(bool won)
    {
        if (won)
        {
            _bossLost = false;
        }
        else if (_mode is "table" or "route" && !IsCompanion && !Follows && BotHub.IsDungeonMap(_mapId))
        {
            NoteBossEnd(false);
        }
    }

    /// <summary>At the end of a boss's fight.</summary>
    private void NoteBossEnd(bool won)
    {
        _leavesRoom = false;
        if (_mode == "arena")
        {
            // A soul stone's bosses end no dungeon.
            return;
        }

        if (won || Zia || _mode == "dreams" || !BotHub.IsDungeonMap(_mapId))
        {
            BossOver(won);
            return;
        }

        _bossLost = true;
        _bossLosses++;
        if (_mode == "table")
        {
            _tableLosses[PlayedDungeon] = _tableLosses.GetValueOrDefault(PlayedDungeon) + 1;
        }

        _bossLostAt = DateTime.UtcNow;
        _bossLostMap = _mapId;
    }

    private void BossOver(bool won)
    {
        _bossLost = false;
        _bossLosses = 0;
        _dungeonDone = true;
        NoteUnhandledBoss(won);
        NoteDungeonBoss();
        NoteTableBoss(won);
        NoteRouteBoss(won);
    }

    /// <summary>Back on a map after a boss lost: whether the dungeon goes on.</summary>
    private void NoteBossLost()
    {
        if (!_bossLost)
        {
            return;
        }

        var inside = BotHub.IsDungeonMap(_mapId);
        var why = !inside ? "thrown out"
            : _lastEntryName == "TourmentLaunchRequestMessage" && _looping && _tourmentRun is null ? "its Tourment run ended"
            : _mode is "route" or "table" && Math.Max(_bossLosses, _mode == "table" ? _tableLosses.GetValueOrDefault(PlayedDungeon) : 0) >= BossTries ? $"{_bossLosses} defeats in a row"
            : _groups.Count == 0 && DateTime.UtcNow - _bossLostAt > BossBack ? "the boss did not come back"
            : string.Empty;
        if (why.Length == 0)
        {
            Tell("Retente le boss", _groups.Count > 0 ? $"Défaite {_bossLosses} : le donjon continue." : "Attend que le boss revienne dans la salle.");
            return;
        }

        log($"DUNGEON boss lost: this dungeon is over ({why})");
        _dungeonLost = false;
        BossOver(false);
        _dungeonFinished = true;
        _leavesRoom = inside;
    }
}
