namespace A2B.Relay;

/// <summary>
/// The Clos des Blops: after its rooms comes a hall without monsters, where the NPC Bibiblop asks which of the four Blops Royaux to fight,
/// then asks to confirm (seen on 24 December when the player did it: action 3, reply 4535, reply 15934, then the boss's room). One run
/// fights one Blop, and the Table's achievement wants all four: each run takes one that is still to be beaten.
/// </summary>
internal sealed partial class FightBot
{
    private const int BlopDungeon = 11;
    private const int BlopNpc = 1034;
    private const long BlopHall = 166990848;
    private const int BlopAchievement = 36;
    private const int BlopRunsMost = 8;

    /// <summary>The NPC's replies, with the achievement's objective of each Blop (Achievements.d2o 36).</summary>
    private static readonly (int Reply, int Objective, string Name)[] Blops =
        [(4535, 227, "Blop Reinette Royal"), (4533, 229, "Blop Griotte Royal"), (4534, 228, "Blop Indigo Royal"), (4532, 230, "Blop Coco Royal")];

    /// <summary>"Confirmer ce choix", one for each Blop.</summary>
    private static readonly int[] BlopConfirm = [15932, 15933, 15934, 15935];

    private readonly HashSet<int> _blopsBeaten = [];
    private (long Map, long Id) _bibiblop;
    private int _blop;
    private int _blopRuns;
    private DateTime _blopAt;

    private void NoteBibiblop(IReadOnlyDictionary<string, object?> actor)
    {
        if (!Zia && actor.TryGetValue("npcId", out var id) && id is not null && ToLong(id) == BlopNpc)
        {
            _bibiblop = (_mapId, ToLong(actor["contextualId"]));
        }
    }

    /// <summary>The player chose the Blop by hand.</summary>
    private void NoteBlopReply(byte[] body)
    {
        if (!Zia && _mapId == BlopHall && schemas.TryDecode(schemas.IdOf("NpcDialogReplyMessage"), body) is { } said
            && (int)ToLong(said["replyId"]) is var reply && Blops.Any(b => b.Reply == reply))
        {
            ChoseBlop(reply);
        }
    }

    private void ChoseBlop(int reply)
    {
        _blop = reply;
        slot.Blop = reply;
    }

    /// <summary>A Blop Royal's fight is over. Returns whether the dungeon has nothing more to give the Table (its four Blops are beaten).</summary>
    private bool BlopsOver(bool won)
    {
        if (won)
        {
            _blopRuns++;
            if (_blop > 0)
            {
                _blopsBeaten.Add(_blop);
            }

            log($"BLOPS beaten: {_blopsBeaten.Count}/{Blops.Length}");
        }

        _blop = 0;
        return _blopsBeaten.Count == Blops.Length;
    }

    /// <summary>In the hall: asks for a Blop still to be beaten (<paramref name="same"/>: the leader's). Returns whether the hall was handled here.</summary>
    private async Task<bool> ChooseBlopAsync(int same = 0)
    {
        if (Zia || _mapId != BlopHall || _groups.Count > 0 || _inFight || Paused || _mode == "harvest")
        {
            return false;
        }

        if (_bibiblop.Map != _mapId || DateTime.UtcNow - _blopAt < TimeSpan.FromSeconds(8))
        {
            return true;
        }

        if (same == 0 && !await GatherSquadAsync())
        {
            return true;
        }

        await WaitClientQuietAsync();
        if (same == 0)
        {
            await AskBlopsAsync();
        }

        if (_inFight || Paused || _mapId != BlopHall)
        {
            return true;
        }

        _blopAt = DateTime.UtcNow;
        if (_blopsBeaten.Count == Blops.Length)
        {
            _blopsBeaten.Clear();
        }

        var blop = Blops.FirstOrDefault(b => same > 0 ? b.Reply == same : !_blopsBeaten.Contains(b.Reply));
        log($"BLOPS speaking to Bibiblop: {blop.Name} ({_blopsBeaten.Count}/{Blops.Length} beaten)");
        Tell($"Choisit le {blop.Name}", $"Parle à Bibiblop ({_blopsBeaten.Count}/{Blops.Length} Blops vaincus)");

        // Before the answer: the followers choose the same one as soon as the leader has gone in.
        ChoseBlop(blop.Reply);
        if (await SpeakAsync(_bibiblop.Id, 3, [blop.Reply], BlopConfirm, false, 4, []))
        {
            log($"BLOPS in the room of the {blop.Name}");
        }
        else if (!_inFight)
        {
            log("BLOPS Bibiblop did not take the character in: trying again");
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        }

        return true;
    }

    /// <summary>Which Blops the achievement already counts: the server knows it, even after a restart. No answer: what the bot saw is kept.</summary>
    private async Task AskBlopsAsync()
    {
        IReadOnlyDictionary<string, object?>? found = null;
        await SendAsync("AchievementDetailsRequestMessage", new Dictionary<string, object?> { ["achievementId"] = (long)BlopAchievement });
        await WaitAsync((name, fields) =>
        {
            if (name == "AchievementDetailsMessage" && fields.GetValueOrDefault("achievement") is IReadOnlyDictionary<string, object?> one && ToLong(one["id"]) == BlopAchievement)
            {
                found = one;
            }

            return found is not null || _inFight;
        }, 2);
        foreach (var step in (found?.GetValueOrDefault("finishedObjective") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>())
        {
            if (Blops.FirstOrDefault(b => b.Objective == ToLong(step["id"])) is { Reply: > 0 } done)
            {
                _blopsBeaten.Add(done.Reply);
            }
        }
    }
}
