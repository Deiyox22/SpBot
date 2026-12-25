namespace A2B.Relay;

/// <summary>
/// Following a leader: a character of another account, whose bot runs in the same relay, goes where its leader goes and joins its fights,
/// dungeons and Songes. The leader's bot tells where it stands (BotHub.Slot.Squad), forms the party and waits for its followers; what to do
/// is decided in Squad.cs. The messages come from the client's own code (party, group teleport, dungeon offer). The duo mode's companion is
/// not concerned, and nothing here sends anything for a character that neither follows nor is followed.
/// </summary>
internal sealed partial class FightBot
{
    // How long the leader waits for its followers: before an attack or an entry, and before saying it is ready in a fight.
    private static readonly TimeSpan GatherWait = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan ReadyWait = TimeSpan.FromSeconds(15);

    // The client sends .tpgroup at most every 10 seconds.
    private static readonly TimeSpan TeleportEvery = TimeSpan.FromSeconds(12);

    // Up to this many maps, a follower walks; beyond, the leader brings the group.
    private const int FollowOnFoot = 2;

    private readonly SquadMemory _squad = new();
    private SquadState _squadSelf = new(0, string.Empty);
    private readonly Dictionary<long, (int Count, DateTime At)> _invited = [];
    private readonly Dictionary<long, DateTime> _squadLate = [];
    private readonly Dictionary<long, int> _squadMissed = [];
    private readonly HashSet<long> _partyMembers = [];
    private DateTime _teleportedGroup = DateTime.MinValue;
    private DateTime _walkedToLeader = DateTime.MinValue;
    private bool _wantsTeleport;
    private string _followSaid = string.Empty;
    private long _squadMap = -1;

    /// <summary>Whether this character follows another account's; its own mode then sleeps.</summary>
    private bool Follows => !IsCompanion && slot.Settings.Follow.Length > 0;

    /// <summary>The followers of this character that are connected and running, with where they stand.</summary>
    private List<(BotHub.Slot Slot, SquadState State)> Followers() =>
        IsCompanion || Follows || slot.Settings.Paused ? [] : [.. BotHub.Slots.Values
            .Where(s => s != slot && !s.IsCompanion && !s.Settings.Paused && SquadPlan.Same(s.Settings.Follow, slot.Name) && s.Squad.Id != 0)
            .Select(s => (s, s.Squad))];

    /// <summary>The followers to wait for: not those waited for in vain a moment ago.</summary>
    private List<(BotHub.Slot Slot, SquadState State)> Expected() =>
        [.. Followers().Where(f => !(_squadLate.TryGetValue(f.State.Id, out var until) && until > DateTime.UtcNow))];

    private BotHub.Slot? LeaderSlot() => BotHub.Slots.Values.FirstOrDefault(s => s != slot && !s.IsCompanion && SquadPlan.Same(s.Name, slot.Settings.Follow));

    /// <summary>Keeps what the others need to know of this character, at each message.</summary>
    private void TrackSquad(string name, IReadOnlyDictionary<string, object?> fields)
    {
        var self = _squadSelf;
        switch (name)
        {
            case "PartyInvitationMessage" when ToLong(fields["toId"]) == _me:
                _squad.Invitation = new SquadOffer(ToLong(fields["fromId"]), ToLong(fields["partyId"]), DateTime.UtcNow);
                break;
            case "PartyInvitationCancelledForGuestMessage" when _squad.Invitation?.What == ToLong(fields["partyId"]):
                _squad.Invitation = null;
                break;
            case "PartyJoinMessage" when ToLong(fields["partyType"]) != 3:
                // Type 3 is the Kolizeum's own party.
                _partyMembers.Clear();
                foreach (var joined in (fields["members"] as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>())
                {
                    _partyMembers.Add(ToLong(joined["id"]));
                }

                _squad.Invitation = null;
                self = self with { Party = ToLong(fields["partyId"]), PartyChief = ToLong(fields["partyLeaderId"]), PartyMax = (int)ToLong(fields["maxParticipants"]) };
                break;
            case "PartyNewMemberMessage" or "PartyUpdateMessage" when ToLong(fields["partyId"]) == self.Party && fields["memberInformations"] is IReadOnlyDictionary<string, object?> member:
                _partyMembers.Add(ToLong(member["id"]));
                break;
            case "PartyLeaderUpdateMessage" when ToLong(fields["partyId"]) == self.Party:
                self = self with { PartyChief = ToLong(fields["partyLeaderId"]) };
                break;
            case "PartyMemberRemoveMessage" or "PartyMemberEjectedMessage" when ToLong(fields["partyId"]) == self.Party && ToLong(fields["leavingPlayerId"]) != _me:
                _partyMembers.Remove(ToLong(fields["leavingPlayerId"]));
                break;
            case "PartyMemberRemoveMessage" or "PartyMemberEjectedMessage" or "PartyLeaveMessage" or "PartyDeletedMessage" or "PartyKickedByMessage" when ToLong(fields["partyId"]) == self.Party:
                _partyMembers.Clear();
                self = self with { Party = 0, PartyChief = 0, PartyMax = 0 };
                break;
            case "PartyCannotJoinErrorMessage" when Follows || Followers().Count > 0:
                _squad.Invitation = null;
                log($"SQUAD the party refuses: {PartyRefusal((int)ToLong(fields["reason"]))}");
                break;
            case "TeleportToBuddyOfferMessage":
                _squad.Dungeon = new SquadOffer(ToLong(fields["buddyId"]), ToLong(fields["dungeonId"]), DateTime.UtcNow);
                break;
            case "TeleportToBuddyCloseMessage":
                _squad.Dungeon = null;
                break;
            case "GroupTeleportPlayerOfferMessage":
                _squad.Teleport = new SquadOffer(ToLong(fields["requesterId"]), ToLong(fields["mapId"]), DateTime.UtcNow);
                break;
            case "GroupTeleportPlayerCloseMessage":
                _squad.Teleport = null;
                break;
            case "GameFightStartingMessage" when !fields.ContainsKey("fightId"):
                // Companion mode: the relay announces the fight itself (DuoLink), the server's own message follows as "duo:fight".
                self = self with { FightId = 0, Team = 0, Placing = true };
                break;
            case "GameFightStartingMessage" or "duo:fight":
                self = self with { FightId = (int)ToLong(fields["fightId"]), Team = ToLong(fields["attackerId"]), Placing = self.Placing || name != "duo:fight" };
                break;
            case "GameFightUpdateTeamMessage" when ToLong(fields["fightId"]) == self.FightId && fields["team"] is IReadOnlyDictionary<string, object?> team
                && team["teamMembers"] is List<object?> fighters && fighters.OfType<IReadOnlyDictionary<string, object?>>().Any(f => ToLong(f["id"]) == _me):
                self = self with { Team = ToLong(team["leaderId"]) };
                break;
            case "GameFightStartMessage" or "GameFightNewRoundMessage" or "GameFightTurnStartMessage":
                self = self with { Placing = false };
                break;
            case "GameFightEndMessage":
                self = self with { FightId = 0, Team = 0, Placing = false };
                break;
            case "client:DungeonLaunchRequestMessage" or "client:TourmentLaunchRequestMessage":
                // The player launches by hand: the followers go along the same way (the first field of both is the dungeon).
                self = self with { Launch = (int)ReadVar((byte[])fields["body"]!), LaunchTourment = name.Contains("Tourment", StringComparison.Ordinal), LaunchAt = DateTime.UtcNow };
                break;
            default:
                break;
        }

        if (_squadMap != _mapId)
        {
            _squadMap = _mapId;
            self = self with { InDungeon = BotHub.IsDungeonMap(_mapId) };
        }

        ShareSquad(self);
    }

    private static long ReadVar(byte[] bytes)
    {
        long value = 0;
        for (var i = 0; i < bytes.Length && i < 9; i++)
        {
            value |= (long)(bytes[i] & 0x7F) << (7 * i);
            if ((bytes[i] & 0x80) == 0)
            {
                break;
            }
        }

        return value;
    }

    /// <summary>Shows the others what changed, and wakes the bots it concerns.</summary>
    private void ShareSquad(SquadState self)
    {
        // Only a follower's keys are of any use to another bot.
        var keys = Follows ? _items.Values.Where(i => i.Quantity > 0).Select(i => i.Gid).Where(IsKey).ToHashSet() : _squadSelf.Keys;
        var state = self with
        {
            Id = _me,
            Name = slot.Name,
            Companion = BotHub.Slots.GetValueOrDefault(slot.Id + "-duo")?.Squad.Id ?? 0,
            Map = _mapId,
            MapReady = _mapReady,
            InFight = _inFight,
            Boss = _boss,
            PartySize = _partyMembers.Count,
            Dream = _mode == "dreams" && _dream.Active,
            WantsTeleport = _wantsTeleport,
            KeyRing = KeyRing,
            Keys = _squadSelf.Keys.SetEquals(keys) ? _squadSelf.Keys : keys,
            Opens = _squadSelf.Opens.SetEquals(_canOpen) ? _squadSelf.Opens : new HashSet<int>(_canOpen),
        };
        _squadSelf = state;
        if (state == slot.Squad)
        {
            return;
        }

        slot.Squad = state;
        if (Follows)
        {
            LeaderSlot()?.Wake?.Invoke();
            return;
        }

        foreach (var follower in Followers())
        {
            follower.Slot.Wake?.Invoke();
        }
    }

    /// <summary>Another bot of the relay changed: this one looks again.</summary>
    private void Wake() => _events.Writer.TryWrite(("squad", new Dictionary<string, object?>()));

    /// <summary>A look without any message of the server's. Returns whether the event is dealt with.</summary>
    private async Task<bool> SquadLookAsync(string name)
    {
        if (name is not ("tick" or "squad" or "restart"))
        {
            return false;
        }

        if (!Paused && !_inFight && _mapReady && _myCell >= 0 && upstream.CanAct(_me, false) && Environment.GetEnvironmentVariable("A2B_OBSERVE") != "1")
        {
            await SquadAsync();
        }

        if (name == "squad")
        {
            return true;
        }

        if (!Follows)
        {
            return false;
        }

        Publish();
        await BankOnRequestAsync();
        return true;
    }

    /// <summary>Out of fights: a follower follows, a leader takes care of its group. Returns whether this character follows (it does nothing else).</summary>
    private async Task<bool> SquadAsync()
    {
        if (Follows)
        {
            await FollowAsync();
            return true;
        }

        await ServeSquadAsync();
        return false;
    }

    // ---------------------------------------------------------------- the follower

    private async Task FollowAsync()
    {
        if (_inFight || !_mapReady || _myCell < 0)
        {
            return;
        }

        if (await StopAfterDungeonAsync())
        {
            return;
        }

        // What its own mode had under way is over.
        _dungeonDone = false;
        _looping = false;
        _dungeonFinished = false;
        _travelling = false;
        NoteLanding();

        var wanted = slot.Settings.Follow;
        var refusal = upstream.Duo is not null ? "ce compte joue avec un compagnon" : SquadPlan.Refusal(slot.Name, wanted, BotHub.Choices());
        if (refusal.Length > 0)
        {
            SayFollow($"Ne peut pas suivre {wanted} : {refusal}.");
            return;
        }

        var chief = LeaderSlot();
        if (chief is not null && !chief.Settings.Paused && !_squadSelf.InDungeon && chief.Settings.Mode is "dungeon" or "auto" or "route" or "table")
        {
            // The leader must know whether this character has the key or the bunch of keys (asked at most once a minute).
            await RefreshKeyRingAsync();
            if (_inFight || !_mapReady)
            {
                return;
            }
        }

        var leader = chief?.Squad;
        if (!_squadSelf.InDungeon && leader is { InFight: false } && BankDue())
        {
            await BankAsync();
            return;
        }

        if (_mapId == MinototHall && leader is { InDungeon: true, Map: MinototRoom } && await AskForMinototAsync(follows: true))
        {
            return;
        }

        if (_mapId == BlopHall && chief is { Blop: > 0 } && leader is { InDungeon: true } && leader.Map != BlopHall && await ChooseBlopAsync(chief.Blop))
        {
            // The leader went to a Blop's room and this character was left in the hall: the same Blop.
            return;
        }

        if (chief is { Hall: { Map: > 0 } hall } && hall.Map == _mapId && leader is { InDungeon: true } && leader.Map != _mapId && await AskTheHallAsync(hall.Replies))
        {
            // Left behind in the room of an NPC the leader spoke to.
            return;
        }

        var step = SquadPlan.Next(_squadSelf, leader, chief?.Settings.Paused ?? true, wanted, _squad, DateTime.UtcNow);
        SayFollow(step.Why);
        if (step.Move != SquadMove.GoToLeader && _wantsTeleport)
        {
            _wantsTeleport = false;
            ShareSquad(_squadSelf);
        }

        switch (step.Move)
        {
            case SquadMove.AcceptInvitation:
                var party = _squad.Invitation!.What;
                _squad.Invitation = null;
                await Task.Delay(700, _token);
                await SendAsync("PartyAcceptInvitationMessage", new Dictionary<string, object?> { ["partyId"] = party });
                break;
            case SquadMove.AcceptTeleport:
                var offer = _squad.Teleport!;
                _squad.Teleport = null;
                await Task.Delay(500, _token);
                await SendAsync("GroupTeleportPlayerAnswerMessage", new Dictionary<string, object?> { ["accept"] = true, ["requesterId"] = offer.From });
                await WaitAsync((name, _) => name == "CurrentMapMessage" || _inFight, 8);
                break;
            case SquadMove.AcceptDungeon:
                var entry = _squad.Dungeon!;
                _squad.Dungeon = null;
                await Task.Delay(500, _token);
                await SendAsync("TeleportToBuddyAnswerMessage", new Dictionary<string, object?> { ["dungeonId"] = entry.What, ["buddyId"] = entry.From, ["accept"] = true });
                if (!await WaitAsync((name, _) => name == "CurrentMapMessage" || _inFight, 8))
                {
                    log($"SQUAD the dungeon {BotHub.DungeonName((int)entry.What)} did not take this character in");
                }

                break;
            case SquadMove.JoinFight:
                await JoinLeaderAsync(leader!);
                break;
            case SquadMove.GoToWell:
                _squad.WellAt = DateTime.UtcNow;
                await DreamTeleportAsync();
                break;
            case SquadMove.LeaveDungeon:
                _squad.LeaveAt = DateTime.UtcNow;
                _squad.LeaveTries++;
                await ExitDungeonAsync();
                break;
            case SquadMove.GoToLeader:
                await GoToLeaderAsync(leader!);
                break;
            default:
                break;
        }
    }

    private void SayFollow(string what)
    {
        slot.Following = what;
        Tell($"Suit {slot.Settings.Follow}", what);
        if (what != _followSaid)
        {
            _followSaid = what;
            log("SQUAD " + what);
        }
    }

    private async Task JoinLeaderAsync(SquadState leader)
    {
        _squad.JoinTries++;
        _squad.JoinAt = DateTime.UtcNow;
        await Task.Delay(400, _token);
        await SendAsync("GameFightJoinRequestMessage", new Dictionary<string, object?> { ["fighterId"] = (double)leader.Team, ["fightId"] = leader.FightId });
        var reason = -1L;
        await WaitAsync((name, fields) =>
        {
            if (name == "ChallengeFightJoinRefusedMessage")
            {
                reason = ToLong(fields["reason"]);
            }
            else if (name == "GameFightJoinMessage" && !_inFight)
            {
                // The fight is joined, and its "starting" message did not come: the rest of the bot counts on it.
                Apply("GameFightStartingMessage", new Dictionary<string, object?>
                {
                    ["fightType"] = fields["fightType"], ["fightId"] = leader.FightId, ["attackerId"] = (double)leader.Team, ["defenderId"] = 0d, ["containsBoss"] = leader.Boss, ["monsters"] = new List<object?>(),
                });
            }

            return _inFight || reason >= 0;
        }, 4);
        if (!_inFight)
        {
            log($"SQUAD fight {leader.FightId} not joined ({(reason >= 0 ? $"refused, reason {reason}" : "no answer")}), try {_squad.JoinTries}");
        }
    }

    /// <summary>On foot when the leader is near; else the leader brings the group, and after 20 seconds without that, by the bot's own ways.</summary>
    private async Task GoToLeaderAsync(SquadState leader)
    {
        if (DateTime.UtcNow - _walkedToLeader < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _walkedToLeader = DateTime.UtcNow;
        var goal = leader.Map;
        var way = RouteTo(m => m == goal, WalkLimit);
        if (way is not { Hops: <= FollowOnFoot })
        {
            if (!_wantsTeleport)
            {
                _wantsTeleport = true;
                ShareSquad(_squadSelf);
            }

            if (SquadPlan.Grouped(_squadSelf, leader) && DateTime.UtcNow - _squad.ApartSince < TimeSpan.FromSeconds(20))
            {
                return;
            }

            if (await FastTravelAsync([goal], m => m == goal, way?.Hops ?? int.MaxValue))
            {
                return;
            }
        }

        if (way is not { } walk)
        {
            SayFollow($"Aucun chemin vers {leader.Name} : attend sa téléportation de groupe.");
            return;
        }

        await ChangeMapAsync(walk.Step.Map, walk.Step.Side, [.. _groups.Keys], walk.Step.Part);
    }

    // ---------------------------------------------------------------- the leader

    /// <summary>Invites the followers who are not in the party, and brings the group when one of them is far.</summary>
    private async Task ServeSquadAsync()
    {
        var followers = Followers();
        if (followers.Count == 0 || _inFight || !_mapReady)
        {
            return;
        }

        var now = DateTime.UtcNow;
        var self = _squadSelf;
        foreach (var (_, state) in followers)
        {
            if (state.Map == _mapId)
            {
                _squadLate.Remove(state.Id);
            }

            if (SquadPlan.Grouped(state, self))
            {
                _invited.Remove(state.Id);
                continue;
            }

            if (state.InFight || state.Party != 0 || (self.Party != 0 && !self.Is(self.PartyChief)) || (self.PartyMax > 0 && self.PartySize >= self.PartyMax))
            {
                continue;
            }

            // Three invitations 20 seconds apart, then one every 5 minutes.
            var (count, at) = _invited.GetValueOrDefault(state.Id);
            if (now - at < (count < 3 ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(5)))
            {
                continue;
            }

            _invited[state.Id] = (count + 1, now);
            log($"SQUAD inviting {state.Name} to the party");
            await SendAsync("PartyInvitationRequestMessage", new Dictionary<string, object?>
            {
                ["target"] = new Dictionary<string, object?> { ["$type"] = "PlayerSearchCharacterNameInformation", ["name"] = state.Name },
            });
            await Task.Delay(600, _token);
        }

        // The group is brought once the leader stays a moment on its map.
        if (!self.InDungeon && !self.Dream && now - _teleportedGroup > TeleportEvery && now - _arrivedAt > TimeSpan.FromSeconds(2)
            && followers.Any(f => f.State.WantsTeleport && !f.State.InFight && f.State.Map != _mapId && SquadPlan.Grouped(f.State, self)))
        {
            _teleportedGroup = now;
            log("SQUAD a follower is far: teleporting the group here (.tpgroup)");
            await WaitClientQuietAsync();
            if (!_inFight)
            {
                await SendAsync("ChatClientMultiMessage", new Dictionary<string, object?> { ["content"] = ".tpgroup", ["channel"] = 0 });
            }
        }
    }

    /// <summary>
    /// Before acting on a map (attack, resource, next map): waits for the followers to be on the map and out of fights, a minute at most; those who do not come are not waited
    /// for during 5 minutes. Returns whether the leader still stands on the same map, free.
    /// </summary>
    private async Task<bool> GatherSquadAsync()
    {
        if (Expected().Count == 0)
        {
            return true;
        }

        var map = _mapId;
        var until = DateTime.UtcNow + GatherWait;
        while (!_inFight && _mapId == map && _mapReady && !Paused)
        {
            CheckRequests();
            await ServeSquadAsync();
            var missing = Expected().Select(f => (f.State, Why: SquadPlan.NotHere(f.State, _squadSelf))).Where(f => f.Why.Length > 0).ToList();
            if (missing.Count == 0)
            {
                return true;
            }

            var why = string.Join(", ", missing.Select(m => m.Why));
            if (DateTime.UtcNow > until)
            {
                SquadLate(missing.Select(m => m.State), why);
                return true;
            }

            Tell("Attend son groupe", why);
            await WaitAsync((name, _) => name is "squad" or "CurrentMapMessage" || _inFight, 1);
        }

        return false;
    }

    private void SquadLate(IEnumerable<SquadState> states, string why)
    {
        log($"SQUAD not waiting any longer: {why}");
        foreach (var state in states)
        {
            _squadLate[state.Id] = DateTime.UtcNow.AddMinutes(5);
        }
    }

    /// <summary>
    /// Before entering a dungeon (0: a Songe) with the group: every follower must be in the party, free, and have what opens it. Waits a
    /// minute at most for what can change; what cannot (no key) stops the bot and says who. Returns whether to go in.
    /// </summary>
    private async Task<bool> SquadMayEnterAsync(int dungeon, bool tourment)
    {
        if (Expected().Count == 0)
        {
            NoteLaunch(dungeon, tourment);
            return true;
        }

        var started = DateTime.UtcNow;
        while (!_inFight && _mapReady && !Paused)
        {
            CheckRequests();
            await ServeSquadAsync();
            var key = dungeon > 0 ? BotHub.KeyOf(dungeon) : 0;
            var blocked = Expected().Select(f => (f.State, Not: SquadPlan.NotReady(f.State, _squadSelf, dungeon, tourment, key))).Where(f => f.Not.Why.Length > 0).ToList();
            if (blocked.Count == 0)
            {
                NoteLaunch(dungeon, tourment);
                return true;
            }

            var why = string.Join(", ", blocked.Select(b => b.Not.Why).Distinct());
            var waited = DateTime.UtcNow - started;

            // A follower's keys are asked of the server once a minute at most: a lasting reason is looked at again for a moment.
            if (blocked.Any(b => b.Not.Lasting) && waited > TimeSpan.FromSeconds(tourment ? 0 : 20))
            {
                log($"SQUAD stop: {why}");
                slot.SetPaused(true, $"Entrée avec le groupe impossible : {why}.");
                return false;
            }

            if (waited > GatherWait)
            {
                SquadLate(blocked.Select(b => b.State), why);
                continue;
            }

            Tell("Attend son groupe pour entrer", why);
            await WaitAsync((name, _) => name is "squad" || _inFight, 1);
        }

        return false;
    }

    private void NoteLaunch(int dungeon, bool tourment)
    {
        if (dungeon > 0)
        {
            ShareSquad(_squadSelf with { Launch = dungeon, LaunchTourment = tourment, LaunchAt = DateTime.UtcNow });
        }
    }

    /// <summary>
    /// Placed in a fight: lets the followers join before saying ready, which starts the fight. Only the others' state is read, no message is
    /// taken from the queue. A follower who misses two fights in a row is not waited for during 5 minutes.
    /// </summary>
    private async Task WaitSquadInFightAsync()
    {
        var fight = _squadSelf.FightId;
        var dream = _squadSelf.Dream;
        var awaited = Expected().Where(f => f.State.Map == _mapId || (dream && SquadPlan.Grouped(f.State, _squadSelf))).Select(f => f.Slot).ToList();
        if (fight == 0 || awaited.Count == 0)
        {
            return;
        }

        Tell("Attend son groupe", "Laisse ses suiveurs entrer dans le combat.");
        List<SquadState> Missing() => [.. awaited.Where(s => !s.Settings.Paused && BotHub.Slots.ContainsKey(s.Id)).Select(s => s.Squad).Where(s => !s.InFight || s.FightId != fight)];
        for (var until = DateTime.UtcNow + ReadyWait; Missing().Count > 0 && DateTime.UtcNow < until && !Paused;)
        {
            await Task.Delay(200, _token);
        }

        var missing = Missing();
        foreach (var state in awaited.Select(s => s.Squad))
        {
            _squadMissed[state.Id] = missing.Any(m => m.Id == state.Id) ? _squadMissed.GetValueOrDefault(state.Id) + 1 : 0;
        }

        if (missing.Count > 0)
        {
            log($"SQUAD starting without {string.Join(", ", missing.Select(m => m.Name))}");
            if (missing.Where(m => _squadMissed.GetValueOrDefault(m.Id) >= 2).ToList() is { Count: > 0 } absent)
            {
                SquadLate(absent, "deux combats de suite manqués");
            }
        }
    }

    private static string PartyRefusal(int reason) => reason switch
    {
        1 => "character not found or offline",
        2 => "the party is gone",
        3 or 11 => "the party is full",
        4 => "the character is busy",
        6 => "already invited",
        7 => "invited too often",
        _ => $"reason {reason}",
    };
}
