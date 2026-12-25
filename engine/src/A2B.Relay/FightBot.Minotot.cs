namespace A2B.Relay;

/// <summary>
/// The Salle du Minotot opens from the hall behind the Minotoror: Lorkos is spoken to there (seen on 24 December when the player did it:
/// action 3, reply 6610 « Utiliser le trousseau de clefs et entrer », then the room). The Table counts it apart from the Minotoror, whose own
/// step is done as soon as he is beaten: the bot goes in when the Minotot is wanted.
/// </summary>
internal sealed partial class FightBot
{
    private const int MinototDungeon = 53;
    private const int Lorkos = 783;
    private const long MinototHall = 34473476;
    private const long MinototRoom = 34472450;
    private const int MinototTries = 3;

    /// <summary>The bunch of keys, else the key of the room.</summary>
    private static readonly int[] MinototReplies = [6610, 2841];

    private (long Map, long Id) _lorkos;
    private DateTime _lorkosAt;
    private int _lorkosTries;

    private void NoteLorkos(IReadOnlyDictionary<string, object?> actor)
    {
        if (!Zia && actor.TryGetValue("npcId", out var id) && id is not null && ToLong(id) == Lorkos)
        {
            _lorkos = (_mapId, ToLong(actor["contextualId"]));
        }
    }

    /// <summary>The dungeon whose boss was just fought: the Minotot's room is its own, whatever was being launched meanwhile (24 Dec, 15:22:56).</summary>
    private int PlayedDungeon => Zia ? _dungeonId : _mapId == MinototRoom ? MinototDungeon
        // Still in the room of the dungeon before, the next one having been refused: Klime's defeats were counted for dungeon 165 (24 Dec).
        : BotHub.IsDungeonMap(_mapId) && !BotHub.HasRoom(_dungeonId, _mapId) && BotHub.DungeonOf(_mapId) is { } here ? here : _dungeonId;

    private bool WantsMinotot() => _mode switch
    {
        "table" => _table?.Dungeons.Any(d => d.Id == MinototDungeon && !d.Done) == true && !_tableDone.Contains(MinototDungeon) && !_tableSkipped.Contains(MinototDungeon),
        "dungeon" or "auto" or "route" => _dungeonId == MinototDungeon && !_dungeonDone,
        _ => false,
    };

    /// <summary>In the hall: asks Lorkos for the Minotot's room (<paramref name="follows"/>: the leader is already in it). Returns whether the hall was handled here.</summary>
    private async Task<bool> AskForMinototAsync(bool follows = false)
    {
        if (Zia || _mapId != MinototHall || _groups.Count > 0 || _inFight || Paused || !(follows || WantsMinotot()) || _lorkosTries >= MinototTries)
        {
            return false;
        }

        if (_lorkos.Map != _mapId || DateTime.UtcNow - _lorkosAt < TimeSpan.FromSeconds(8))
        {
            return true;
        }

        if (!follows && !await GatherSquadAsync())
        {
            return true;
        }

        await WaitClientQuietAsync();
        if (_inFight || Paused || _mapId != MinototHall)
        {
            return true;
        }

        _lorkosAt = DateTime.UtcNow;
        _lorkosTries++;
        log("MINOTOT speaking to Lorkos");
        Tell("Va chez le Minotot", "Parle à Lorkos pour entrer dans sa salle");
        if (await SpeakAsync(_lorkos.Id, 3, MinototReplies, [], false, 2, []))
        {
            _lorkosTries = 0;
            if (!follows)
            {
                slot.Settings.DungeonId = MinototDungeon;
                _dungeonDone = false;
            }

            log("MINOTOT in his room");
            return true;
        }

        if (_inFight)
        {
            return true;
        }

        await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        if (_lorkosTries < MinototTries)
        {
            log("MINOTOT Lorkos did not let the character in: trying again");
            return true;
        }

        log("MINOTOT Lorkos does not let the character in: left aside");
        Tell("Laisse le Minotot", "Lorkos ne le laisse pas entrer (clef ou trousseau manquant)");
        if (!follows && _mode == "table")
        {
            _tableSkipped.Add(MinototDungeon);
        }

        return false;
    }
}
