#if !BASELINE
using A2B.Protocol;
using A2B.Relay;

/// <summary>A leader and a follower, two connections, against a made-up server that answers as the client's code and the recordings say.</summary>
internal static class Together
{
    private const long Far = 88213271;

    public static async Task RunAsync(Action<string, bool> check, Func<Func<bool>, double, Task<bool>> until, SchemaDecoder schemas, MapStore maps, string data, Action<Hero, int, long, Hero[]> startFight, long farm)
    {
        foreach (var mule in new[] { false, true })
        {
            using var stop = new CancellationTokenSource();
            var chief = new Hero(schemas, maps, data, "c1" + mule, 1001, "Chef");
            var other = new Hero(schemas, maps, data, "c2" + mule, 2002, "Suiveur");
            var joinedAt = DateTime.MaxValue;
            var fight = 5;
            var attackable = false;
            var chiefMap = farm;
            chief.Server = (hero, name, fields) =>
            {
                switch (name)
                {
                    case "PartyInvitationRequestMessage" when fields["target"] is IReadOnlyDictionary<string, object?> target && (string)target["name"]! == "Suiveur":
                        // A stranger's invitation comes first: it must stay unanswered.
                        other.Gets("PartyInvitationMessage", ("partyId", 99L), ("partyType", 1L), ("partyName", ""), ("maxParticipants", 8L), ("fromId", 6666L), ("fromName", "Inconnu"), ("toId", 2002L));
                        other.Gets("PartyInvitationMessage", ("partyId", 7L), ("partyType", 1L), ("partyName", ""), ("maxParticipants", 8L), ("fromId", 1001L), ("fromName", "Chef"), ("toId", 2002L));
                        break;
                    case "GameRolePlayAttackMonsterRequestMessage" when attackable:
                        startFight(chief, fight, 1001, [chief]);
                        break;
                    case "GameFightPlacementPositionRequestMessage":
                        hero.Gets("GameEntitiesDispositionMessage", ("dispositions", new List<object?> { Hero.Obj(("id", (double)hero.Id), ("cellId", 142L)) }));
                        break;
                    case "ChatClientMultiMessage" when (string)fields["content"]! == ".tpgroup":
                        other.Gets("GroupTeleportPlayerOfferMessage", ("mapId", (double)chiefMap), ("worldX", 0L), ("worldY", 0L), ("timeLeft", 300L), ("requesterId", 1001L), ("requesterName", "Chef"));
                        break;
                    default:
                        break;
                }
            };
            other.Server = (hero, name, fields) =>
            {
                switch (name)
                {
                    case "PartyAcceptInvitationMessage":
                        var members = new List<object?> { Hero.Obj(("id", 1001L)), Hero.Obj(("id", 2002L)) };
                        foreach (var each in new[] { chief, other })
                        {
                            each.Gets("PartyJoinMessage", ("partyId", fields["partyId"]), ("partyType", 1L), ("partyLeaderId", 1001L), ("maxParticipants", 8L), ("members", members));
                        }

                        break;
                    case "GameFightJoinRequestMessage":
                        joinedAt = DateTime.UtcNow;
                        startFight(other, fight, 1001, [chief, other]);
                        break;
                    case "GameFightPlacementPositionRequestMessage":
                        hero.Gets("GameEntitiesDispositionMessage", ("dispositions", new List<object?> { Hero.Obj(("id", (double)hero.Id), ("cellId", 98L)) }));
                        break;
                    case "GroupTeleportPlayerAnswerMessage":
                        other.Arrives(chiefMap, 300);
                        break;
                    default:
                        break;
                }
            };
            var label = mule ? "mule follower: " : "follower: ";
            var runs = new[] { chief.Bot.RunAsync(stop.Token), other.Bot.RunAsync(stop.Token) };
            chief.Login();
            other.Login();
            chief.Slot.Settings.Mode = "farm";
            other.Slot.Settings.Mode = "farm";
            other.Slot.Settings.Mule = mule;
            await until(() => chief.Slot.Name == "Chef" && other.Slot.Name == "Suiveur", 3);
            other.Slot.Settings.Follow = "Chef";
            (chief.Slot.Settings.Paused, other.Slot.Settings.Paused) = (false, false);
            chief.Arrives(farm, 281);
            other.Arrives(farm, 300);

            check(label + "invited and in the party", await until(() => other.Slot.Squad.Party == 7 && chief.Slot.Squad.Party == 7, 12));
            check(label + "the stranger's invitation is not accepted", other.Count("PartyAcceptInvitationMessage") == 1 && Convert.ToInt64(other.Sent.First(s => s.Name == "PartyAcceptInvitationMessage").Fields["partyId"]) == 7);

            // The fight: the leader attacks, the follower joins, and only then is the leader ready.
            attackable = true;
            chief.Arrives(farm, 281, (-1, 281));
            check(label + "the fight is joined", await until(() => other.Slot.Squad.InFight && other.Slot.Squad.FightId == 5, 15));
            check(label + "both say ready", await until(() => chief.Count("GameFightReadyMessage") == 1 && other.Count("GameFightReadyMessage") == 1, 15));
            check(label + "the leader is ready after the follower came in", chief.Sent.Where(s => s.Name == "GameFightReadyMessage").Select(s => s.At).DefaultIfEmpty(DateTime.MinValue).First() > joinedAt);
            check(label + "one request to join", other.Count("GameFightJoinRequestMessage") == 1);
            check(label + "never attacks by itself", other.Count("GameRolePlayAttackMonsterRequestMessage") == 0);
            attackable = false;
            foreach (var each in new[] { chief, other })
            {
                each.Gets("GameFightStartMessage");
            }

            other.Gets("GameFightTurnStartMessage", ("id", 2002d), ("waitTime", 300L));
            check(label + (mule ? "passes its turn" : "plays its turn"), await until(() => other.Count("GameFightTurnFinishMessage") == 1, 45));
            if (mule)
            {
                check(label + "casts nothing", !other.Sent.Any(s => s.Name.StartsWith("GameActionFight", StringComparison.Ordinal)));
            }

            foreach (var each in new[] { chief, other })
            {
                each.Gets("GameFightEndMessage", ("duration", 10L), ("rewardRate", 0L), ("lootShareLimitMalus", 0L), ("results", new List<object?>()), ("namedPartyTeamsOutcomes", new List<object?>()));
            }

            // The leader goes far: it brings the group, and the follower accepts.
            await Task.Delay(1500);
            other.Arrives(farm, 300);
            chiefMap = Far;
            chief.Arrives(Far, 281);
            check(label + "brought by the group teleport", await until(() => other.Slot.Squad.Map == Far, 30));
            check(label + "one group teleport", chief.Sent.Count(s => s.Name == "ChatClientMultiMessage" && (string)s.Fields["content"]! == ".tpgroup") == 1);

            // A dungeon the leader's player launches; first an offer for another one.
            other.Gets("TeleportToBuddyOfferMessage", ("dungeonId", 80L), ("buddyId", 1001L), ("timeLeft", 30L));
            await Task.Delay(1200);
            check(label + "an offer the leader did not launch is left alone", other.Count("TeleportToBuddyAnswerMessage") == 0);
            chief.Bot.OnClient("DungeonLaunchRequestMessage", schemas.EncodeBody("DungeonLaunchRequestMessage", new Dictionary<string, object?> { ["dungeonId"] = 75 }));
            other.Gets("TeleportToBuddyOfferMessage", ("dungeonId", 75L), ("buddyId", 1001L), ("timeLeft", 30L));
            check(label + "the leader's dungeon is accepted", await until(() => other.Count("TeleportToBuddyAnswerMessage") == 1, 10));

            // The leader stops: the follower stays still.
            chief.Slot.SetPaused(true);
            chief.Arrives(farm, 281);
            await Task.Delay(1000);
            var before = other.Sent.Count;
            await Task.Delay(9000);
            check(label + "leader stopped: nothing sent", other.Sent.Count == before);

            check(label + "no error in either bot", !chief.Lines.Concat(other.Lines).Any(l => l.Contains("error while", StringComparison.Ordinal)));
            stop.Cancel();
            await Task.WhenAll(runs);
            BotHub.Close(chief.Slot.Id);
            BotHub.Close(other.Slot.Id);
            File.WriteAllLines(Path.Combine(data, $"squad-{(mule ? "mule" : "fighter")}.log"), chief.Lines.Concat(other.Lines).Order());
        }
    }
}
#endif
