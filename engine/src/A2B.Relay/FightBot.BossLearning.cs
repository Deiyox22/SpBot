using System.Text.Json;
using System.Text.Json.Nodes;

namespace A2B.Relay;

/// <summary>
/// Learning how a boss loses its protection, from the fights themselves: the bot's and the player's own (the relay sees both).
/// A monster the team's casts hit twice without any loss of life is "protected". When it loses life again, what changed since is
/// written to data/learned-boss-rules.json: monsters that died ("death:kind"), states that left it ("stateGone:id") or came
/// ("stateOn:id"), a resistance drop ("resistDrop"), who hit it ("bySummon", "melee", "range"), the element, the round's parity.
/// A change seen in two such moments becomes a rule, used when data/monster-rules.json has none for that monster:
/// death -> killFirst, stateGone -> vulnerableWhen noState, stateOn -> vulnerableWhen state, resistDrop -> resistBelow:100,
/// bySummon -> summonNear, melee -> touch in melee.
/// </summary>
internal sealed partial class FightBot
{
    private const int LearnAfterMisses = 2;
    private const int LearnedAfterSightings = 2;

    /// <summary>A change must come with this share of the times the monster was hurt again, or it was there by chance.</summary>
    private const double LearnedShare = 0.6;

    /// <summary>A state seen on more kinds of monsters than this says nothing about one boss (15 Dec: 5437 on 53 kinds, 3551 on 28).</summary>
    private const int CommonStateKinds = 4;

    private static readonly object LearnedLock = new();
    private static JsonObject? _learned;
    private static readonly Dictionary<long, MonsterRule?> LearnedRules = [];

    /// <summary>What happened in this fight, in order: (sequence, key, fighter concerned).</summary>
    private readonly List<(int Seq, string Key, long Fighter)> _fightLog = [];
    private int _seq;
    private readonly Dictionary<long, int> _learnMisses = [];
    private readonly Dictionary<long, int> _protectedSince = [];
    private readonly Dictionary<long, (long Source, int Seq)> _pendingHits = [];
    private readonly HashSet<long> _ourSummons = [];

    private string LearnedPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "learned-boss-rules.json");

    private void TrackBossLearning(string name, IReadOnlyDictionary<string, object?> fields)
    {
        _seq++;
        switch (name)
        {
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _fightLog.Clear();
                _learnMisses.Clear();
                _protectedSince.Clear();
                _pendingHits.Clear();
                _ourSummons.Clear();
                break;
            case "GameActionFightSummonMessage" when ToLong(fields["sourceId"]) > 0 && fields.GetValueOrDefault("summons") is List<object?> summons:
                foreach (var summon in summons.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    _ourSummons.Add(ToLong(summon["contextualId"]));
                }

                break;
            case "GameActionFightDeathMessage":
                var dead = ToLong(fields["targetId"]);
                if (_kindOf.TryGetValue(dead, out var deadKind))
                {
                    _fightLog.Add((_seq, $"death:{deadKind}", dead));
                }

                break;
            case "GameActionFightDispellableEffectMessage" when fields.GetValueOrDefault("effect") is IReadOnlyDictionary<string, object?> effect:
                var on = ToLong(effect.GetValueOrDefault("targetId") ?? 0L);
                if (effect.GetValueOrDefault("$type") as string == "FightTemporaryBoostStateEffect")
                {
                    // A state turned off frees the boss from it: the opposite of one that comes.
                    _fightLog.Add((_seq, $"{(TurnsStateOff(effect) ? "stateGone" : "stateOn")}:{ToLong(effect["stateId"])}", on));
                }
                else if (ToLong(effect.GetValueOrDefault("effectId") ?? 0L) is >= 215 and <= 219)
                {
                    _fightLog.Add((_seq, "resistDrop", on));
                }

                break;
            case "GameActionFightDispellEffectMessage":
                // The state's uid is already gone from _activeStates when this runs after TrackStates: look it up in the log instead.
                break;
            case "GameActionFightSpellCastMessage":
                var source = ToLong(fields["sourceId"]);
                var aimed = ToLong(fields.GetValueOrDefault("targetId") ?? 0L);
                if ((source > 0 || _ourSummons.Contains(source)) && aimed < 0 && _monsters.ContainsKey(aimed))
                {
                    SettlePendingHits(source);
                    _pendingHits[aimed] = (source, _seq);
                }

                break;
            case "GameFightTurnEndMessage":
                SettlePendingHits(null);
                break;
            case "GameActionFightLifeAndShieldPointsLostMessage" when ToLong(fields.GetValueOrDefault("loss") ?? 0L) == 0 && ToLong(fields.GetValueOrDefault("shieldLoss") ?? 0L) > 0:
                // Only its shield was hit: not a hit for nothing, and nothing to learn yet.
                _pendingHits.Remove(ToLong(fields["targetId"]));
                _learnMisses.Remove(ToLong(fields["targetId"]));
                break;
            case "GameActionFightLifePointsLostMessage" or "GameActionFightLifeAndShieldPointsLostMessage" when Signed(fields.GetValueOrDefault("loss") ?? 0L) > 0:
                var target = ToLong(fields["targetId"]);
                if (ToLong(fields["sourceId"]) is var hitter && (hitter > 0 || _ourSummons.Contains(hitter)))
                {
                    DenyLearnedWindow(target);
                }

                _pendingHits.Remove(target);
                _learnMisses.Remove(target);
                if (_protectedSince.Remove(target, out var since))
                {
                    LearnFrom(target, since, ToLong(fields["sourceId"]), fields.GetValueOrDefault("elementId") is { } element ? ToLong(element) : -1);
                }

                break;
        }

        // States that left a fighter: compared with what TrackStates still holds.
        if (name is "GameActionFightDispellEffectMessage" or "GameActionFightDispellMessage" or "GameFightTurnEndMessage")
        {
            foreach (var (seq, key, fighter) in _fightLog.Where(e => e.Key.StartsWith("stateOn:", StringComparison.Ordinal)).ToList())
            {
                var state = int.Parse(key[8..], System.Globalization.CultureInfo.InvariantCulture);
                if (!StatesOn.Any(s => s.Target == fighter && s.State == state)
                    && !_fightLog.Any(e => e.Seq > seq && e.Fighter == fighter && e.Key == $"stateGone:{state}"))
                {
                    _fightLog.Add((_seq, $"stateGone:{state}", fighter));
                }
            }
        }
    }

    /// <summary>The team's hits that drew no loss of life: two in a row on a boss and it is counted as protected.</summary>
    private void SettlePendingHits(long? bySource)
    {
        foreach (var (monster, hit) in _pendingHits.Where(p => bySource is null || p.Value.Source == bySource).ToList())
        {
            _pendingHits.Remove(monster);
            if (!_monsters.ContainsKey(monster) || _protectedSince.ContainsKey(monster))
            {
                continue;
            }

            var misses = _learnMisses[monster] = _learnMisses.GetValueOrDefault(monster) + 1;
            if (misses >= LearnAfterMisses && _kindOf.TryGetValue(monster, out var kind) && (GameResist().ContainsKey(kind) || _ruleOf.ContainsKey(monster)))
            {
                _protectedSince[monster] = hit.Seq;
                log($"LEARN {NamesOf([kind])} ({monster}) hit {misses} times for nothing: watching what makes it lose life again");
            }
        }
    }

    private void LearnFrom(long target, int since, long source, long element)
    {
        if (!_kindOf.TryGetValue(target, out var kind))
        {
            return;
        }

        var keys = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var (seq, key, fighter) in _fightLog.Where(e => e.Seq > since))
        {
            if (key.StartsWith("death:", StringComparison.Ordinal) && fighter != target)
            {
                keys.Add(key);
            }
            else if (fighter == target)
            {
                keys.Add(key);
            }
        }

        var from = source == _me ? _myCell : _allies.TryGetValue(source, out var allyCell) ? allyCell : _monsters.GetValueOrDefault(source, -1);
        if (_ourSummons.Contains(source))
        {
            keys.Add("bySummon");
        }

        if (from >= 0 && _monsters.TryGetValue(target, out var at))
        {
            keys.Add(Distance(from, at) <= 1 ? "melee" : "range");
        }

        if (element >= 0)
        {
            keys.Add($"element:{element}");
        }

        keys.Add(_round % 2 == 0 ? "round:even" : "round:odd");
        var manual = Paused || !upstream.CanAct(_me, _inFight);
        log($"LEARN {NamesOf([kind])} ({target}) lost life again{(manual ? " (player's fight)" : string.Empty)}: {string.Join(", ", keys)}");
        SaveLearned(kind, NamesOf([kind]), keys, manual);
    }

    private void SaveLearned(long kind, string name, IReadOnlyCollection<string> keys, bool manual)
    {
        lock (LearnedLock)
        {
            var root = LoadLearned();
            var bosses = root["bosses"] as JsonObject ?? (JsonObject)(root["bosses"] = new JsonObject());
            var entry = bosses[kind.ToString(System.Globalization.CultureInfo.InvariantCulture)] as JsonObject;
            if (entry is null)
            {
                entry = new JsonObject { ["name"] = name, ["seen"] = 0, ["keys"] = new JsonObject(), ["observations"] = new JsonArray() };
                bosses[kind.ToString(System.Globalization.CultureInfo.InvariantCulture)] = entry;
            }

            entry["seen"] = (entry["seen"]?.GetValue<int>() ?? 0) + 1;
            var counts = entry["keys"] as JsonObject ?? (JsonObject)(entry["keys"] = new JsonObject());
            foreach (var key in keys)
            {
                counts[key] = (counts[key]?.GetValue<int>() ?? 0) + 1;
            }

            var observations = entry["observations"] as JsonArray ?? (JsonArray)(entry["observations"] = new JsonArray());
            observations.Add(new JsonObject
            {
                ["at"] = DateTime.Now.ToString("s", System.Globalization.CultureInfo.InvariantCulture),
                ["by"] = slot.Name,
                ["manual"] = manual,
                ["round"] = _round,
                ["keys"] = new JsonArray(keys.Select(k => (JsonNode?)JsonValue.Create(k)).ToArray()),
            });
            while (observations.Count > 30)
            {
                observations.RemoveAt(0);
            }

            WriteLearned();
            LearnedRules.Remove(kind);
        }
    }

    /// <summary>Whether a rule was learnt by the bot rather than written by hand or read off the game's data.</summary>
    private static bool IsLearnt(MonsterRule? rule) => rule is not null && rule.Name.EndsWith(" (learnt)", StringComparison.Ordinal);

    /// <summary>Whether the monster is left alone only because of a rule the bot learnt, which may be wrong.</summary>
    private bool LearntWindowClosed(long monster) =>
        _ruleOf.TryGetValue(monster, out var rule) && IsLearnt(rule) && !string.IsNullOrWhiteSpace(rule.VulnerableWhen) && !WindowOpen(monster, rule);

    /// <summary>
    /// The team hurt a monster while the rule it learnt says it cannot be hurt: the rule is wrong, and dropped for good (15 Dec: eleven kinds
    /// lost life that way, Mallefisk 18,621; taken as protected, they were left alone and the fight was abandoned or lost).
    /// </summary>
    private void DenyLearnedWindow(long target)
    {
        if (!LearntWindowClosed(target) || !_kindOf.TryGetValue(target, out var kind))
        {
            return;
        }

        var wrong = _ruleOf[target].VulnerableWhen!;
        lock (LearnedLock)
        {
            if ((LoadLearned()["bosses"] as JsonObject)?[kind.ToString(System.Globalization.CultureInfo.InvariantCulture)] is not JsonObject entry)
            {
                return;
            }

            var denied = entry["wrong"] as JsonArray ?? (JsonArray)(entry["wrong"] = new JsonArray());
            if (!denied.Any(d => d?.GetValue<string>() == wrong))
            {
                denied.Add(JsonValue.Create(wrong));
                log($"LEARN {NamesOf([kind])} ({target}) was hurt although \"{wrong}\" does not hold: that rule is dropped");
                WriteLearned();
            }

            LearnedRules.Remove(kind);
        }

        foreach (var same in _kindOf.Where(k => k.Value == kind && _ruleOf.ContainsKey(k.Key)).Select(k => k.Key).ToList())
        {
            _windowOpen.Remove(same);
            if (RuleOfKind(kind) is { } rule)
            {
                _ruleOf[same] = rule;
            }
            else
            {
                _ruleOf.Remove(same);
            }
        }
    }

    private void WriteLearned()
    {
        try
        {
            File.WriteAllText(LearnedPath, LoadLearned().ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (IOException e)
        {
            log($"learned boss rules not written: {e.Message}");
        }
    }

    /// <summary>Whether a state change was seen on so many kinds of monsters that it says nothing; the game's own protections always count.</summary>
    private bool CommonState(string key)
    {
        var state = key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..];
        return !(int.TryParse(state, out var id) && ShieldStates().TryGetValue(id, out var known) && known.Shield != Shield.None)
            && LoadLearned()["bosses"] is JsonObject bosses
            && bosses.Count(b => b.Value?["keys"] is JsonObject keys && (keys.ContainsKey($"stateOn:{state}") || keys.ContainsKey($"stateGone:{state}"))) > CommonStateKinds;
    }

    private JsonObject LoadLearned()
    {
        if (_learned is null)
        {
            try
            {
                _learned = File.Exists(LearnedPath) ? JsonNode.Parse(File.ReadAllText(LearnedPath)) as JsonObject : null;
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                log($"learned boss rules not read: {e.Message}");
            }

            _learned ??= new JsonObject
            {
                ["source"] = "Written by the relay (FightBot.BossLearning.cs): what changed when a protected boss lost life again. A key seen twice becomes a rule.",
                ["bosses"] = new JsonObject(),
            };
        }

        return _learned;
    }

    /// <summary>The rule learnt for a kind of monster, once a change was seen twice; null otherwise.</summary>
    private MonsterRule? LearnedRule(long kind)
    {
        lock (LearnedLock)
        {
            if (LearnedRules.TryGetValue(kind, out var known))
            {
                return known;
            }

            MonsterRule? rule = null;
            if ((LoadLearned()["bosses"] as JsonObject)?[kind.ToString(System.Globalization.CultureInfo.InvariantCulture)] is JsonObject entry
                && entry["keys"] is JsonObject counts)
            {
                var seen = entry["seen"]?.GetValue<int>() ?? 0;
                var enough = Math.Max(LearnedAfterSightings, (int)Math.Ceiling(LearnedShare * seen));
                var denied = (entry["wrong"] as JsonArray)?.Select(d => d?.GetValue<string>() ?? string.Empty).ToHashSet() ?? [];
                var sure = counts.Where(k => (k.Value?.GetValue<int>() ?? 0) >= enough && !(k.Key.StartsWith("state", StringComparison.Ordinal) && CommonState(k.Key)))
                    .OrderByDescending(k => k.Value?.GetValue<int>() ?? 0).Select(k => k.Key).ToList();
                var killFirst = sure.Where(k => k.StartsWith("death:", StringComparison.Ordinal)).Select(k => long.Parse(k[6..], System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                var gone = sure.Where(k => k.StartsWith("stateGone:", StringComparison.Ordinal)).Select(k => k[10..]).FirstOrDefault(s => !denied.Contains($"noState:{s}"));
                var came = sure.Where(k => k.StartsWith("stateOn:", StringComparison.Ordinal)).Select(k => k[8..])
                    .FirstOrDefault(s => !denied.Contains($"state:{s}") && !(int.TryParse(s, out var id) && ShieldStates().TryGetValue(id, out var known) && known.Shield != Shield.None));
                var when = gone is not null ? $"noState:{gone}" : sure.Contains("resistDrop") && !denied.Contains("resistBelow:100") ? "resistBelow:100" : came is not null ? $"state:{came}" : killFirst.Length > 0 && !denied.Contains("noSummonAlive") ? "noSummonAlive" : null;

                // An action only when every sighting agrees on it.
                var actions = new JsonObject();
                if ((counts["bySummon"]?.GetValue<int>() ?? 0) >= Math.Max(LearnedAfterSightings, seen))
                {
                    actions["summonNear"] = true;
                }

                if ((counts["melee"]?.GetValue<int>() ?? 0) >= Math.Max(LearnedAfterSightings, seen))
                {
                    var touch = new JsonObject { ["melee"] = true };
                    if (gone is not null)
                    {
                        touch["whenState"] = long.Parse(gone, System.Globalization.CultureInfo.InvariantCulture);
                    }

                    actions["touch"] = new JsonArray(touch);
                }

                if (when is not null || killFirst.Length > 0 || actions.Count > 0)
                {
                    var name = entry["name"]?.GetValue<string>() ?? kind.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    rule = new MonsterRule($"{name} (learnt)", false, false, false, 1, killFirst.Length > 0 ? killFirst : null, when, null,
                        actions.Count > 0 ? JsonDocument.Parse(actions.ToJsonString()).RootElement.Clone() : null);
                    log($"LEARN rule for {name}: {(killFirst.Length > 0 ? $"kill first {string.Join(", ", killFirst)}; " : string.Empty)}{when ?? "-"}{(actions.Count > 0 ? $"; {actions.ToJsonString()}" : string.Empty)}");
                }
            }

            LearnedRules[kind] = rule;
            return rule;
        }
    }
}
