using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The fights the character loses or leaves, turn by turn, in data/fight-records.&lt;name&gt;.jsonl: who played, what was cast, who lost
/// what life (and shield), which states came and went, who died, and why the bot left. Only fighter ids, monster kinds, spells, cells
/// and numbers: nothing of the account. One line a fight, at most <see cref="RecordedEvents"/> events (the first ones and the last ones);
/// past <see cref="RecordFileBytes"/> the file is renamed .old and started again. Until 17 Dec nothing said what killed the character.
/// </summary>
internal sealed partial class FightBot
{
    private const int RecordedEvents = 700;
    private const int RecordedFirst = 150;
    private const long RecordFileBytes = 4_000_000;

    private readonly List<string> _record = [];
    private int _recordDropped;

    /// <summary>A line of its own for the record (the bot's choices that the messages do not show).</summary>
    private void RecordNote(string text) => KeepEvent($"note {text}");

    private void KeepEvent(string text)
    {
        if (!_inFight)
        {
            return;
        }

        if (_record.Count >= RecordedEvents)
        {
            // Keep the start and the end: the middle goes.
            _record.RemoveAt(RecordedFirst);
            _recordDropped++;
        }

        _record.Add($"r{_round} {text}");
    }

    private void TrackRecord(string name, IReadOnlyDictionary<string, object?> fields)
    {
        static long L(IReadOnlyDictionary<string, object?> f, string key) => f.TryGetValue(key, out var v) && v is not null ? ToLong(v) : 0;
        switch (name)
        {
            case "GameFightStartingMessage":
                _record.Clear();
                _recordDropped = 0;
                break;
            case "GameFightTurnStartMessage":
                var who = L(fields, "id");
                KeepEvent($"turn {who} at {CellOf(who)} life {(who == _me ? _hp.GetValueOrDefault(_me) : _hp.GetValueOrDefault(who, -1))}");
                break;
            case "GameActionFightSpellCastMessage":
                KeepEvent($"cast {L(fields, "sourceId")} spell {L(fields, "spellId")}/{L(fields, "spellLevel")} on {L(fields, "targetId")} cell {L(fields, "destinationCellId")} from {CellOf(L(fields, "sourceId"))}{(L(fields, "critical") == 2 ? " crit" : string.Empty)}");
                break;
            case "GameActionFightLifePointsLostMessage" or "GameActionFightLifeAndShieldPointsLostMessage":
                KeepEvent($"hurt {L(fields, "targetId")} by {L(fields, "sourceId")} life {L(fields, "loss")} shield {L(fields, "shieldLoss")} element {L(fields, "elementId")}");
                break;
            case "GameActionFightLifePointsGainMessage":
                KeepEvent($"healed {L(fields, "targetId")} by {L(fields, "sourceId")} {L(fields, "delta")}");
                break;
            case "GameActionFightDispellableEffectMessage" when fields.GetValueOrDefault("effect") is IReadOnlyDictionary<string, object?> effect
                && effect.GetValueOrDefault("$type") as string == "FightTemporaryBoostStateEffect":
                KeepEvent($"state {L(effect, "stateId")} on {L(effect, "targetId")} by {L(fields, "sourceId")} turns {L(effect, "turnDuration")} uid {L(effect, "uid")}");
                break;
            case "GameActionFightDispellEffectMessage":
                KeepEvent($"unstate uid {L(fields, "boostUID")} off {L(fields, "targetId")}");
                break;
            case "GameActionFightDispellMessage":
                KeepEvent($"dispel {L(fields, "targetId")}");
                break;
            case "GameActionFightDeathMessage":
                KeepEvent($"dead {L(fields, "targetId")} by {L(fields, "sourceId")}");
                break;
            case "GameActionFightSummonMessage":
                KeepEvent($"summon by {L(fields, "sourceId")}");
                break;
            case "GameFightNewWaveMessage":
                KeepEvent($"wave {L(fields, "id")}");
                break;
            case "GameFightEndMessage":
                WriteRecord(fields);
                _record.Clear();
                break;
        }
    }

    private int CellOf(long fighter) =>
        fighter == _me ? _myCell : _monsters.TryGetValue(fighter, out var at) ? at : _allies.TryGetValue(fighter, out var ally) ? ally : -1;

    private void WriteRecord(IReadOnlyDictionary<string, object?> fields)
    {
        var mine = (fields.GetValueOrDefault("results") as List<object?>)?.OfType<IReadOnlyDictionary<string, object?>>()
            .FirstOrDefault(r => r.TryGetValue("id", out var id) && ToLong(id) == _me);
        var won = mine is not null && ToLong(mine["outcome"]) == 2;
        // A won fight is kept too against a boss with its own mechanics (monster-rules.json "actions"): how the bot played it is only seen there
        // (21 Dec: Nileza in the arena, the character went onto the boss and hurt itself, every fight won, nothing written).
        var mechanics = _ruleOf.Values.Any(r => r.Actions is not null);
        if ((won && !mechanics) || _record.Count == 0)
        {
            return;
        }

        try
        {
            var path = SidePath("fight-records.jsonl");
            if (File.Exists(path) && new FileInfo(path).Length > RecordFileBytes)
            {
                File.Move(path, path + ".old", true);
            }

            var line = JsonSerializer.Serialize(new
            {
                at = DateTime.Now.ToString("s", CultureInfo.InvariantCulture),
                me = _me,
                map = _mapId,
                boss = _boss,
                rounds = _round,
                won,
                died = _diedThisFight,
                why = _leftWhy.Length > 0 ? _leftWhy : null,
                kinds = _kindOf.Where(k => k.Key < 0).ToDictionary(k => k.Key.ToString(CultureInfo.InvariantCulture), k => k.Value),
                names = NamesOf(_kindOf.Where(k => k.Key < 0).Select(k => k.Value)),
                dropped = _recordDropped,
                events = _record,
            });
            File.AppendAllText(path, line + Environment.NewLine);
            log($"RECORD {(won ? "won fight (boss mechanics)" : "lost fight")} written ({_record.Count} events) to {Path.GetFileName(path)}");

            // Also sent to the site (admins only), with the end of the character's journal: what the bot decided, turn by turn.
            CloudLink.QueueFight(slot.Name, ServerProfile.Current.Name, line, slot.LastLines(300));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log($"fight record not written: {e.Message}");
        }
    }
}
