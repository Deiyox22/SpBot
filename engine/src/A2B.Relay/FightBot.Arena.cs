using System.Globalization;

namespace A2B.Relay;

/// <summary>
/// The "arena" mode: on La Cuirasse, uses a full soul stone of dungeon guardians, plays the fight it opens, and starts again. Learned from
/// the player's own fights of 21 Dec (12:13 to 12:15): ObjectUseMessage with the stone's uid is all the client sends; the companion joins by
/// itself, and the character is back on the same map afterwards.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>La Cuirasse [-25,36]: the only map where the stones were seen to open a fight.</summary>
    private const long ArenaMap = 219678981;

    /// <summary>"Pierre d'âme de gardien de donjon". The stones of arch-monsters (10418) and the others are never used: they are worth keeping.</summary>
    private const int GuardianStone = 10417;

    private const int ArenaDefeats = 3;
    private const int ArenaRefusals = 3;

    /// <summary>The effect of a full stone that names a monster in it.</summary>
    private const int SoulEffect = 623;
    private const int OtherSoulEffect = 628;

    private readonly Dictionary<long, long[]> _souls = [];
    private readonly HashSet<long> _stonesRefused = [];
    private readonly HashSet<long> _stonesTold = [];

    /// <summary>How many of each pile were held: one more just after a boss is that boss's group.</summary>
    private readonly Dictionary<long, long> _stonesHeld = [];

    /// <summary>The monsters at the first turn of the last fight (before any is summoned), and when it ended.</summary>
    private long[] _met = [];
    private DateTime _metUntil;
    private int _stoneRefusals;

    /// <summary>The pile under way: finished before another one is begun.</summary>
    private long _stone;

    private void TrackArena(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "InventoryContentMessage" when fields["objects"] is List<object?> all:
                _souls.Clear();
                _stonesHeld.Clear();
                all.OfType<IReadOnlyDictionary<string, object?>>().ToList().ForEach(ReadStone);
                break;
            case "ObjectsAddedMessage" when fields["object"] is List<object?> many:
                many.OfType<IReadOnlyDictionary<string, object?>>().ToList().ForEach(ReadStone);
                break;
            case "ObjectAddedMessage" or "ObjectModifiedMessage" when fields["object"] is IReadOnlyDictionary<string, object?> one:
                ReadStone(one);
                break;
            case "ObjectQuantityMessage" or "ObjectDeletedMessage":
                break;
            case "GameFightStartingMessage":
                _met = [];
                return;
            case "GameFightTurnStartMessage" when _met.Length == 0:
                _met = _kindOf.Where(k => k.Key < 0 && !_summoned.Contains(k.Key)).Select(k => k.Value).ToArray();
                if (_mode == "arena" && !IsCompanion && _stone > 0 && _met.Length > 0)
                {
                    StoneBook.See(_stone, _met);
                    break;
                }

                return;
            case "GameFightEndMessage" when _mode != "arena" || IsCompanion:
                _metUntil = _boss ? DateTime.UtcNow.AddSeconds(8) : default;
                return;
            case "GameFightEndMessage":
                // The map is sent again after the fight: a stone used before that would be asked from a fight not left yet.
                _mapReady = false;
                return;
            default:
                return;
        }

        var held = Stones();
        foreach (var (uid, quantity) in held)
        {
            // Just captured: the stone holds the group of the boss that was beaten.
            if (name != "InventoryContentMessage" && _mode != "arena" && quantity > _stonesHeld.GetValueOrDefault(uid) && _met.Length > 0 && (_inFight ? _boss : DateTime.UtcNow < _metUntil))
            {
                StoneBook.See(uid, _met);
            }

            _stonesHeld[uid] = quantity;
        }

        slot.Stones = held.Select(s => new BotHub.Stone(s.Uid, s.Quantity, SoulsOf(s.Uid))).ToList();
    }

    private void ReadStone(IReadOnlyDictionary<string, object?> item)
    {
        if (ToLong(item["objectGID"]) != GuardianStone)
        {
            return;
        }

        var uid = ToLong(item["objectUID"]);
        var effects = (item.GetValueOrDefault("effects") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>().ToList();
        // The client's own way: the monster is the last number of these two effects. The others are tried only when the stone has none of them.
        var named = effects.Where(e => ToLong(e["actionId"]) is SoulEffect or OtherSoulEffect).Select(e => MonsterIn(e, "diceConst", "diceSide", "diceNum", "value")).Where(k => k > 0).ToArray();
        _souls[uid] = named.Length > 0 ? named : effects.Select(e => MonsterIn(e, "diceConst", "monsterFamilyId", "value")).Where(k => k > 0).ToArray();
        if (_stonesTold.Add(uid))
        {
            log($"ARENA stone {uid}: {(SoulsOf(uid) is { Length: > 0 } souls ? souls : "monsters unknown")} | read {string.Join(" ", _souls[uid])} | effects {string.Join(" ; ", effects.Take(10).Select(e => string.Join(",", e.Where(f => f.Key is not ("$at" or "$end")).Select(f => f.Key + "=" + f.Value))))}");
        }
    }

    private long MonsterIn(IReadOnlyDictionary<string, object?> effect, params string[] fields) =>
        fields.Select(k => effect.GetValueOrDefault(k) is { } v and not string ? ToLong(v) : 0).FirstOrDefault(kind => kind > 0 && TraitsOf(kind)?.Name is { Length: > 0 });

    /// <summary>The monsters of a stone, its boss first: the ones met when it was won or used, else what the stone says.</summary>
    private string SoulsOf(long uid)
    {
        var kinds = StoneBook.Of(uid) ?? _souls.GetValueOrDefault(uid) ?? [];
        return NamesOf(kinds.OrderByDescending(k => TraitsOf(k)?.Name is { } name && WeakFights.IsBoss(name)));
    }

    private List<(long Uid, long Quantity)> Stones() =>
        _items.Where(i => i.Value.Gid == GuardianStone && i.Value.Quantity > 0).Select(i => (i.Key, i.Value.Quantity)).OrderByDescending(s => s.Quantity).ToList();

    /// <summary>The pile to use now: the one chosen, else the one under way, else the largest; 0 when there is none.</summary>
    private long NextStone()
    {
        var stones = Stones().Select(s => s.Uid).Where(uid => !_stonesRefused.Contains(uid)).ToList();
        var chosen = slot.Settings.ArenaStone;
        return chosen > 0 ? stones.Find(uid => uid == chosen) : stones.Contains(_stone) ? _stone : stones.FirstOrDefault();
    }

    /// <summary>The player started the bot again: what was refused is tried again.</summary>
    private void ForgetArena()
    {
        _stoneRefusals = 0;
        _stonesRefused.Clear();
    }

    private async Task ArenaAsync()
    {
        if (_inFight || Paused || WaitsForHand())
        {
            return;
        }

        // Nothing of a dungeon loop left by another mode counts here.
        _looping = _dungeonDone = _dungeonFinished = _dungeonLost = false;
        if (_mapId != ArenaMap)
        {
            ArenaStop(slot.LossesInARow > 0 ? "défaite en arène : le personnage n'est plus sur La Cuirasse [-25,36]" : "Mode Arène : place le personnage sur La Cuirasse [-25,36], puis relance");
            return;
        }

        if (slot.LossesInARow >= ArenaDefeats)
        {
            ArenaStop($"{slot.LossesInARow} défaites de suite en arène : le bot s'arrête pour garder tes pierres");
            return;
        }

        if (WaitsToRetry)
        {
            return;
        }

        if (BankDue())
        {
            await BankAsync();
            if (_inFight || !_mapReady || _myCell < 0 || Paused)
            {
                return;
            }
        }

        _stone = NextStone();
        if (_stone == 0)
        {
            ArenaStop(_stonesRefused.Count > 0 ? "le jeu refuse les pierres d'âme ici"
                : slot.Settings.ArenaStone > 0 ? "plus de pierre d'âme du type choisi dans le sac"
                : "plus de pierre d'âme de gardien de donjon dans le sac");
            return;
        }

        await WaitClientQuietAsync();
        await WearSetAsync();
        await Task.Delay(Random.Shared.Next(900, 2200), _token);
        CheckRequests();
        if (_inFight || Paused || WaitsForHand() || !_mapReady || _mapId != ArenaMap || !_items.TryGetValue(_stone, out var pile))
        {
            return;
        }

        var souls = SoulsOf(_stone);
        log($"ARENA using stone {_stone} ({(souls.Length > 0 ? souls : "monsters unknown")}), {pile.Quantity} held");
        Tell("Arène : utilise une pierre d'âme", $"{(souls.Length > 0 ? souls + ", " : string.Empty)}{pile.Quantity.ToString(CultureInfo.InvariantCulture)} pierre(s).");

        // The outcome is not the one of the last group attacked in the world.
        _attackedSig = string.Empty;
        await SendAsync("ObjectUseMessage", new Dictionary<string, object?> { ["objectUID"] = _stone });
        if (await WaitAsync((name, _) => name == "GameFightStartingMessage", 6) || _inFight)
        {
            _stoneRefusals = 0;
            return;
        }

        if (++_stoneRefusals < ArenaRefusals)
        {
            RetryLater(_stoneRefusals, "Arène", "la pierre n'a pas ouvert de combat");
            return;
        }

        log($"ARENA stone {_stone} refused {_stoneRefusals} times: not used any more");
        _stoneRefusals = 0;
        _stonesRefused.Add(_stone);
        LookAgain();
    }

    /// <summary>
    /// A Nouvelle Main is due, this character's or its companion's: no stone for 20 seconds after the fight, the time for it to begin
    /// (it then stops this bot itself). A Nouvelle Main that still cannot begin no longer holds the arena: it is looked at again after the next fight.
    /// </summary>
    private bool WaitsForHand()
    {
        if (slot.HandWantedAt == default)
        {
            return false;
        }

        if (DateTime.UtcNow - slot.HandWantedAt < TimeSpan.FromSeconds(20))
        {
            slot.NewHand = string.IsNullOrEmpty(slot.NewHand) ? "Arène en attente : Nouvelle Main à faire…" : slot.NewHand;
            return true;
        }

        log("ARENA: the Nouvelle Main did not begin, the arena goes on");
        slot.HandWantedAt = default;
        return false;
    }

    private void ArenaStop(string reason)
    {
        log($"ARENA stop: {reason}");
        slot.SetPaused(true, reason);
        Publish();
    }
}
