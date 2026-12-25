namespace A2B.Relay;

/// <summary>
/// How a game message shows in the journal: its fields cut at 200 characters, and for the busiest fight messages, which filled more than
/// half of each day's journal (about 40 MB a game, 20 Dec), their name alone. The fights themselves are kept apart (fight-records).
/// </summary>
internal static class LogLines
{
    private static readonly HashSet<string> NameOnly =
    [
        "GameActionFightDispellableEffectMessage", "GameActionFightSpellCastMessage", "GameActionFightDispellSpellMessage",
        "GameActionFightDispellEffectMessage", "RefreshCharacterStatsMessage", "SequenceStartMessage", "SequenceEndMessage",
        "GameEntitiesDispositionMessage", "FighterStatsListMessage", "BasicNoOperationMessage", "Alea12103", "Alea12215", "Alea12216",
    ];

    public static string Fields(string name, string? text) =>
        text is null || NameOnly.Contains(name) ? string.Empty : text.Length > 200 ? text[..200] + "…" : text;
}
