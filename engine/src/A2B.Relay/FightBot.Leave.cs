namespace A2B.Relay;

/// <summary>
/// The fight left because the player asked for it from the page ("Abandonner", over the map): the same message as the fight's own
/// "Abandonner" button, sent by the main character and by its companion, whether the bot plays or is stopped.
/// </summary>
internal sealed partial class FightBot
{
    private bool _leftByPlayer;
    private DateTime _leaveSentAt = DateTime.MinValue;

    /// <summary>
    /// True once this character has left the fight as asked. In companion mode each one can only do so at its own moment: until then the
    /// request waits, and is looked at again at every event.
    /// </summary>
    private async Task<bool> LeaveOnRequestAsync()
    {
        var owner = leader ?? slot;
        if (!owner.LeaveFight)
        {
            return false;
        }

        if (!_inFight)
        {
            if (!IsCompanion)
            {
                slot.LeaveFight = false;
            }

            return false;
        }

        // Out of it already, or asked a moment ago: once more only if the server has let it go on.
        if ((_leftByPlayer && _diedThisFight) || DateTime.UtcNow - _leaveSentAt < TimeSpan.FromSeconds(8))
        {
            return true;
        }

        if (!upstream.CanAct(_me, true))
        {
            return false;
        }

        _leaveSentAt = DateTime.UtcNow;
        _gaveUp = _leftByPlayer = true;
        owner.GaveUpFight = true;
        _leftWhy = "Quitté à ta demande";
        log("LEAVE the player asked for it: leaving the fight");
        Tell("Abandonne le combat", "À ta demande.");
        await SendAsync("GameContextQuitMessage", new Dictionary<string, object?>());
        return true;
    }
}
