namespace A2B.Relay;

/// <summary>
/// A mule passes its turns while the others fight. When the one who hits is dead, that left everybody passing until the last one fell, or for
/// ever (Jordan's team in the arena, Nileza, 22 Dec: Rubyy dead, seven mules left). The mule then plays to end the fight.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>
    /// Whether a mule leads the way out of fights (its dungeons, its Table, its farming) and only passes its turns: somebody who plays is with
    /// it, its companion or a character that follows it. Alone it would lose every fight, so it starts none; harvesting needs nobody.
    /// </summary>
    private bool MuleActs => !IsCompanion && !Follows
        && (_mode == "harvest"
            || (PartnerNow() != 0 && BotHub.Slots.TryGetValue(slot.Id + "-duo", out var mate) && !mate.Settings.Mule)
            || BotHub.Slots.Values.Any(s => s != slot && !s.IsCompanion && !s.Settings.Paused && !s.Settings.Mule && s.Squad.Id != 0 && SquadPlan.Same(s.Settings.Follow, slot.Name)));

    private bool _mateFell;
    private bool _mulePlays;
    private int _mateHits;
    private int _mateHitsSeen = -1;

    /// <summary>The character is dead now: its turn is over, whatever was planned.</summary>
    private bool _deadNow;

    private void TrackTeam(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightStartingMessage" or "GameFightEndMessage":
                (_mateFell, _mulePlays, _mateHits, _mateHitsSeen, _deadNow) = (false, false, 0, -1, false);
                break;
            case "GameActionFightDeathMessage":
                _mateFell |= ToLong(fields["targetId"]) > 0 && ToLong(fields["targetId"]) != _me;
                _deadNow |= ToLong(fields["targetId"]) == _me;
                break;
            case "GameActionFightLifePointsLostMessage" or "GameActionFightLifeAndShieldPointsLostMessage"
                when ToLong(fields["targetId"]) < 0 && ToLong(fields["sourceId"]) > 0 && ToLong(fields["sourceId"]) != _me && Signed(fields["loss"]) > 0:
                _mateHits++;
                break;
        }
    }

    /// <summary>
    /// Whether the mule passes this turn. It stops passing, for the rest of the fight, once a team-mate is dead and it is the last one, or nobody
    /// else hurt a monster since its last turn: so another fighter still at work keeps the fight, whoever plays it.
    /// </summary>
    private bool MulePasses()
    {
        if (!slot.Settings.Mule || _mulePlays)
        {
            return false;
        }

        var alone = !_allies.Keys.Any(a => a > 0 && a != _me);
        if (_mateFell && (alone || _mateHitsSeen == _mateHits))
        {
            _mulePlays = true;
            log("mule: a team-mate is dead and nobody hits any more, it plays to end the fight");
            Tell("La mule se bat", "Un équipier est mort et plus personne ne frappe : elle joue pour finir le combat.");
            return false;
        }

        _mateHitsSeen = _mateHits;
        return true;
    }
}
