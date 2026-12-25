namespace A2B.Relay;

/// <summary>
/// The creature mode, as the game shows it: one small creature a class, and one for the monsters, the bosses and what they summon
/// (the client's tables Breeds, CreatureBonesTypes and CreatureBonesOverrides). The page has their pictures (web/creatures.png).
/// </summary>
internal static class Creatures
{
    private const int Monster = 1747;
    private const int Boss = 1748;
    private const int Summon = 1765;
    private const int Other = 1749;

    /// <summary>A class's creature, and the first skins of its two bodies.</summary>
    private static readonly (int Breed, int Creature, int Male, int Female)[] Breeds =
    [
        (1, 15, 10, 11), (2, 16, 20, 21), (3, 17, 30, 31), (4, 18, 40, 41), (5, 22, 50, 51), (6, 34, 60, 61),
        (7, 36, 70, 71), (8, 38, 80, 81), (9, 40, 90, 91), (10, 12, 100, 101), (11, 13, 110, 111), (12, 14, 120, 121),
        (13, 1537, 1405, 1407), (14, 1538, 1437, 1438), (15, 1886, 1663, 1664), (16, 3087, 3179, 3180), (17, 3372, 3285, 3286), (18, 3941, 3498, 3499),
    ];

    /// <summary>Every creature there is, in the order of the page's picture.</summary>
    public static IEnumerable<int> All => [Monster, Boss, Summon, Other, .. Breeds.Select(b => b.Creature)];

    public static int OfMonster(long kind, bool summoned) => summoned ? Summon : Sprites.IsBoss(kind) ? Boss : Monster;

    /// <summary>A player's, from the class when it is known, else from the look ({bones|skins|…}).</summary>
    public static int OfPlayer(int breed, string look)
    {
        var skins = look.Split('|');
        var skin = skins.Length > 1 && int.TryParse(skins[1].Split(',')[0], System.Globalization.CultureInfo.InvariantCulture, out var first) ? first : 0;
        var found = Breeds.FirstOrDefault(b => breed > 0 ? b.Breed == breed : skin > 0 && (b.Male == skin || b.Female == skin));
        return found.Creature > 0 ? found.Creature : Other;
    }
}
