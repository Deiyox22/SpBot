using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// "raiseAp": { "spend": 14, "open": 2 } — a boss opened by its own spell, which costs more AP than it has (Silf le Rasboul Majeur, 200 %
/// resistances, 8 AP; Hololole costs 14). Rasage gives him 2 AP for 4 turns each time someone tries to take AP from him: three such casts in
/// a row and he plays Hololole. For the two turns after it, each hit takes 50 % off his resistance in its element, even a hit that does no
/// damage, and adds 50 % to the three others: everything goes into one element. Seen in the fight the player won on 24 December: Flèche
/// Ralentissante at each turn, 14 AP spent at rounds 4 and 9, then five fire hits: 0, 0, 0, 3437, 6530.
/// </summary>
internal sealed partial class FightBot
{
    private const long ResistDropPerHit = 50;
    private static HashSet<int>? _apRemoval;

    /// <summary>The round each boss last paid for the spell that opens it.</summary>
    private readonly Dictionary<long, int> _bossOpened = [];

    private static HashSet<int> ApRemoval()
    {
        if (_apRemoval is null)
        {
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-ap-removal.json")));
                _apRemoval = [.. document.RootElement.GetProperty("spells").EnumerateArray().Select(s => s.GetInt32())];
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException)
            {
                _apRemoval = [];
            }
        }

        return _apRemoval;
    }

    private static JsonElement? RaiseApOf(JsonElement? actions) =>
        actions is { } a && a.TryGetProperty("raiseAp", out var raise) && raise.ValueKind == JsonValueKind.Object ? raise : null;

    private void TrackRaiseAp(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name is "GameFightStartingMessage" or "GameFightEndMessage")
        {
            _bossOpened.Clear();
        }
        else if (name == "GameActionFightPointsVariationMessage" && ToLong(fields["sourceId"]) is < 0 and var boss && ToLong(fields["targetId"]) == boss
            && RaiseApOf(ActionsOf(_ruleOf.GetValueOrDefault(boss))) is { } raise && -ToLong(fields["delta"]) >= Long(raise, "spend"))
        {
            _bossOpened[boss] = _round;

            // Progress for the whole team, those who have no spell for it included: nobody gives the fight up.
            _lastBossAction = _round;
            log($"BOSS {NameOf(boss)} spent {-ToLong(fields["delta"])} AP: it can be opened for the next turns");
        }
    }

    private async Task RaiseApAsync(long boss, string name, JsonElement actions)
    {
        if (RaiseApOf(actions) is not { } raise)
        {
            return;
        }

        var since = _bossOpened.TryGetValue(boss, out var at) ? _round - at : int.MaxValue;
        if (since > 0 && since <= Long(raise, "open"))
        {
            await OpenInOneElementAsync(boss, name);
            return;
        }

        if (_round < 2)
        {
            // His Rasage is cast at his first turn: before it, he gains nothing.
            return;
        }

        for (var cast = 1; cast <= 8 && _inFight && _monsters.ContainsKey(boss); cast++)
        {
            var levels = _spells.Keys.Where(ApRemoval().Contains).Select(LevelOf).OfType<SpellLevel>().ToHashSet();
            if (levels.Count == 0 || !await GoAndCastAsync($"{name} raise AP {cast}", origin =>
                _monsters.TryGetValue(boss, out var cell) && DamageSpell(origin, cell, levels.Contains) is { } found ? (found.Spell, cell) : null))
            {
                return;
            }

            Tell($"Donne des PA au {name}", $"Il lui en faut {Long(raise, "spend")} pour devenir vulnérable");
        }
    }

    /// <summary>Hits the boss in the element that can be brought the lowest, until it takes full damage; the usual turn does the rest.</summary>
    private async Task OpenInOneElementAsync(long boss, string name)
    {
        for (var hit = 1; hit <= 12 && _inFight && _monsters.ContainsKey(boss) && _ruleOf.TryGetValue(boss, out var rule); hit++)
        {
            var done = false;
            foreach (var element in new[] { 1, 2, 3, 4 }.OrderByDescending(e => (HitsLeft(e) * ResistDropPerHit) - ResistNow(boss, rule, ResistIndex(e))).ToList())
            {
                if (ResistNow(boss, rule, ResistIndex(element)) <= 0)
                {
                    return;
                }

                HashSet<int> only = [element];
                if (await GoAndCastAsync($"{name} open {element} hit {hit}", origin =>
                    _monsters.TryGetValue(boss, out var cell) && DamageSpell(origin, cell, level => ElementsFit(level, only)) is { } found ? (found.Spell, cell) : null))
                {
                    Tell($"Ouvre le {name}", "Frappe toujours dans le même élément");
                    done = true;
                    break;
                }
            }

            if (!done)
            {
                return;
            }
        }
    }

    /// <summary>How many hits in one element the AP left allow this turn, on one target.</summary>
    private int HitsLeft(int element)
    {
        HashSet<int> only = [element];
        var (ap, hits) = (_apLeft, 0);
        foreach (var (spell, level) in _spells.Keys.Select(s => (Spell: s, Level: LevelOf(s))).Where(s => s.Level is not null && s.Level.Effects.Any(e => e.Element >= 0) && ElementsFit(s.Level, only))
            .OrderBy(s => ApCost(s.Spell, s.Level!)))
        {
            if (_cooldownUntil.GetValueOrDefault(spell) > _round || slot.SpellRules.GetValueOrDefault(spell) is { Enabled: false })
            {
                continue;
            }

            var cost = Math.Max(1, ApCost(spell, level!));
            var most = new[] { level!.MaxPerTurn, level.MaxPerTarget, level.Interval > 0 ? 1 : 0 }.Where(n => n > 0).DefaultIfEmpty(99).Min() - _castCount.GetValueOrDefault(spell);
            var casts = (int)Math.Clamp(ap / cost, 0, Math.Max(0, most));
            (ap, hits) = (ap - (casts * cost), hits + casts);
        }

        return hits;
    }
}
