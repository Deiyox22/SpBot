namespace A2B.Relay;

/// <summary>
/// What the character's spells really cost and allow, and the AP and MP it really has left. The server lists what the gear changes on each
/// spell (spellModifications): Flèche explosive at 3 AP and 3 casts a turn for one character is 4 AP and 1 cast for another.
/// </summary>
internal sealed partial class FightBot
{
    // The modification types of the game that change when a spell can be cast.
    private const int ModBoostable = 1;
    private const int ModApCost = 5;
    private const int ModInterval = 6;
    private const int ModNoLine = 9;
    private const int ModNoSight = 10;
    private const int ModPerTurn = 11;
    private const int ModPerTarget = 12;
    private const int ModRange = 13;

    // Alea's own type: one more cell of area (seen as +1 on a spell boosted by its gear; not in the client's list of types).
    private const int ModArea = 60;

    /// <summary>Area the bot found by being hit by its own spell, beyond what the data and the modifications say: never forgotten in a session.</summary>
    private readonly Dictionary<int, int> _areaLearned = [];

    /// <summary>Spells whose area hit the caster although the data says it only hits enemies.</summary>
    private readonly HashSet<int> _hitsSelf = [];

    private const int ApStat = 1;
    private const int MpStat = 23;

    private Dictionary<(int Spell, int Type), int> _modifiers = [];
    private readonly Dictionary<int, SpellLevel?> _levels = [];

    // What the character starts its turn with, and what it has left, by characteristic.
    private readonly Dictionary<int, long> _turnTotal = [];
    private readonly Dictionary<int, long> _left = [];
    private bool _totalIsNet = true;

    private long MpLeft => _left.TryGetValue(MpStat, out var mp) ? Math.Max(0, mp) : 3;

    /// <summary>The spell as this character casts it, gear included, or null when the bot does not know it.</summary>
    private SpellLevel? LevelOf(int spell)
    {
        if (_levels.TryGetValue(spell, out var known))
        {
            return known;
        }

        var level = book?.Find(spell, _spells.GetValueOrDefault(spell, 1));
        if (level is not null)
        {
            int Mod(int type) => _modifiers.GetValueOrDefault((spell, type));
            var interval = Math.Max(0, level.Interval - Mod(ModInterval));
            level = level with
            {
                Ap = Math.Max(0, level.Ap - Mod(ModApCost)),
                Range = level.Range + Mod(ModRange),
                Los = level.Los && Mod(ModNoSight) == 0,
                InLine = level.InLine && Mod(ModNoLine) == 0,
                InDiagonal = level.InDiagonal && Mod(ModNoLine) == 0,
                RangeBoostable = level.RangeBoostable || Mod(ModBoostable) != 0,
                Interval = interval,

                // A spell that must rest some turns is cast once, then rests.
                MaxPerTurn = level.MaxPerTurn > 0 ? level.MaxPerTurn + Mod(ModPerTurn) : interval > 0 ? 1 : 0,
                MaxPerTarget = level.MaxPerTarget > 0 ? level.MaxPerTarget + Mod(ModPerTarget) : 0,
            };

            // A wider area: a circle grows by the bonus (a single cell stays one).
            var wider = Mod(ModArea) + _areaLearned.GetValueOrDefault(spell);
            if (wider > 0)
            {
                level = level with { Effects = [.. level.Effects.Select(e => e.Radius > 0 ? e with { Zone = $"C{e.Radius + wider}" } : e)] };
            }
        }

        return _levels[spell] = level;
    }

    private static int ModifierValue(IReadOnlyDictionary<string, object?> value) =>
        new[] { "base", "additional", "objectsAndMountBonus", "alignGiftBonus", "contextModif" }.Sum(part => unchecked((int)ToLong(value[part])));

    /// <summary>Takes the list of what the gear changes on the spells.</summary>
    private void ReadModifiers(object? stats)
    {
        if (stats is not IReadOnlyDictionary<string, object?> all || !all.TryGetValue("spellModifications", out var raw) || raw is not List<object?> list)
        {
            return;
        }

        var read = new Dictionary<(int Spell, int Type), int>();
        foreach (var item in list.OfType<IReadOnlyDictionary<string, object?>>())
        {
            if (item["value"] is IReadOnlyDictionary<string, object?> value)
            {
                read[((int)ToLong(item["spellId"]), (int)ToLong(item["modificationType"]))] = ModifierValue(value);
            }
        }

        if (read.Count != _modifiers.Count || read.Any(m => !_modifiers.TryGetValue(m.Key, out var old) || old != m.Value))
        {
            _modifiers = read;
            SpellsChanged();
        }
    }

    /// <summary>One modification changed during the fight.</summary>
    private void ReadModifier(IReadOnlyDictionary<string, object?> item)
    {
        var key = ((int)ToLong(item["spellId"]), (int)ToLong(item["modificationType"]));
        if (item["value"] is IReadOnlyDictionary<string, object?> value && _modifiers.GetValueOrDefault(key) != ModifierValue(value))
        {
            _modifiers[key] = ModifierValue(value);
            SpellsChanged();
        }
    }

    /// <summary>The spells or the gear changed: works the levels out again and lists them for the interface.</summary>
    private void SpellsChanged()
    {
        _levels.Clear();
        _damageMemo.Clear();
        if (_modifiers.Count > 0)
        {
            // The server's own figures replace the costs learned by watching.
            slot.LearnedAp.Clear();
        }

        var known = _spells.Where(s => s.Key != CaptureSpell).Select(s => (Id: s.Key, Grade: s.Value, Level: LevelOf(s.Key))).Where(s => s.Level is not null).ToList();
        // The boosts too (19 Dec: Roue de la Fortune was cast with no way to switch it off: only the attacks were listed).
        var boosts = _spells.Where(s => s.Key != CaptureSpell && known.All(k => k.Id != s.Key)).Select(s => (Id: s.Key, Grade: s.Value, Own: OwnSpellOf(s.Key, s.Value)))
            .Where(s => s.Own is { IsBoost: true }).ToList();
        slot.KnownSpells = [.. known.Select(s => new BotHub.SpellInfo(s.Id, BotHub.SpellName(s.Id), s.Grade, s.Level!.Ap, s.Level.MinRange, s.Level.Range, s.Level.MaxPerTurn, s.Level.InLine, s.Level.Los)),
            .. boosts.Select(s => new BotHub.SpellInfo(s.Id, BotHub.SpellName(s.Id), s.Grade, s.Own!.Ap, s.Own.MinRange, s.Own.Range, s.Own.PerTurn, s.Own.InLine, s.Own.Los))];
        try
        {
            File.WriteAllLines(SidePath("spells.txt"), known.Select(s => $"{s.Id} {BotHub.SpellName(s.Id)} g{s.Grade} AP{s.Level!.Ap} range {s.Level.MinRange}-{s.Level.Range}{(s.Level.RangeBoostable ? "+" : string.Empty)} {(s.Level.MaxPerTurn > 0 ? s.Level.MaxPerTurn + "/turn" : "unlimited")}{(s.Level.MaxPerTarget > 0 ? $" {s.Level.MaxPerTarget}/target" : string.Empty)}{(s.Level.Interval > 0 ? $" every {s.Level.Interval} turns" : string.Empty)}{(s.Level.InLine ? " line" : string.Empty)}{(s.Level.Los ? string.Empty : " no-los")}"));
        }
        catch (IOException)
        {
        }

        if (LevelOf(ExplosiveSpell) is { } arrow && _spells.ContainsKey(ExplosiveSpell) && _modifiers.Count > 0)
        {
            // Said again only when it changes (2,500 identical lines in one session).
            var line = $"spells with the gear: {known.Count} usable; {BotHub.SpellName(ExplosiveSpell)} costs {arrow.Ap} AP, {arrow.MaxPerTurn} a turn";
            if (line != _gearSpellsLine)
            {
                _gearSpellsLine = line;
                log(line);
            }
        }
    }

    /// <summary>
    /// Works out the AP or MP left. The server sends a total and what was used, and the total may already be net of it: taking the used points
    /// off again made 13 AP last two casts. The total at the start of the turn tells which it is.
    /// </summary>
    private void TrackPoints(int stat, (long Total, long Used) points)
    {
        if (points.Used == 0)
        {
            _turnTotal[stat] = points.Total;
        }
        else if (_turnTotal.TryGetValue(stat, out var start))
        {
            if (points.Total == start)
            {
                _totalIsNet = false;
            }
            else if (points.Total + points.Used == start)
            {
                _totalIsNet = true;
            }
        }

        _left[stat] = _totalIsNet ? points.Total : points.Total - points.Used;
        if (stat == ApStat)
        {
            _apLeft = _left[stat];
        }
    }

    // Casts on one monster are counted beside the casts of the spell, under a negative key.
    private string _gearSpellsLine = string.Empty;

    private static int TargetKey(int spell, long monster) => -((spell * 64) + (int)(-monster & 63));

    private long TargetAt(int cell) => _monsters.Where(m => m.Value == cell).Select(m => m.Key).FirstOrDefault();

    private void CountCast(Dictionary<int, int> counts, CastPlan plan)
    {
        counts[plan.Spell] = counts.GetValueOrDefault(plan.Spell) + 1;
        if (plan.Target != 0)
        {
            var key = TargetKey(plan.Spell, plan.Target);
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }
    }

    /// <summary>The cast landed: counts it and starts the spell's rest.</summary>
    private void NoteCast(CastPlan plan, SpellLevel level)
    {
        CountCast(_castCount, plan);
        var rest = Math.Max(level.Interval, level.GlobalCooldown);
        if (rest > 0)
        {
            _cooldownUntil[plan.Spell] = _round + rest;
        }
    }
}

internal sealed partial class FightBot
{
    /// <summary>The bot's last spell: which, on what cell, from where.</summary>
    private (int Spell, int Cell, int From) _lastCast = (0, -1, -1);

    /// <summary>
    /// The bot's own spell hurt it: its area is bigger than the bot thought (gear, a card of the hand, a bonus the bot cannot read). Learn it, so
    /// the next casts keep the caster out of it.
    /// </summary>
    private void LearnSelfHit()
    {
        var (spell, cell, from) = _lastCast;
        if (spell == 0 || cell < 0 || from < 0 || LevelOf(spell) is not { } level)
        {
            return;
        }

        var reach = Distance(cell, from);
        var radius = level.Effects.Count > 0 ? level.Effects.Max(e => e.Radius) : 0;
        var changed = _hitsSelf.Add(spell);
        if (reach > radius && radius > 0)
        {
            _areaLearned[spell] = _areaLearned.GetValueOrDefault(spell) + (reach - radius);
            changed = true;
        }

        if (changed)
        {
            log($"{BotHub.SpellName(spell)} hit its caster at {reach} cell(s): its area is now taken as {Math.Max(radius, reach)}, and kept away from the caster");
            _levels.Clear();
            _damageMemo.Clear();
        }
    }
}
