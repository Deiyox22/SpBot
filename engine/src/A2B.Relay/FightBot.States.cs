using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The fight states that keep a fighter from being damaged, as the game itself defines them (data/alea-states.json, from SpellStates.d2o:
/// Invulnérable, Invulnérable à Distance, Invulnérable en Mêlée, Solar's Aurore, Zénith and Crépuscule...). The server puts a state on a
/// fighter with GameActionFightDispellableEffectMessage (FightTemporaryBoostStateEffect) and takes it away with GameActionFightDispellEffectMessage,
/// or at the end of its duration, counted in turns of the fighter that cast it. The planner never aims at a fighter that cannot be hurt
/// from where the character would cast.
/// </summary>
internal sealed partial class FightBot
{
    [Flags]
    private enum Shield
    {
        None = 0,
        Melee = 1,
        Range = 2,
        All = Melee | Range,
    }

    private sealed record ActiveState(long Target, int State, long Source, int TurnsLeft, bool Off = false, int LastRound = int.MaxValue);

    /// <summary>The effect that turns a state off for some turns, without taking it away (the Pantin's on Dramak's invulnerability).</summary>
    private const int StateOffEffect = 952;

    /// <summary>The states that hold now: those on the fighters, less the ones turned off.</summary>
    private IEnumerable<ActiveState> StatesOn => _activeStates.Values.Where(s => !s.Off && !_activeStates.Values.Any(o => o.Off && o.Target == s.Target && o.State == s.State && _round <= o.LastRound));

    private static bool TurnsStateOff(IReadOnlyDictionary<string, object?> effect) => ToLong(effect.GetValueOrDefault("effectId") ?? 0L) == StateOffEffect;

    private static Dictionary<int, (string Name, Shield Shield)>? _shieldStates;

    /// <summary>
    /// The states on the fighters now, by fighter and effect uid: each fighter counts its own effects (17 Dec: the four monsters of a wave
    /// came invulnerable, all under uid 1, and only the last was known to be).
    /// </summary>
    private readonly Dictionary<(long Target, long Uid), ActiveState> _activeStates = [];

    private Dictionary<int, (string Name, Shield Shield)> ShieldStates()
    {
        if (_shieldStates is null)
        {
            var all = new Dictionary<int, (string, Shield)>();
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-states.json");
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var state in document.RootElement.GetProperty("states").EnumerateObject())
                    {
                        var shield = Shield.None;
                        foreach (var kind in state.Value.GetProperty("invulnerable").EnumerateArray())
                        {
                            shield |= kind.GetString() switch { "all" => Shield.All, "melee" => Shield.Melee, "range" => Shield.Range, _ => Shield.None };
                        }

                        all[int.Parse(state.Name, System.Globalization.CultureInfo.InvariantCulture)] = (state.Value.GetProperty("name").GetString() ?? state.Name, shield);
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                log($"fight states not read: {e.Message}");
            }

            _shieldStates = all;
        }

        return _shieldStates;
    }

    private void TrackStates(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameActionFightDispellableEffectMessage" when fields.GetValueOrDefault("effect") is IReadOnlyDictionary<string, object?> effect
                && (effect.GetValueOrDefault("$type") as string == "FightTemporaryBoostStateEffect"
                    || (TurnsStateOff(effect) && effect.GetValueOrDefault("$type") as string == "FightTemporaryBoostEffect")):
                var state = (int)ToLong(effect.GetValueOrDefault("stateId") ?? effect["delta"]);
                var target = ToLong(effect["targetId"]);
                _activeStates[(target, ToLong(effect["uid"]))] = new ActiveState(target, state, ToLong(fields["sourceId"]), (int)ToLong(effect["turnDuration"]));
                if (TurnsStateOff(effect))
                {
                    // Counted in rounds too: the fighter that cast it may be dead, and have no turn to count any more.
                    var turns = (int)ToLong(effect["turnDuration"]);
                    _activeStates[(target, ToLong(effect["uid"]))] = new ActiveState(target, state, ToLong(fields["sourceId"]), turns, true, turns > 0 ? _round + turns : int.MaxValue);
                    if (target != _me && ShieldStates().TryGetValue(state, out var off))
                    {
                        log($"STATE {off.Name} ({state}) off on {target} for {turns} turn(s): can be hurt");
                    }

                    break;
                }

                TellState(_activeStates[(target, ToLong(effect["uid"]))], false);
                if (target != _me && ShieldStates().TryGetValue(state, out var shield))
                {
                    log($"STATE {shield.Name} ({state}) on {target}: {Describe(shield.Shield)}");
                }

                break;
            case "GameActionFightDispellEffectMessage":
                if (_activeStates.Remove((ToLong(fields["targetId"]), ToLong(fields["boostUID"])), out var gone) && gone.Target != _me && ShieldStates().TryGetValue(gone.State, out var was))
                {
                    log(gone.Off ? $"STATE {was.Name} ({gone.State}) back on {gone.Target}" : $"STATE {was.Name} ({gone.State}) gone from {gone.Target}");
                }

                if (gone is { Off: false })
                {
                    TellState(gone, true);
                }

                break;
            case "GameFightResumeMessage" or "GameFightResumeWithSlavesMessage":
                ResumeStates(fields);
                break;
            case "GameActionFightDispellMessage":
                // Everything that can be dispelled is taken off the target.
                foreach (var uid in _activeStates.Where(s => s.Value.Target == ToLong(fields["targetId"])).Select(s => s.Key).ToList())
                {
                    _activeStates.Remove(uid);
                }

                break;
            case "GameFightTurnEndMessage":
                // Durations run in turns of the fighter that cast the effect; -1000 and below last until taken away.
                var ended = ToLong(fields["id"]);
                foreach (var (uid, s) in _activeStates.Where(s => s.Value.Source == ended && s.Value.TurnsLeft > 0).ToList())
                {
                    if (s.TurnsLeft <= 1)
                    {
                        _activeStates.Remove(uid);
                    }
                    else
                    {
                        _activeStates[uid] = s with { TurnsLeft = s.TurnsLeft - 1 };
                    }
                }

                break;
            case "GameActionFightDeathMessage":
                var dead = ToLong(fields["targetId"]);
                foreach (var uid in _activeStates.Where(s => s.Value.Target == dead).Select(s => s.Key).ToList())
                {
                    _activeStates.Remove(uid);
                }

                break;
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _activeStates.Clear();
                break;
        }

        static string Describe(Shield shield) => shield switch { Shield.All => "cannot be hurt", Shield.Melee => "cannot be hurt in melee", _ => "cannot be hurt at range" };
    }

    /// <summary>Whether <paramref name="fighter"/> takes no damage from a caster standing at <paramref name="origin"/>.</summary>
    private bool Shielded(long fighter, int origin, int fighterCell)
    {
        var shield = Shield.None;
        foreach (var s in StatesOn)
        {
            if (s.Target == fighter && ShieldStates().TryGetValue(s.State, out var known))
            {
                shield |= known.Shield;
            }
        }

        if (!_tryAnyway && FoundImmune(fighter))
        {
            // Hit for nothing although no state says so (FightBot.Immune.cs).
            return true;
        }

        return shield != Shield.None && (shield == Shield.All || shield.HasFlag(Distance(origin, fighterCell) <= 1 ? Shield.Melee : Shield.Range));
    }
}
