using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Boss rules of data/monster-rules.json that say when a boss can be hurt and what to kill before it:
///   "killFirst": [ids]          the monsters (usually its summons) the bot kills before anything else while the boss is alive;
///   "vulnerableWhen": "..."     the boss is left alone until this holds:
///       "noSummonAlive"         none of its killFirst monsters (or, without killFirst, none of the fight's summons) is alive;
///       "resistBelow:N"         its lowest elemental resistance is below N % (Moon: 200 % everywhere, -200 % for one turn
///                               once the four totems are in their zones: data/boss-mechanics.json);
///       "state:N" / "noState:N" it has / has not the fight state N.
/// Resistances are the game's own (data/boss-mechanics.json, or the rule's "baseResist") plus the boosts the server announces
/// (GameActionFightDispellableEffectMessage, FightTemporaryBoostEffect, effects 210-214 up and 215-219 down).
/// </summary>
internal sealed partial class FightBot
{
    private const double KillFirstWeight = 3;

    private sealed record ResistBoost(long Target, int Element, long Delta, long Turn, int TurnsLeft);

    /// <summary>Whose turn it is, 0 before the first one.</summary>
    private long _resistTurn;

    /// <summary>Resistance boosts on the fighters now, by fighter and effect uid: each fighter counts its own effects.</summary>
    private readonly Dictionary<(long Target, long Uid), ResistBoost> _resistBoosts = [];

    /// <summary>The fighters summoned during this fight.</summary>
    private readonly HashSet<long> _summoned = [];

    /// <summary>Whether each boss with a "vulnerableWhen" was last seen open to damage (to log changes only).</summary>
    private readonly Dictionary<long, bool> _windowOpen = [];

    private readonly HashSet<string> _badConditions = [];

    private static Dictionary<long, long[]>? _gameResist;

    // Resistance index of the boosts (210 + index: Terre, Eau, Air, Feu, Neutre) for a spell effect's element (0 neutral, 1 earth,
    // 2 fire, 3 water, 4 air).
    private static int ResistIndex(int element) => element switch { 1 => 0, 3 => 1, 4 => 2, 2 => 3, _ => 4 };

    private void TrackBossRules(string name, IReadOnlyDictionary<string, object?> fields)
    {
        TrackRecord(name, fields);
        TrackBossActions(name, fields);
        TrackBeside(name, fields);
        TrackShove(name, fields);
        TrackGrounds(name, fields);
        TrackBossLearning(name, fields);
        if (name is "GameActionFightDispellableEffectMessage" or "GameActionFightDispellEffectMessage" or "GameActionFightDispellMessage" or "GameFightTurnEndMessage")
        {
            // Resistances may change with it.
            _damageMemo.Clear();
        }

        switch (name)
        {
            // Only what a monster summons: the character's and its allies' summons are not enemies.
            case "GameActionFightSummonMessage" when fields.GetValueOrDefault("summons") is List<object?> summons && ToLong(fields["sourceId"]) < 0:
                foreach (var summon in summons.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    var id = ToLong(summon["contextualId"]);
                    if (id >= 0)
                    {
                        continue;
                    }

                    _summoned.Add(id);
                    if (summon.TryGetValue("creatureGenericId", out var kind))
                    {
                        _kindOf[id] = ToLong(kind);
                        if (RuleOfKind(ToLong(kind)) is { } rule)
                        {
                            _ruleOf[id] = rule;
                        }
                    }

                    Track(id, summon.GetValueOrDefault("disposition") as IReadOnlyDictionary<string, object?>, summon.GetValueOrDefault("$type") as string);
                }

                UseMoreRules();

                break;
            case "GameActionFightDispellableEffectMessage" when fields.GetValueOrDefault("effect") is IReadOnlyDictionary<string, object?> effect
                && effect.GetValueOrDefault("$type") as string == "FightTemporaryBoostEffect"
                && ToLong(effect.GetValueOrDefault("effectId") ?? 0L) is >= 210 and <= 219:
                var effectId = (int)ToLong(effect["effectId"]);
                var delta = Math.Abs(ToLong(effect.GetValueOrDefault("delta") ?? 0L));
                _resistBoosts[(ToLong(effect["targetId"]), ToLong(effect["uid"]))] = new ResistBoost(
                    ToLong(effect["targetId"]), (effectId - 210) % 5, effectId >= 215 ? -delta : delta, _resistTurn != 0 ? _resistTurn : ToLong(fields["sourceId"]), (int)ToLong(effect["turnDuration"]));
                break;
            case "GameActionFightDispellEffectMessage":
                _resistBoosts.Remove((ToLong(fields["targetId"]), ToLong(fields["boostUID"])));
                break;
            case "GameActionFightDispellMessage":
                foreach (var uid in _resistBoosts.Where(b => b.Value.Target == ToLong(fields["targetId"])).Select(b => b.Key).ToList())
                {
                    _resistBoosts.Remove(uid);
                }

                break;
            case "GameFightTurnStartMessage":
                // It runs in turns of whoever was playing when it was put, not of its caster: Kimbo's opening, put by his Disciple's glyph when
                // Kimbo's turn begins, lasts until his next one (23 Dec, 13:41), and the bot closed it as soon as the Disciple had played.
                _resistTurn = ToLong(fields["id"]);
                UseMoreRules();
                foreach (var (uid, b) in _resistBoosts.Where(b => b.Value.Turn == _resistTurn && b.Value.TurnsLeft > 0).ToList())
                {
                    if (b.TurnsLeft <= 1)
                    {
                        _resistBoosts.Remove(uid);
                    }
                    else
                    {
                        _resistBoosts[uid] = b with { TurnsLeft = b.TurnsLeft - 1 };
                    }
                }

                break;
            case "GameActionFightDeathMessage":
                var dead = ToLong(fields["targetId"]);
                foreach (var uid in _resistBoosts.Where(b => b.Value.Target == dead).Select(b => b.Key).ToList())
                {
                    _resistBoosts.Remove(uid);
                }

                break;
            case "GameFightShowFighterMessage" or "GameFightSynchronizeMessage":
                UseMoreRules();
                break;
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _resistBoosts.Clear();
                _resistTurn = 0;
                _summoned.Clear();
                _windowOpen.Clear();
                (_stay, _fleasFixed, _mustClose, _strikesNear) = (false, false, false, -1);
                break;
        }
    }

    /// <summary>
    /// Whether <paramref name="monster"/> is a boss whose "vulnerableWhen" does not hold now: the planner leaves it alone.
    /// When it holds again, what the bot learnt about the boss taking no damage (FightBot.Immune.cs) is forgotten, to hit it at once.
    /// </summary>
    private bool WaitingForWindow(long monster)
    {
        if (!_ruleOf.TryGetValue(monster, out var rule))
        {
            return false;
        }

        if (ActionsOf(rule) is { } actions && Longs(actions, "hitNeeds").ToList() is { Count: > 0 } needs && !needs.Any(s => HasState(_me, s)))
        {
            // Servitude: the character has not what it takes to hit it without getting the blow back.
            return true;
        }

        if (string.IsNullOrWhiteSpace(rule.VulnerableWhen))
        {
            return false;
        }

        var open = WindowOpen(monster, rule);
        if (!_windowOpen.TryGetValue(monster, out var was) || was != open)
        {
            _windowOpen[monster] = open;
            log($"BOSS {rule.Name} ({monster}): {(open ? "can be hurt now" : "cannot be hurt yet")} ({rule.VulnerableWhen})");
            if (open)
            {
                _immuneAt.Remove(monster);
                _everImmune.Remove(monster);
                _misses.Remove(monster);
            }
        }

        return !open;
    }

    private bool WindowOpen(long monster, MonsterRule rule)
    {
        var condition = rule.VulnerableWhen!.Trim();
        var colon = condition.IndexOf(':', StringComparison.Ordinal);
        var key = (colon < 0 ? condition : condition[..colon]).Replace(" ", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var number = colon < 0 ? 0 : long.TryParse(condition[(colon + 1)..].Trim(), out var n) ? n : 0;
        switch (key)
        {
            case "nosummonalive":
                return !_monsters.Keys.Any(m => m != monster && (rule.KillFirst is { Length: > 0 } kinds
                    ? _kindOf.TryGetValue(m, out var kind) && kinds.Contains(kind)
                    : _summoned.Contains(m)));
            case "resistbelow":
                return LowestResist(monster, rule) < number;
            case "state":
                return StatesOn.Any(s => s.Target == monster && s.State == number);
            case "nostate":
                return !StatesOn.Any(s => s.Target == monster && s.State == number);
            default:
                if (_badConditions.Add(condition))
                {
                    log($"BOSS {rule.Name}: vulnerableWhen \"{condition}\" not understood: ignored");
                }

                return true;
        }
    }

    /// <summary>The boss' lowest elemental resistance now, in %: the game's value plus the boosts announced in this fight.</summary>
    private long LowestResist(long monster, MonsterRule rule)
    {
        var lowest = long.MaxValue;
        for (var index = 0; index < 5; index++)
        {
            lowest = Math.Min(lowest, ResistNow(monster, rule, index));
        }

        return lowest;
    }

    /// <summary>The boss' resistance now in one element (<see cref="ResistIndex"/>), in %.</summary>
    private long ResistNow(long monster, MonsterRule rule, int index) =>
        BaseResist(monster, rule, index) + _resistBoosts.Values.Where(b => b.Target == monster && b.Element == index).Sum(b => b.Delta);

    private long BaseResist(long monster, MonsterRule rule, int index)
    {
        if (rule.BaseResist is { } written)
        {
            return written;
        }

        if (_kindOf.TryGetValue(monster, out var kind) && GameResist().TryGetValue(kind, out var known))
        {
            return known[index];
        }

        // The fight's own figures: 33 to 37 are the % resistances (Terre, Feu, Eau, Air, Neutre).
        var stat = index switch { 0 => 33, 1 => 35, 2 => 36, 3 => 34, _ => 37 };
        return _fighterStats.TryGetValue(monster, out var stats) ? stats.GetValueOrDefault(stat).Total : 0;
    }

    /// <summary>
    /// Whether a spell is no use on a boss waiting for its resistances to drop: every element it hits in is still at the rule's threshold
    /// or above (Kimbo on a "pair" glyph: Air and Feu drop by 400 %, Eau and Terre rise by 800 %).
    /// </summary>
    private bool ResistBlocks(long monster, SpellLevel level)
    {
        if (!_ruleOf.TryGetValue(monster, out var rule) || rule.VulnerableWhen is not { } condition
            || !condition.Replace(" ", string.Empty, StringComparison.Ordinal).StartsWith("resistBelow:", StringComparison.OrdinalIgnoreCase)
            || !long.TryParse(condition[(condition.IndexOf(':', StringComparison.Ordinal) + 1)..].Trim(), out var threshold))
        {
            return false;
        }

        var elements = level.Effects.Where(e => e.Element >= 0).Select(e => ResistIndex(e.Element == 5 ? BestElement() : e.Element)).Distinct().ToList();
        return elements.Count > 0 && elements.All(index => ResistNow(monster, rule, index) >= threshold);
    }

    /// <summary>The lowest elemental resistance of each boss, from data/boss-mechanics.json (tools/GearData/boss_mechanics.py).</summary>
    private Dictionary<long, long[]> GameResist()
    {
        if (_gameResist is null)
        {
            var all = new Dictionary<long, long[]>();
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "boss-mechanics.json");
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var boss in document.RootElement.GetProperty("bosses").EnumerateObject())
                    {
                        if (boss.Value.TryGetProperty("resistances", out var res) && res.ValueKind == JsonValueKind.Object)
                        {
                            long Of(string element) => res.TryGetProperty(element, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
                            all[long.Parse(boss.Name, System.Globalization.CultureInfo.InvariantCulture)] = [Of("Terre"), Of("Eau"), Of("Air"), Of("Feu"), Of("Neutre")];
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                log($"boss resistances not read: {e.Message}");
            }

            _gameResist = all;
        }

        return _gameResist;
    }

    /// <summary>How much more <paramref name="monster"/> is worth hitting because a living boss of the fight must lose it first ("killFirst").</summary>
    private double KillFirstFactor(long monster)
    {
        if (!_kindOf.TryGetValue(monster, out var kind))
        {
            return 1;
        }

        foreach (var other in _monsters.Keys)
        {
            if (other != monster && _ruleOf.TryGetValue(other, out var rule) && rule.KillFirst is { Length: > 0 } kinds && kinds.Contains(kind))
            {
                return KillFirstWeight;
            }
        }

        return PlayerTarget(kind);
    }
}
