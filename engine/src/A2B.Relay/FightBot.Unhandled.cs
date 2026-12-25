namespace A2B.Relay;

/// <summary>
/// The dungeons the bot does not manage yet: refused by the game, lost to their boss, or left to the player. Kept in unhandled-dungeons.json and
/// shown in the app, so that they can be worked on. A dungeon leaves the list when its boss is beaten.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>What was left standing in the last fight lost in a dungeon, and whether the bot gave it up unable to hurt it.</summary>
    private (string Foes, bool Unhurt) _lostTo = (string.Empty, false);

    private string UnhandledPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "unhandled-dungeons.json");

    private void NoteUnhandled(int dungeon, string why, string foes = "", bool once = false)
    {
        if (dungeon <= 0 || Zia || IsCompanion)
        {
            return;
        }

        if (BotHub.NoteUnhandled(UnhandledPath, dungeon, why, foes, slot.Name, once))
        {
            log($"UNHANDLED {BotHub.DungeonName(dungeon)}: {why}{(foes.Length > 0 ? $" (left: {foes})" : string.Empty)}");
        }
    }

    /// <summary>A dungeon is over: beaten, it leaves the list; lost, it joins it with what beat the team.</summary>
    private void NoteUnhandledBoss(bool won)
    {
        if (Zia || _mode is "dreams" or "arena")
        {
            return;
        }

        if (won)
        {
            BotHub.ForgetUnhandled(UnhandledPath, PlayedDungeon);
        }
        else
        {
            NoteUnhandled(PlayedDungeon, _hallWhy.Length > 0 ? _hallWhy : _lostTo.Unhurt ? "Le bot n'arrive pas à blesser le boss" : "Combat du boss perdu", _lostTo.Foes);
        }

        (_lostTo, _hallWhy) = ((string.Empty, false), string.Empty);
    }
}
