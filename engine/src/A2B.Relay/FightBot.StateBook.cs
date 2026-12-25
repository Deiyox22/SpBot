using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Every fight state of the game, its name and what it forbids, and the monsters that can never be pushed, carried or swapped
/// (data/alea-fight-states.json, from the game's own SpellStates and Monsters tables: engine/tools/AleaData/states.py).
/// FightBot.States.cs keeps track of who has which state; this says what each one means.
/// </summary>
internal sealed partial class FightBot
{
    private sealed record StateInfo(string Name, HashSet<string> Is, bool Silent);

    /// <summary>What can be done to a fighter to change its place.</summary>
    private enum Shift
    {
        Push,
        Carry,
        Swap,
    }

    private static readonly StateInfo Nothing = new("?", [], true);
    private static Dictionary<string, (Dictionary<int, StateInfo> States, Dictionary<int, HashSet<string>> Cannot)> _stateBooks = [];

    private (Dictionary<int, StateInfo> States, Dictionary<int, HashSet<string>> Cannot) StateBook()
    {
        // By folder: each server has its own data, and its own numbers.
        var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-fight-states.json");
        if (_stateBooks.TryGetValue(path, out var known))
        {
            return known;
        }

        var (states, cannot) = (new Dictionary<int, StateInfo>(), new Dictionary<int, HashSet<string>>());
        try
        {
            if (File.Exists(path))
            {
                static HashSet<string> Words(JsonElement list) => list.EnumerateArray().Select(w => w.GetString() ?? string.Empty).ToHashSet();
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var state in document.RootElement.GetProperty("states").EnumerateObject())
                {
                    states[int.Parse(state.Name, CultureInfo.InvariantCulture)] = new(state.Value.GetProperty("name").GetString() ?? "?",
                        state.Value.TryGetProperty("is", out var words) ? Words(words) : [], state.Value.TryGetProperty("silent", out _));
                }

                foreach (var monster in document.RootElement.GetProperty("cannot").EnumerateObject())
                {
                    cannot[int.Parse(monster.Name, CultureInfo.InvariantCulture)] = Words(monster.Value);
                }
            }
        }
        catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            log($"table of states not read: {e.Message}");
        }

        // Replaced, not changed: several characters read it at the same time.
        _stateBooks = new(_stateBooks) { [path] = (states, cannot) };
        return (states, cannot);
    }

    private StateInfo Meaning(int state) => StateBook().States.GetValueOrDefault(state) ?? Nothing;

    private bool Has(long fighter, string what) => StatesOn.Any(s => s.Target == fighter && Meaning(s.State).Is.Contains(what));

    /// <summary>Whether nothing known keeps the monster where it is: its kind, or a state it has now (Enraciné, Indéplaçable, Inébranlable...).</summary>
    private bool CanShift(long monster, Shift how)
    {
        var kindForbids = _kindOf.TryGetValue(monster, out var kind) && StateBook().Cannot.TryGetValue((int)kind, out var cannot)
            && cannot.Contains(how switch { Shift.Push => "push", Shift.Carry => "carry", _ => "swap" });
        return !kindForbids && !Has(monster, "fixed")
            && how switch
            {
                Shift.Push => !Has(monster, "noPush"),
                Shift.Swap => !Has(monster, "noSwap"),
                // Pesanteur and Lourd: the spells that carry name them, the states themselves say nothing.
                _ => !HasState(monster, 7) && !HasState(monster, 63) && !Has(monster, "noPush"),
            };
    }

    /// <summary>
    /// Whether a state keeps the monster from hurting anyone on its next turn (Pacifiste, Gelé, Silencieux...). One put by this character for
    /// its last turn ends with the character's own turn, before the monster plays. A carrier can still throw, a bomb still goes off.
    /// </summary>
    private bool Harmless(long monster) => StatesOn.Any(s => s.Target == monster && !(s.Source == _me && s.TurnsLeft == 1)
        && Meaning(s.State).Is is var what && (what.Contains("noDamage") || (what.Contains("noSpell") && s.State is not (3 or 2445))));

    /// <summary>One line in the journal for a state that comes on a fighter or leaves it: what a boss does is read there.</summary>
    private void TellState(ActiveState s, bool gone)
    {
        var meaning = Meaning(s.State);
        if ((meaning.Silent && meaning.Is.Count == 0) || meaning == Nothing || meaning.Is.Any(w => w.StartsWith("invulnerable", StringComparison.Ordinal)))
        {
            // The invulnerabilities have their own line.
            return;
        }

        var what = meaning.Is.Count == 0 ? string.Empty : $" [{string.Join(", ", meaning.Is)}]";
        log($"STATE {meaning.Name} ({s.State}) {(gone ? "gone from" : "on")} {(s.Target == _me ? "the character" : s.Target)}{what}{(gone || s.TurnsLeft <= 0 ? string.Empty : $" for {s.TurnsLeft} turn(s)")}");
    }

    /// <summary>The states already on the fighters when the character comes back into a fight (a reconnection, a relay started again).</summary>
    private void ResumeStates(IReadOnlyDictionary<string, object?> fields)
    {
        foreach (var one in (fields.GetValueOrDefault("effects") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>())
        {
            TrackStates("GameActionFightDispellableEffectMessage", one);
        }
    }
}
