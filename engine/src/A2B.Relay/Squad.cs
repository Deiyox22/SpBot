namespace A2B.Relay;

/// <summary>What a character's bot tells the others of the same relay, replaced whole at each change.</summary>
internal sealed record SquadState(long Id, string Name)
{
    /// <summary>The second character of the same account (duo mode), 0 without one: the server may name either for the pair.</summary>
    public long Companion { get; init; }

    public long Map { get; init; }

    public bool MapReady { get; init; }

    public bool InDungeon { get; init; }

    public bool InFight { get; init; }

    public int FightId { get; init; }

    /// <summary>The leader of its team in that fight, whom one joins.</summary>
    public long Team { get; init; }

    /// <summary>The fight waits for its fighters to be ready: it can still be joined.</summary>
    public bool Placing { get; init; }

    public bool Boss { get; init; }

    public long Party { get; init; }

    public long PartyChief { get; init; }

    public int PartySize { get; init; }

    public int PartyMax { get; init; }

    /// <summary>The dungeon its bot (or its player) last asked to enter with the group, and when.</summary>
    public int Launch { get; init; }

    public bool LaunchTourment { get; init; }

    public DateTime LaunchAt { get; init; }

    /// <summary>A Songe is under way for it.</summary>
    public bool Dream { get; init; }

    /// <summary>A follower too far to walk asks its leader for the group's teleport.</summary>
    public bool WantsTeleport { get; init; }

    public bool KeyRing { get; init; }

    /// <summary>The dungeons it can enter now without a key of the bag, and the keys of its bag.</summary>
    public IReadOnlySet<int> Opens { get; init; } = Nothing;

    public IReadOnlySet<int> Keys { get; init; } = Nothing;

    public bool Is(long id) => id != 0 && (id == Id || id == Companion);

    private static readonly HashSet<int> Nothing = [];
}

/// <summary>An offer the server made to a follower.</summary>
internal sealed record SquadOffer(long From, long What, DateTime At);

/// <summary>What a follower remembers between two looks.</summary>
internal sealed class SquadMemory
{
    /// <summary>The invitation (What: the party), the group's teleport (What: the map) and the dungeon (What: its id) offered, not answered yet.</summary>
    public SquadOffer? Invitation { get; set; }

    public SquadOffer? Teleport { get; set; }

    public SquadOffer? Dungeon { get; set; }

    public int JoinFight { get; set; }

    public int JoinTries { get; set; }

    public DateTime JoinAt { get; set; }

    /// <summary>Since when the leader is on another map.</summary>
    public DateTime ApartSince { get; set; } = DateTime.MinValue;

    public DateTime LeaveAt { get; set; }

    public int LeaveTries { get; set; }

    public DateTime WellAt { get; set; }
}

internal enum SquadMove
{
    Wait,
    AcceptInvitation,
    AcceptTeleport,
    AcceptDungeon,
    JoinFight,
    GoToWell,
    GoToLeader,
    LeaveDungeon,
}

/// <summary>What a follower does next, and what the interface says of it.</summary>
internal sealed record SquadStep(SquadMove Move, string Why);

/// <summary>
/// The decisions of "follow the leader", without sending anything, so that they can be checked out of the game (tools/SquadTest).
/// A follower is another account, with its own connection and bot, on the same relay; the companion of the duo mode is not concerned.
/// </summary>
internal static class SquadPlan
{
    /// <summary>The Puits des Songes: anyone may go there by itself.</summary>
    public const long WellMap = 195559424;

    /// <summary>The most characters in a Songe.</summary>
    public const int DreamSize = 4;

    private const int JoinTries = 3;
    private static readonly TimeSpan OfferLife = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan LaunchLife = TimeSpan.FromSeconds(90);

    /// <summary>One character as the choice of a leader sees it.</summary>
    public sealed record Choice(string Name, string Follow, bool Companion);

    /// <summary>Why <paramref name="me"/> cannot follow <paramref name="wanted"/>, or an empty text. A leader follows nobody, so no loop can be made.</summary>
    public static string Refusal(string me, string wanted, IReadOnlyCollection<Choice> all)
    {
        if (wanted.Length == 0)
        {
            return string.Empty;
        }

        if (Same(me, wanted))
        {
            return "un personnage ne peut pas se suivre lui-même";
        }

        if (all.Any(c => c.Companion && Same(c.Name, me)))
        {
            return "un compagnon suit déjà son propre compte";
        }

        if (all.FirstOrDefault(c => !c.Companion && Same(c.Name, wanted)) is { Follow.Length: > 0 } busy)
        {
            return $"{wanted} suit déjà {busy.Follow}";
        }

        return all.FirstOrDefault(c => !c.Companion && Same(c.Follow, me)) is { } follower ? $"{follower.Name} suit déjà ce personnage" : string.Empty;
    }

    public static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>What a free follower (out of fights, its map known) does now.</summary>
    public static SquadStep Next(SquadState me, SquadState? leader, bool leaderPaused, string leaderName, SquadMemory memory, DateTime now)
    {
        if (leader is null || leader.Id == 0)
        {
            return Wait($"Attend que {leaderName} soit connecté.");
        }

        if (leaderPaused)
        {
            memory.ApartSince = DateTime.MinValue;
            return Wait($"{leaderName} est arrêté : reste sur place.");
        }

        if (Fresh(memory.Invitation, leader, now) && me.Party != memory.Invitation!.What)
        {
            if (me.Party == 0)
            {
                return new SquadStep(SquadMove.AcceptInvitation, $"Accepte l'invitation de {leaderName}.");
            }
        }

        var grouped = Grouped(me, leader);
        if (Fresh(memory.Dungeon, leader, now) && !leader.LaunchTourment && leader.Launch == memory.Dungeon!.What && now - leader.LaunchAt < LaunchLife)
        {
            return new SquadStep(SquadMove.AcceptDungeon, $"Entre dans le donjon avec {leaderName}.");
        }

        if (Fresh(memory.Teleport, leader, now) && me.Map != leader.Map && !me.InDungeon)
        {
            return new SquadStep(SquadMove.AcceptTeleport, $"Accepte la téléportation de {leaderName}.");
        }

        if (leader.Map == 0)
        {
            return Wait($"Attend que {leaderName} arrive sur une carte.");
        }

        if (me.Map == leader.Map)
        {
            memory.ApartSince = DateTime.MinValue;
            memory.LeaveTries = 0;
            if (!leader.InFight)
            {
                return Wait(grouped || me.Party == 0 ? $"Avec {leaderName}." : $"Avec {leaderName}, mais dans un autre groupe : quitte ce groupe dans le jeu.");
            }

            if (!leader.Placing || leader.FightId == 0 || leader.Team == 0)
            {
                return Wait($"{leaderName} combat déjà : attend la fin du combat.");
            }

            if (memory.JoinFight != leader.FightId)
            {
                (memory.JoinFight, memory.JoinTries, memory.JoinAt) = (leader.FightId, 0, DateTime.MinValue);
            }

            return memory.JoinTries >= JoinTries ? Wait($"Le combat de {leaderName} refuse l'entrée : attend la fin du combat.")
                : now - memory.JoinAt < TimeSpan.FromSeconds(2) ? Wait($"Rejoint le combat de {leaderName}.")
                : new SquadStep(SquadMove.JoinFight, $"Rejoint le combat de {leaderName}.");
        }

        if (memory.ApartSince == DateTime.MinValue)
        {
            memory.ApartSince = now;
        }

        var apart = now - memory.ApartSince;
        if (me.InDungeon)
        {
            // The next room, or the way out: the server moves the winners of a fight one after the other.
            if (leader.InDungeon || apart < TimeSpan.FromSeconds(10))
            {
                return Wait(leader.InDungeon ? $"N'est pas dans la même salle que {leaderName} : attend dans le donjon." : $"{leaderName} est sorti du donjon.");
            }

            if (now - memory.LeaveAt < TimeSpan.FromSeconds(30))
            {
                return Wait($"{leaderName} est sorti du donjon.");
            }

            return memory.LeaveTries >= 3
                ? Wait("La porte de sortie ne s'ouvre pas : sors du donjon à la main une fois, le bot la retiendra.")
                : new SquadStep(SquadMove.LeaveDungeon, $"Sort du donjon pour retrouver {leaderName}.");
        }

        if (leader.InDungeon)
        {
            return Wait(leader.LaunchTourment ? $"{leaderName} est en Tourment : le suivi n'y entre pas." : $"{leaderName} est en donjon sans lui : attend sa sortie ou sa prochaine entrée.");
        }

        if (leader.Dream && leader.Map != WellMap)
        {
            // The rooms of a Songe are the server's: it takes the whole group there.
            if (apart < TimeSpan.FromSeconds(15) || me.Map == WellMap)
            {
                return Wait($"Attend la salle de Songe de {leaderName}.");
            }
        }

        if (leader.Map == WellMap || leader.Dream)
        {
            return now - memory.WellAt < TimeSpan.FromSeconds(30) ? Wait("Va au Puits des Songes.") : new SquadStep(SquadMove.GoToWell, $"Rejoint {leaderName} au Puits des Songes.");
        }

        return new SquadStep(SquadMove.GoToLeader, $"Rejoint {leaderName}.");
    }

    /// <summary>Whether both are in the same party, led by the leader (or its companion).</summary>
    public static bool Grouped(SquadState follower, SquadState leader) => leader.Party != 0 && follower.Party == leader.Party && leader.Is(leader.PartyChief);

    /// <summary>Why a follower is not ready to attack with its leader, or an empty text. One who cannot come (left out of the dungeon) is not waited for.</summary>
    public static string NotHere(SquadState follower, SquadState leader)
    {
        if (leader.InDungeon && !follower.InDungeon)
        {
            return string.Empty;
        }

        return follower.InFight ? $"{follower.Name} finit un combat"
            : follower.Map != leader.Map || !follower.MapReady ? $"{follower.Name} arrive"
            : string.Empty;
    }

    /// <summary>What keeps a follower from entering a dungeon (0: a Songe) with its leader; Lasting when waiting changes nothing.</summary>
    public static (string Why, bool Lasting) NotReady(SquadState follower, SquadState leader, int dungeon, bool tourment, int key)
    {
        if (tourment)
        {
            return ("le suivi n'entre pas en Tourment (mise en kamas pour chacun)", true);
        }

        if (leader.Party != 0 && !leader.Is(leader.PartyChief))
        {
            return ($"{leader.Name} n'est pas chef de son groupe", true);
        }

        if (!Grouped(follower, leader))
        {
            return ($"{follower.Name} n'est pas dans le groupe", false);
        }

        if (dungeon > 0 && key > 0 && !follower.KeyRing && !follower.Opens.Contains(dungeon) && !follower.Keys.Contains(key))
        {
            return ($"{follower.Name} n'a ni la clé du donjon ni un Trousseau de clefs actif", true);
        }

        return dungeon == 0 && leader.PartySize > DreamSize ? ($"un Songe se fait à {DreamSize} personnages au plus, le groupe en a {leader.PartySize}", true)
            : follower.InFight ? ($"{follower.Name} finit un combat", false)
            : (string.Empty, false);
    }

    private static bool Fresh(SquadOffer? offer, SquadState leader, DateTime now) => offer is not null && leader.Is(offer.From) && now - offer.At < OfferLife;

    private static SquadStep Wait(string why) => new(SquadMove.Wait, why);
}
