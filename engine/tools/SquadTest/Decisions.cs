#if !BASELINE
using A2B.Protocol;
using A2B.Relay;

/// <summary>The decisions and the messages, without any bot.</summary>
internal static class Decisions
{
    public static void Run(Action<string, bool> check, SchemaDecoder schemas)
    {
        // ---- the messages, written then read back with the client's schema
        void Trip(string name, Dictionary<string, object?> values, Func<IReadOnlyDictionary<string, object?>, bool> same) =>
            check("message " + name, schemas.TryDecode(schemas.IdOf(name), schemas.EncodeBody(name, values)) is { } back && same(back));
        static long L(object? v) => Convert.ToInt64(v, System.Globalization.CultureInfo.InvariantCulture);
        var invitation = new Dictionary<string, object?> { ["target"] = new Dictionary<string, object?> { ["$type"] = "PlayerSearchCharacterNameInformation", ["name"] = "Bob" } };
        check("invitation bytes: type 865, then the name", Convert.ToHexString(schemas.EncodeBody("PartyInvitationRequestMessage", invitation)) == "03610003426F62");
        Trip("PartyInvitationRequestMessage", invitation, f => f["target"] is IReadOnlyDictionary<string, object?> t && (string)t["name"]! == "Bob");
        Trip("PartyAcceptInvitationMessage", new() { ["partyId"] = 623 }, f => L(f["partyId"]) == 623);
        Trip("GameFightJoinRequestMessage", new() { ["fighterId"] = 26030d, ["fightId"] = 17 }, f => L(f["fighterId"]) == 26030 && L(f["fightId"]) == 17);
        Trip("TeleportToBuddyAnswerMessage", new() { ["dungeonId"] = 75L, ["buddyId"] = 26030L, ["accept"] = true }, f => L(f["dungeonId"]) == 75 && L(f["buddyId"]) == 26030 && f["accept"] is true);
        Trip("GroupTeleportPlayerAnswerMessage", new() { ["accept"] = true, ["requesterId"] = 26030L }, f => f["accept"] is true && L(f["requesterId"]) == 26030);

        // ---- who may follow whom
        SquadPlan.Choice C(string name, string follow = "", bool companion = false) => new(name, follow, companion);
        check("itself refused", SquadPlan.Refusal("A", "a", [C("A")]).Length > 0);
        check("loop refused", SquadPlan.Refusal("A", "B", [C("A"), C("B", "A")]).Length > 0);
        check("chain refused", SquadPlan.Refusal("A", "B", [C("A"), C("B", "C"), C("C")]).Length > 0 && SquadPlan.Refusal("B", "C", [C("A", "B"), C("B"), C("C")]).Length > 0);
        check("companion refused", SquadPlan.Refusal("A", "B", [C("A", companion: true), C("B")]).Length > 0);
        check("ordinary choice, and nobody, accepted", SquadPlan.Refusal("A", "B", [C("A"), C("B"), C("D", "B")]).Length == 0 && SquadPlan.Refusal("A", "", [C("A")]).Length == 0);

        // ---- the follower
        var now = new DateTime(2026, 12, 16, 12, 0, 0, DateTimeKind.Utc);
        var chief = new SquadState(1, "Chef") { Map = 10, MapReady = true, Party = 7, PartyChief = 1 };
        var me = new SquadState(2, "Moi") { Map = 10, MapReady = true, Party = 7, PartyChief = 1 };
        SquadMove Next(SquadState self, SquadState? leader, SquadMemory? memory = null, bool paused = false, double after = 0) => SquadPlan.Next(self, leader, paused, "Chef", memory ?? new SquadMemory(), now.AddSeconds(after)).Move;
        SquadOffer From(long who, long what) => new(who, what, now);
        check("leader gone: waits", Next(me, null) == SquadMove.Wait);
        check("leader stopped: waits, even far", Next(me, chief with { Map = 11 }, paused: true) == SquadMove.Wait);
        check("same map: waits", Next(me, chief) == SquadMove.Wait);
        check("leader elsewhere: goes", Next(me, chief with { Map = 11 }) == SquadMove.GoToLeader);
        check("invitation of the leader accepted", Next(me with { Party = 0 }, chief, new SquadMemory { Invitation = From(1, 7) }) == SquadMove.AcceptInvitation);
        check("invitation of a stranger ignored", Next(me with { Party = 0 }, chief, new SquadMemory { Invitation = From(99, 7) }) == SquadMove.Wait);
        check("invitation through the leader's companion accepted", Next(me with { Party = 0 }, chief with { Companion = 3 }, new SquadMemory { Invitation = From(3, 7) }) == SquadMove.AcceptInvitation);
        check("old invitation ignored", Next(me with { Party = 0 }, chief, new SquadMemory { Invitation = From(1, 7) }, after: 120) == SquadMove.Wait);

        var fight = chief with { InFight = true, Placing = true, FightId = 5, Team = 1 };
        check("fight being placed: joins", Next(me, fight) == SquadMove.JoinFight);
        check("fight started: waits", Next(me, fight with { Placing = false }) == SquadMove.Wait);
        check("refused three times: waits", Next(me, fight, new SquadMemory { JoinFight = 5, JoinTries = 3 }) == SquadMove.Wait);
        check("next fight: joins again", Next(me, fight, new SquadMemory { JoinFight = 4, JoinTries = 3 }) == SquadMove.JoinFight);

        var launched = chief with { Launch = 75, LaunchAt = now, Map = 20, InDungeon = true };
        check("dungeon launched by the leader: accepted", Next(me, launched, new SquadMemory { Dungeon = From(1, 75) }) == SquadMove.AcceptDungeon);
        check("dungeon the leader did not launch (Uber): not accepted", Next(me, launched, new SquadMemory { Dungeon = From(1, 80) }) == SquadMove.Wait);
        check("dungeon of a stranger: not accepted", Next(me, launched, new SquadMemory { Dungeon = From(99, 75) }) == SquadMove.Wait);
        check("Tourment: not accepted", Next(me, launched with { LaunchTourment = true }, new SquadMemory { Dungeon = From(1, 75) }) == SquadMove.Wait);
        check("left out of the dungeon: waits", Next(me, launched) == SquadMove.Wait);

        var inside = me with { Map = 20, InDungeon = true };
        check("leader just out: waits", Next(inside, chief) == SquadMove.Wait);
        check("leader out for 11 s: leaves", Next(inside, chief, new SquadMemory { ApartSince = now }, after: 11) == SquadMove.LeaveDungeon);
        check("another room than the leader: never leaves", Next(inside, chief with { Map = 21, InDungeon = true }, new SquadMemory { ApartSince = now }, after: 600) == SquadMove.Wait);
        check("door refused three times: waits", Next(inside, chief, new SquadMemory { ApartSince = now, LeaveTries = 3 }, after: 60) == SquadMove.Wait);

        check("group teleport of the leader accepted", Next(me, chief with { Map = 11 }, new SquadMemory { Teleport = From(1, 11) }) == SquadMove.AcceptTeleport);
        check("group teleport of a stranger not accepted", Next(me, chief with { Map = 11 }, new SquadMemory { Teleport = From(99, 11) }) == SquadMove.GoToLeader);
        check("leader at the Puits: goes there by itself", Next(me, chief with { Map = SquadPlan.WellMap }) == SquadMove.GoToWell);
        check("Songe room: lets the server bring it", Next(me, chief with { Map = 30, Dream = true }) == SquadMove.Wait);

        // ---- the leader's checks
        string Not(SquadState follower, SquadState leader, int dungeon = 75, bool tourment = false, int key = 900) => SquadPlan.NotReady(follower, leader, dungeon, tourment, key).Why;
        check("no key: does not enter", Not(me, chief).Length > 0 && SquadPlan.NotReady(me, chief, 75, false, 900).Lasting);
        check("key, Trousseau or owned: enters", Not(me with { Keys = new HashSet<int> { 900 } }, chief).Length == 0 && Not(me with { KeyRing = true }, chief).Length == 0 && Not(me with { Opens = new HashSet<int> { 75 } }, chief).Length == 0);
        check("Tourment: stops", SquadPlan.NotReady(me with { KeyRing = true }, chief, 75, true, 900).Lasting);
        check("leader not at the head of the party: stops", SquadPlan.NotReady(me, chief with { PartyChief = 2 }, 0, false, 0).Lasting);
        check("Songe: 4 at most", Not(me, chief with { PartySize = 4 }, 0, key: 0).Length == 0 && Not(me, chief with { PartySize = 5 }, 0, key: 0).Length > 0);
        check("not waited for when left out of the dungeon", SquadPlan.NotHere(me, chief with { InDungeon = true, Map = 20 }).Length == 0 && SquadPlan.NotHere(me, chief with { Map = 11 }).Length > 0);
    }
}
#endif
