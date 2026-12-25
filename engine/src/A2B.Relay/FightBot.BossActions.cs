using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// What the character does at the start of its turn, before its usual turn, to take a boss' protection off (data/monster-rules.json,
/// "actions" of the boss' rule; data/boss-guides.json says why). Elements are those of the spell effects: 0 neutral, 1 earth, 2 fire,
/// 3 water, 4 air.
///   "spare": [kinds]          never hit these monsters while the boss lives (Moon's totems: killing them does not help);
///   "avoidNear": [kinds]      never end the turn beside these monsters (Dathura's Bourgeons);
///   "whenMyState" (in a touch), "onlyIfMyState": N, "zombieRange", "castNear", "standWithin": see the methods below;
///   "noPush": true            never push or pull the boss (Glourséleste brings its dead back);
///   "touch": [ { "whenState": N, "unlessState": N, "onMarks": [spells], "elements": [...], "melee": true } ]
///                             hit the boss once with a fitting spell, even when it takes no damage: to take a state off
///                             (Glourséleste: a hit in melee) or to give it the state its glyph needs (Kimbo: Air/Feu on a "pair" glyph);
///   "pull": [ { "kind": K, "elements": [...], "markSpell": S, "markLevel": L, "doneState": N, "cells": [...] } ]
///                             bring monster K into the cells of glyph S (level L): it comes towards who hits it with one of the elements,
///                             along the line between them (Moon's totems); done once it has state N (Indéplaçable);
///   "summonNear": true        summon beside the boss (Kolosso: only a summon's hit takes its invulnerability off for a turn);
///   "summonMany": true        keep summoning (Comte Razof: every summon on the field lowers its resistances);
///   "pushSelfInto": true      throws the character itself against the boss (Obsidiantre, FightBot.SelfPush.cs);
///   "feed": { "need": N }      gives it the character's summons to eat until it blows up (Poupée Affamée, FightBot.Feed.cs);
///   "raiseAp": { "spend": N, "open": T }  give the boss AP until it casts what opens it (Silf le Rasboul Majeur, FightBot.RaiseAp.cs);
///   "healNear": true          heal a fighter of the team standing beside the boss (Mansot Royal);
///   "mirrorSwap": "state:N"   while the boss has state N ("even", "odd", "any": by round), stand halfway between the boss and an ally and hit the boss: it is sent
///                             to the symmetric cell, the ally's, and swaps with it (Comte Harebourg).
/// The spells that are not damage spells (summons, heals) come from data/alea-utility-spells.json (tools/GearData/utility_spells.py).
/// </summary>
internal sealed partial class FightBot
{
    private sealed record UtilitySpell(int Ap, int MinRange, int Range, bool Los, bool InLine, bool InDiagonal, bool Boostable, bool FreeCell, string[] Kinds, bool Static, int Push = 0);

    private static Dictionary<int, Dictionary<int, UtilitySpell>>? _utility;

    /// <summary>The marks (glyphs, traps) the enemies put on the ground, by mark id.</summary>
    private readonly Dictionary<int, (int Spell, int Level, HashSet<int> Cells)> _enemyMarks = [];

    /// <summary>Who put each of them.</summary>
    private readonly Dictionary<int, long> _markOwner = [];

    /// <summary>Who put a mark of which spell in this fight, even gone since.</summary>
    private readonly HashSet<(long Who, long Spell)> _marked = [];

    /// <summary>The boss actions tried this turn (so a refused one is not tried again).</summary>
    private readonly HashSet<string> _actionsTried = [];

    /// <summary>The last round a boss action landed: while they land, the fight is not hopeless.</summary>
    private int _lastBossAction = -100;

    private void TrackBossActions(string name, IReadOnlyDictionary<string, object?> fields)
    {
        TrackRaiseAp(name, fields);
        switch (name)
        {
            case "GameActionFightMarkCellsMessage" when fields.GetValueOrDefault("mark") is IReadOnlyDictionary<string, object?> mark
                && ToLong(mark.GetValueOrDefault("markAuthorId") ?? 0L) < 0 && mark.GetValueOrDefault("cells") is List<object?> cells:
                var covered = new HashSet<int>();
                foreach (var cell in cells.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    var center = (int)ToLong(cell["cellId"]);
                    var size = (int)ToLong(cell.GetValueOrDefault("zoneSize") ?? 0L);
                    for (var c = 0; c < 560; c++)
                    {
                        if (Distance(center, c) <= size)
                        {
                            covered.Add(c);
                        }
                    }
                }

                _markOwner[(int)ToLong(mark["markId"])] = ToLong(mark["markAuthorId"]);
                _marked.Add((ToLong(mark["markAuthorId"]), ToLong(mark.GetValueOrDefault("markSpellId") ?? 0L)));
                _enemyMarks[(int)ToLong(mark["markId"])] = ((int)ToLong(mark.GetValueOrDefault("markSpellId") ?? 0L), (int)ToLong(mark.GetValueOrDefault("markSpellLevel") ?? 0L), covered);
                break;
            case "GameActionFightUnmarkCellsMessage":
                _enemyMarks.Remove((int)ToLong(fields["markId"]));
                break;
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _enemyMarks.Clear();
                _markOwner.Clear();
                _marked.Clear();
                _lifted.Clear();
                _lastBossAction = -100;
                _summonedWith.Clear();
                break;
        }
    }

    private static JsonElement? ActionsOf(MonsterRule? rule) => rule?.Actions;

    private static IEnumerable<long> Longs(JsonElement element, string name) =>
        element.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Number).Select(x => x.GetInt64()) : [];

    private static long Long(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;

    private static bool Flag(JsonElement element, string name) =>
        element.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>Whether <paramref name="monster"/> is to be left alone while a boss of the fight lives ("spare").</summary>
    private bool Spared(long monster)
    {
        if (KeptForFilling(monster) || KeptAsBody(monster) || GaveItsMark(monster) || DiesOnGround(monster))
        {
            return true;
        }

        if (!_kindOf.TryGetValue(monster, out var kind))
        {
            return false;
        }

        foreach (var other in _monsters.Keys)
        {
            if (other != monster && ActionsOf(_ruleOf.GetValueOrDefault(other)) is { } actions && Longs(actions, "spare").Contains(kind))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Whether the planner must not use <paramref name="level"/> from <paramref name="origin"/> on <paramref name="monster"/>: spared, never pushed,
    /// wrong element, or protected at that distance while one of its states is on ("rangeOnlyWhen", "meleeOnlyWhen").
    /// </summary>
    private bool BossSkips(long monster, SpellLevel level, int origin, int monsterCell)
    {
        if (Spared(monster) || StackingOn(monster) || TurnsAgainstUs(monster, level) || (ResistBlocks(monster, level) && !(_tryAnyway && IsLearnt(_ruleOf.GetValueOrDefault(monster)))) || ZombieTooClose(monster) || DiesElsewhere(monster))
        {
            return true;
        }

        if (ActionsOf(_ruleOf.GetValueOrDefault(monster)) is not { } actions)
        {
            return false;
        }

        // Only the character with that state may hit the boss (Corbeau Noir: anyone else hitting it loses the fight).
        if (Long(actions, "onlyIfMyState") is var allowed and > 0 && !HasState(_me, allowed))
        {
            return true;
        }

        // "notBeside": [elements] — a hit in those elements kills whoever of the team stands beside the boss (Rat Noir: earth and neutral, Kackitu 1006).
        if (Longs(actions, "notBeside").Select(e => (int)e).ToHashSet() is { Count: > 0 } deadly && level.Effects.Any(e => e.Element >= 0 && deadly.Contains(e.Element == 5 ? BestElement() : e.Element))
            && (Distance(origin, monsterCell) <= 1 || _allies.Any(a => a.Key > 0 && Distance(a.Value, monsterCell) <= 1)))
        {
            return true;
        }

        // "maxCastsPerTurn": N — at most N spells on it per turn (Larve de Koutoulou: a second direct hit in one turn swaps it twice and
        // makes it invulnerable for a turn).
        if (Long(actions, "maxCastsPerTurn") is var most and > 0
            && _castCount.Where(c => c.Key < 0 && ((-c.Key) & 63) == (int)(-monster & 63)).Sum(c => c.Value) >= most)
        {
            return true;
        }

        // "reflectsAround": N — a hit from afar comes back on everyone within N cells of where the boss lands, the attacker's cell (Nileza).
        if (Long(actions, "reflectsAround") is var around and > 0
            && (Distance(origin, monsterCell) <= around || _allies.Any(a => a.Key > 0 && Distance(origin, a.Value) <= around)))
        {
            return true;
        }

        var melee = Distance(origin, monsterCell) <= 1;
        return (level.Pushes && Flag(actions, "noPush"))
            || (melee && Longs(actions, "rangeOnlyWhen").Any(s => HasState(monster, s)))
            || (!melee && Longs(actions, "meleeOnlyWhen").Any(s => HasState(monster, s)));
    }

    /// <summary>
    /// "zombieRange": { "state": 74, "min": 5, "max": 10 } — a monster with that state is only finished while the boss stands that far from it
    /// (Sylargh: a Zombi dying 5 to 10 cells from it takes its invulnerability off, data: Zombidule zone C10,5).
    /// </summary>
    private bool ZombieTooClose(long monster)
    {
        if (!_monsters.TryGetValue(monster, out var at))
        {
            return false;
        }

        foreach (var (boss, bossCell) in _monsters)
        {
            if (boss == monster || ActionsOf(_ruleOf.GetValueOrDefault(boss)) is not { } actions
                || !actions.TryGetProperty("zombieRange", out var zone) || zone.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (HasState(monster, Long(zone, "state")))
            {
                var d = Distance(at, bossCell);
                return d < Long(zone, "min") || d > Long(zone, "max");
            }
        }

        return false;
    }

    /// <summary>A boss whose mechanic the bot cannot play ("manual" in monster-rules.json): the bot stops after this fight and says why.</summary>
    private string _unmanagedBoss = string.Empty;

    /// <summary>In a Songe, such a boss is not worth a stop: the bot leaves the fight at its first turn and the room is drawn again.</summary>
    private string _quitUnmanaged = string.Empty;

    private void NoteUnmanagedBoss(MonsterRule rule)
    {
        if (rule.Manual is null)
        {
            return;
        }

        if (_mode == "dreams" && _dream.Active && !IsCompanion)
        {
            if (_quitUnmanaged.Length == 0)
            {
                _quitUnmanaged = rule.Name;
                log($"BOSS {rule.Name}: not handled by the bot, in a Songe it leaves the fight at its first turn");
            }

            return;
        }

        if (_mode == "table")
        {
            // Other dungeons wait: it is tried, then left aside (FightBot.BossLost.cs).
            log($"BOSS {rule.Name}: not handled by the bot, tried {BossTries} times at most");
            return;
        }

        if (rule.Manual is { } why && _unmanagedBoss.Length == 0)
        {
            _unmanagedBoss = $"{rule.Name} n'est pas géré par le bot ({why}) : à faire toi-même.";
            log($"BOSS {rule.Name}: not handled by the bot, it stops after this fight");
        }
    }

    private bool HasState(long fighter, long state) => StatesOn.Any(s => s.Target == fighter && s.State == state);

    private Dictionary<int, Dictionary<int, UtilitySpell>> Utility()
    {
        if (_utility is null)
        {
            var all = new Dictionary<int, Dictionary<int, UtilitySpell>>();
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-utility-spells.json");
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var spell in document.RootElement.EnumerateObject())
                    {
                        var grades = new Dictionary<int, UtilitySpell>();
                        foreach (var grade in spell.Value.EnumerateObject())
                        {
                            var g = grade.Value;
                            bool B(string n) => g.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
                            int I(string n) => g.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
                            grades[int.Parse(grade.Name, System.Globalization.CultureInfo.InvariantCulture)] = new UtilitySpell(
                                I("ap"), I("minRange"), I("range"), B("los"), B("inLine"), B("inDiagonal"), B("boostable"), B("freeCell"),
                                g.GetProperty("kinds").EnumerateArray().Select(k => k.GetString() ?? string.Empty).ToArray(), B("static"), I("push"));
                        }

                        all[int.Parse(spell.Name, System.Globalization.CultureInfo.InvariantCulture)] = grades;
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                log($"utility spells not read: {e.Message}");
            }

            _utility = all;
        }

        return _utility;
    }

    /// <summary>The character's known spells of a kind ("summon", "heal"...), as it casts them.</summary>
    private IEnumerable<(int Spell, UtilitySpell Level)> MySpellsOfKind(string kind, Func<UtilitySpell, bool>? extra = null)
    {
        foreach (var (spell, grade) in _spells)
        {
            if (!Utility().TryGetValue(spell, out var grades) || grades.Count == 0)
            {
                continue;
            }

            var level = grades.GetValueOrDefault(grade) ?? grades[grades.Keys.Where(g => g <= grade).DefaultIfEmpty(grades.Keys.Min()).Max()];
            if (!level.Kinds.Contains(kind) || (extra is not null && !extra(level)) || slot.SpellRules.GetValueOrDefault(spell) is { Enabled: false })
            {
                continue;
            }

            if (slot.EffectiveAp(spell, level.Ap) > _apLeft || _cooldownUntil.GetValueOrDefault(spell) > _round || _stateRefused.Contains(spell))
            {
                continue;
            }

            yield return (spell, level);
        }
    }

    private bool FreeCell(int cell, bool[]? floor) =>
        cell is >= 0 and < 560 && (floor is null || floor[cell]) && !_monsters.ContainsValue(cell) && !_allies.ContainsValue(cell) && cell != _myCell;

    /// <summary>Whether a spell with these limits can be cast from <paramref name="origin"/> on <paramref name="cell"/>.</summary>
    private bool CanCast(int origin, int cell, int minRange, int range, bool boostable, bool los, bool inLine, bool inDiagonal)
    {
        var distance = Distance(origin, cell);
        var max = range + (boostable ? Math.Max(0, (int)Stat(19) - _rangePenalty) : 0);
        if (distance < minRange || distance > max)
        {
            return false;
        }

        if (inLine || inDiagonal)
        {
            var (ox, oy) = MapPoint(origin);
            var (tx, ty) = MapPoint(cell);
            if (!((inLine && (ox == tx || oy == ty)) || (inDiagonal && Math.Abs(ox - tx) == Math.Abs(oy - ty))))
            {
                return false;
            }
        }

        return !los || origin == cell || ClearShot(origin, cell);
    }

    /// <summary>The cheapest damage spell the character can cast from <paramref name="origin"/> on <paramref name="cell"/> that <paramref name="fits"/>.</summary>
    private (int Spell, SpellLevel Level)? DamageSpell(int origin, int cell, Func<SpellLevel, bool> fits)
    {
        (int, SpellLevel)? best = null;
        foreach (var spell in _spells.Keys)
        {
            var level = LevelOf(spell);
            if (level is null || spell == CaptureSpell || ApCost(spell, level) > _apLeft || !level.Effects.Any(e => e.Element >= 0) || !fits(level))
            {
                continue;
            }

            var rule = slot.SpellRules.GetValueOrDefault(spell);
            var limit = rule is { MaxPerTurn: > 0 } ? rule.MaxPerTurn : level.MaxPerTurn;
            if (rule is { Enabled: false } || (limit > 0 && _castCount.GetValueOrDefault(spell) >= limit) || _cooldownUntil.GetValueOrDefault(spell) > _round
                || _stateRefused.Contains(spell) || _badShots.Contains((spell, origin, cell)))
            {
                continue;
            }

            var target = TargetAt(cell);
            if (target != 0 && (level.NeedsFreeCell || (level.MaxPerTarget > 0 && _castCount.GetValueOrDefault(TargetKey(spell, target)) >= level.MaxPerTarget)))
            {
                continue;
            }

            if (!CanCast(origin, cell, level.MinRange, level.Range, level.RangeBoostable, level.Los, level.InLine, level.InDiagonal))
            {
                continue;
            }

            if (best is null || ApCost(spell, level) < ApCost(best.Value.Item1, best.Value.Item2))
            {
                best = (spell, level);
            }
        }

        return best;
    }

    /// <summary>Whether all a spell's damage is in these elements. Element 5 is the caster's best one.</summary>
    private bool ElementsFit(SpellLevel level, HashSet<int>? elements) =>
        elements is null || level.Effects.Where(e => e.Element >= 0).All(e => elements.Contains(e.Element == 5 ? BestElement() : e.Element));

    /// <summary>
    /// Walks to the nearest cell from which <paramref name="plan"/> finds a cast (glyph cells last), then casts it. True when it landed.
    /// </summary>
    private async Task<bool> GoAndCastAsync(string what, Func<int, (int Spell, int Cell)?> plan)
    {
        if (!_actionsTried.Add(what))
        {
            return false;
        }

        var (depth, previous) = Reach(_myCell, MpLeft);
        var standing = depth.Keys.OrderBy(c => _hazards.Contains(c) ? 1 : 0).ThenBy(c => depth[c]).FirstOrDefault(c => plan(c) is not null, -1);
        if (standing < 0)
        {
            // Out of reach on foot: a teleport may bring it there (FightBot.Leaps.cs), and the rest is walked.
            if (!await LeapForAsync(what, plan))
            {
                return false;
            }

            (depth, previous) = Reach(_myCell, MpLeft);
            standing = depth.Keys.OrderBy(c => _hazards.Contains(c) ? 1 : 0).ThenBy(c => depth[c]).FirstOrDefault(c => plan(c) is not null, -1);
            if (standing < 0)
            {
                return false;
            }
        }

        if (standing != _myCell)
        {
            var path = new List<int>();
            for (var c = standing; c != _myCell && previous.ContainsKey(c); c = previous[c])
            {
                path.Add(c);
            }

            path.Reverse();
            if (path.Count == 0 || !await WalkAsync(path, (int)MpLeft) || _myCell != standing)
            {
                log($"BOSS {what}: could not walk to {standing}");
                return false;
            }
        }

        if (plan(_myCell) is not { } cast)
        {
            return false;
        }

        log($"BOSS {what}: cast {cast.Spell} at cell {cast.Cell} from {_myCell}");
        // Taken now: the spell may draw its target away from the cell.
        var target = TargetAt(cast.Cell);
        var accepted = await CastAsync(cast.Spell, cast.Cell);
        if (accepted)
        {
            _lastBossAction = _round;
            if (LevelOf(cast.Spell) is { } level)
            {
                NoteCast(new CastPlan(cast.Spell, cast.Cell, ApCost(cast.Spell, level), 0, [], target), level);
            }
        }
        else
        {
            _badShots.Add((cast.Spell, _myCell, cast.Cell));
        }

        return accepted;
    }

    /// <summary>At the start of the character's turn: the actions the bosses of the fight call for.</summary>
    private async Task PlayBossActionsAsync()
    {
        _actionsTried.Clear();
        _stay = false;
        MarkAvoidedNeighbours();
        foreach (var boss in _monsters.Keys.ToList())
        {
            if (!_monsters.ContainsKey(boss) || ActionsOf(_ruleOf.GetValueOrDefault(boss)) is not { } actions || _myCell < 0)
            {
                continue;
            }

            var name = _ruleOf[boss].Name;
            try
            {
                await StandOnMarkAsync(name, actions);
                await AlignAsync(boss, name, actions);
                await FillAsync(boss, name);
                await PhasesAsync(boss, name, actions);
                await PullAsync(boss, name, actions);
                await StackAsync(boss, name, actions);
                await TouchAsync(boss, name, actions);
                await RaiseApAsync(boss, name, actions);
                await FeedAsync(boss, name, actions);
                if (Flag(actions, "summonNear") || Flag(actions, "summonMany"))
                {
                    await SummonAsync(boss, name, near: Flag(actions, "summonNear"));
                }

                if (Flag(actions, "healNear"))
                {
                    await HealNearAsync(boss, name);
                }

                if (Flag(actions, "healBoss"))
                {
                    await HealBossAsync(boss, name);
                }

                if (actions.TryGetProperty("castNear", out var near) && near.ValueKind == JsonValueKind.Object)
                {
                    await CastNearAsync(boss, name, near);
                    if (FullyShielded(boss))
                    {
                        await ComeWithinAsync(boss, name, (int)Long(near, "range"));
                    }
                }

                if (WithinOf(actions) is var within and > 0)
                {
                    await StandWithinAsync(boss, name, (int)within);
                }

                if (Flag(actions, "pushSelfInto"))
                {
                    await PushSelfIntoAsync(boss, name);
                }

                if (Flag(actions, "pushAllyInto") && (!Flag(actions, "pushSelfInto") || FullyShielded(boss)))
                {
                    await PushAllyIntoAsync(boss, name);
                }

                await ShoveAsync(boss, name);
                if (Flag(actions, "pushBoss"))
                {
                    await PushBossAsync(boss, name, actions);
                }

                if (actions.TryGetProperty("mirrorSwap", out var mirror) && mirror.ValueKind == JsonValueKind.String)
                {
                    await MirrorSwapAsync(boss, name, mirror.GetString() ?? "any");
                }
            }
            catch (Exception e) when (e is InvalidOperationException or KeyNotFoundException or FormatException)
            {
                log($"BOSS {name}: action failed: {e.Message}");
            }
        }

        await PlaceBossesAsync();
    }

    private const int AvoidNearKey = -7700;

    /// <summary>
    /// "avoidNear": [kinds] — the cells beside those monsters count as dangerous ("standWithin": those too far from the boss), so the bot does not end its turn there
    /// (Dathura becomes invulnerable while a character touches one of her Bourgeons).
    /// </summary>
    private void MarkAvoidedNeighbours()
    {
        var kinds = new HashSet<long>();
        foreach (var boss in _monsters.Keys)
        {
            if (ActionsOf(_ruleOf.GetValueOrDefault(boss)) is { } actions)
            {
                kinds.UnionWith(Longs(actions, "avoidNear"));
            }
        }

        var cells = new List<int>();
        foreach (var (monster, at) in _monsters)
        {
            if (kinds.Contains(_kindOf.GetValueOrDefault(monster)))
            {
                cells.AddRange(Enumerable.Range(0, 560).Where(c => Distance(c, at) == 1));
            }
        }

        // "standWithin": every cell farther than that from the boss counts as dangerous too, so the turn ends close to it.
        foreach (var (boss, bossCell) in _monsters)
        {
            if (ActionsOf(_ruleOf.GetValueOrDefault(boss)) is { } actions && WithinOf(actions) is var within and > 0)
            {
                cells.AddRange(Enumerable.Range(0, 560).Where(c => Distance(c, bossCell) > within));
            }
        }

        // "avoidAllies": a turn ended beside a character of the team kills that one (Nileza's Chifouchimie).
        if (_monsters.Keys.Any(b => ActionsOf(_ruleOf.GetValueOrDefault(b)) is { } a && Flag(a, "avoidAllies")))
        {
            foreach (var ally in _allies.Where(a => a.Key > 0 && a.Key != _me).Select(a => a.Value).ToList())
            {
                cells.AddRange(Enumerable.Range(0, 560).Where(c => Distance(c, ally) == 1));
            }
        }

        cells.AddRange(CheckeredCells());
        ClearHazard(AvoidNearKey);
        if (cells.Count > 0)
        {
            _hazardById[AvoidNearKey] = cells;
            _hazards.UnionWith(cells);
        }
    }

    /// <summary>"touch": one hit on the boss to change its state (melee for Glourséleste, the element its glyph needs for Kimbo).</summary>
    private async Task TouchAsync(long boss, string name, JsonElement actions)
    {
        if (!actions.TryGetProperty("touch", out var touches) || touches.ValueKind != JsonValueKind.Array || !_monsters.TryGetValue(boss, out var bossCell))
        {
            return;
        }

        // Among the entries tied to marks, the one whose mark is nearest the boss (the glyph it stands on, else the closest one).
        JsonElement? chosen = null;
        var nearest = int.MaxValue;
        foreach (var entry in touches.EnumerateArray())
        {
            if (Long(entry, "whenState") is var when and > 0 && !HasState(boss, when))
            {
                continue;
            }

            if (Long(entry, "unlessState") is var unless and > 0 && HasState(boss, unless))
            {
                continue;
            }

            if (Longs(entry, "unlessStates").Any(s => HasState(boss, s)))
            {
                continue;
            }

            // A state on the character itself (Hell Mina gives each character the element to hit her with: Rage Feu, Eau...).
            if (Long(entry, "whenMyState") is var mine and > 0 && !HasState(_me, mine))
            {
                continue;
            }

            var marks = Longs(entry, "onMarks").ToHashSet();
            var distance = 0;
            if (marks.Count > 0)
            {
                var cells = _enemyMarks.Values.Where(m => marks.Contains(m.Spell)).SelectMany(m => m.Cells).ToList();
                if (cells.Count == 0)
                {
                    continue;
                }

                distance = cells.Min(c => Distance(c, bossCell));
            }

            if (distance < nearest)
            {
                nearest = distance;
                chosen = entry;
            }
        }

        if (chosen is not { } touch)
        {
            return;
        }

        var elements = Longs(touch, "elements").Select(e => (int)e).ToHashSet();
        var melee = Flag(touch, "melee");
        var range = Flag(touch, "range");
        var noPush = Flag(actions, "noPush");
        await GoAndCastAsync($"{name} touch", origin =>
        {
            if (!_monsters.TryGetValue(boss, out var cell) || (melee && Distance(origin, cell) != 1) || (range && Distance(origin, cell) <= 1))
            {
                return null;
            }

            var found = DamageSpell(origin, cell, level => ElementsFit(level, elements.Count > 0 ? elements : null) && !(noPush && level.Pushes));
            return found is { } f ? (f.Spell, cell) : null;
        });
    }

    /// <summary>"pull": brings each monster of the entries onto its glyph by hitting it with its element from a cell in line with it.</summary>
    private async Task PullAsync(long boss, string name, JsonElement actions)
    {
        if (!actions.TryGetProperty("pull", out var pulls) || pulls.ValueKind != JsonValueKind.Array)
        {
            return;
        }

        var toAlign = new List<(long Totem, HashSet<int> Zone, HashSet<int> Elements)>();
        var opened = false;
        foreach (var entry in pulls.EnumerateArray())
        {
            var kind = Long(entry, "kind");
            var done = Long(entry, "doneState");
            var elements = Longs(entry, "elements").Select(e => (int)e).ToHashSet();
            HashSet<int> Zone()
            {
                var spells = Longs(entry, "markSpells").Append(Long(entry, "markSpell")).Where(x => x > 0).ToHashSet();
                var markLevel = (int)Long(entry, "markLevel");
                var marked = _enemyMarks.Values.Where(m => spells.Contains(m.Spell) && (markLevel == 0 || m.Level == markLevel)).SelectMany(m => m.Cells).ToHashSet();
                return marked.Count > 0 ? marked : Longs(entry, "cells").Select(c => (int)c).ToHashSet();
            }

            var zone = Zone();
            foreach (var totem in _monsters.Keys.Where(m => _kindOf.GetValueOrDefault(m) == kind).ToList())
            {
                if (zone.Count == 0 || !_monsters.TryGetValue(totem, out var at))
                {
                    continue;
                }

                if ((done > 0 && HasState(totem, done)) || zone.Contains(at))
                {
                    opened = true;
                    continue;
                }

                if (await PullOnAsync($"{name} pull {totem}", totem, zone, elements))
                {
                    opened |= _monsters.TryGetValue(totem, out var now) && zone.Contains(now);
                    continue;
                }

                toAlign.Add((totem, zone, elements));
            }
        }

        if (!opened && toAlign.Count > 0)
        {
            await LeadAsync(name, toAlign);
        }
    }

    /// <summary>
    /// No monster is in line with its glyph (22 Dec, Moon played again on the test client: that happens 1 turn out of 5): one is led there
    /// in several pulls, shared between the characters, by the way that needs the fewest. Without a useful pull, the character walks to
    /// where it can make one next turn.
    /// </summary>
    private async Task LeadAsync(string name, List<(long Totem, HashSet<int> Zone, HashSet<int> Elements)> totems)
    {
        for (var pull = 0; pull < MostPullsPerTurn && _inFight; pull++)
        {
            var ways = totems.Where(t => _monsters.ContainsKey(t.Totem)).Select(t => (t.Totem, t.Zone, t.Elements, Pulls: PullsToGlyph(t.Zone, _monsters[t.Totem])))
                .Select(t => (t.Totem, t.Zone, t.Elements, t.Pulls, Left: t.Pulls.GetValueOrDefault(_monsters[t.Totem], int.MaxValue))).Where(t => t.Left < int.MaxValue).OrderBy(t => t.Left).ToList();
            var led = false;
            foreach (var way in ways)
            {
                for (var goal = 0; goal < way.Left && !led; goal++)
                {
                    led = await GoAndCastAsync($"{name} lead {way.Totem} ({pull + 1}, {goal} more)", origin => Lead(origin, way.Totem, way.Pulls, goal, way.Elements));
                }

                if (led)
                {
                    DrainFightEvents();
                    if (_monsters.TryGetValue(way.Totem, out var now) && way.Zone.Contains(now))
                    {
                        return;
                    }

                    break;
                }
            }

            if (led)
            {
                continue;
            }

            // Not while something else can be fought.
            if (MpLeft > 0 && ways.Count > 0 && _monsters.Keys.All(m => !CanHurtNow(m)))
            {
                var (depth, previous) = Reach(_myCell, FarthestWalk);
                foreach (var way in ways)
                {
                    var spot = depth.Keys.OrderBy(c => depth[c]).FirstOrDefault(c => Lead(c, way.Totem, way.Pulls, way.Left - 1, way.Elements) is not null, -1);
                    if (spot < 0 || spot == _myCell)
                    {
                        continue;
                    }

                    var path = new List<int>();
                    for (var c = spot; c != _myCell && previous.ContainsKey(c); c = previous[c])
                    {
                        path.Add(c);
                    }

                    path.Reverse();
                    path = [.. path.Take((int)MpLeft)];
                    while (path.Count > 0 && _hazards.Contains(path[^1]))
                    {
                        path.RemoveAt(path.Count - 1);
                    }

                    if (path.Count > 0)
                    {
                        log($"BOSS {name}: walking to {path[^1]} to lead {way.Totem} from {spot}");
                        await WalkAsync(path, (int)MpLeft);
                    }

                    await LeapTowardsAsync($"{name} towards {way.Totem}", spot);
                    return;
                }
            }

            return;
        }
    }

    private const int MostPullsPerTurn = 5;
    private const int FarthestWalk = 24;
    private const int LongestPull = 12;

    /// <summary>The cast that, from <paramref name="origin"/>, brings a monster to at most <paramref name="goal"/> pulls from its glyph.</summary>
    private (int Spell, int Cell)? Lead(int origin, long totem, Dictionary<int, int> pulls, int goal, HashSet<int> elements) =>
        _monsters.TryGetValue(totem, out var from) && Landing(from, origin, WalkableNow()) is { } landing && landing != from && pulls.GetValueOrDefault(landing, int.MaxValue) <= goal
        && DamageSpell(origin, from, level => ElementsFit(level, elements.Count > 0 ? elements : null)) is { } found ? (found.Spell, from) : null;

    /// <summary>
    /// How many pulls bring a monster from each cell onto a glyph: one pull takes it along a free line to any cell with room for the
    /// character right behind. The glyph itself counts as free: whoever stands on it moves on.
    /// </summary>
    private Dictionary<int, int> PullsToGlyph(HashSet<int> zone, int at)
    {
        var floor = WalkableNow();
        bool Free(int cell) => cell >= 0 && (FreeCell(cell, floor) || cell == _myCell || cell == at || zone.Contains(cell));
        var pulls = zone.ToDictionary(c => c, _ => 0);
        var queue = new Queue<int>(zone);
        while (queue.Count > 0)
        {
            var stop = queue.Dequeue();
            var (x, y) = Pathfinder.Coords(stop);
            foreach (var (sx, sy) in new[] { (1, 1), (1, -1), (-1, 1), (-1, -1) })
            {
                if (!Free(Pathfinder.CellAt(x + sx, y + sy)))
                {
                    continue;
                }

                for (var step = 1; step <= LongestPull && Pathfinder.CellAt(x - (sx * step), y - (sy * step)) is >= 0 and var cell && Free(cell); step++)
                {
                    if (pulls.TryAdd(cell, pulls[stop] + 1))
                    {
                        queue.Enqueue(cell);
                    }
                }
            }
        }

        return pulls;
    }

    /// <summary>Hits a monster in its element from a cell towards which it stops on its glyph.</summary>
    private async Task<bool> PullOnAsync(string what, long totem, HashSet<int> zone, HashSet<int> elements)
    {
        var floor = WalkableNow();
        return await GoAndCastAsync(what, origin => _monsters.TryGetValue(totem, out var from) && Landing(from, origin, floor) is { } landing && zone.Contains(landing)
            && DamageSpell(origin, from, level => ElementsFit(level, elements.Count > 0 ? elements : null)) is { } found ? (found.Spell, from) : null);
    }

    /// <summary>Where a fighter at <paramref name="from"/> stops when drawn in a straight line towards <paramref name="towards"/>, or null if not in line.</summary>
    private int? Landing(int from, int towards, bool[]? floor)
    {
        var (fx, fy) = Pathfinder.Coords(from);
        var (tx, ty) = Pathfinder.Coords(towards);
        int dx = tx - fx, dy = ty - fy;
        if (dx == 0 || Math.Abs(dx) != Math.Abs(dy))
        {
            return null;
        }

        int sx = Math.Sign(dx), sy = Math.Sign(dy);
        var cell = from;
        var (x, y) = (fx, fy);
        while (true)
        {
            var next = Pathfinder.CellAt(x + sx, y + sy);
            if (next < 0 || next == towards || !(FreeCell(next, floor) || next == _myCell))
            {
                return cell;
            }

            (x, y, cell) = (x + sx, y + sy, next);
        }
    }

    private const int Lantern = 17295;

    /// <summary>The summoning spells already cast, and in which round.</summary>
    private readonly HashSet<(int Spell, int Round)> _summonedWith = [];

    /// <summary>"summonNear" / "summonMany": casts the character's summons, beside the boss or anywhere.</summary>
    private async Task SummonAsync(long boss, string name, bool near)
    {
        var floor = WalkableNow();
        foreach (var (spell, level) in MySpellsOfKind("summon", l => !l.Static).ToList())
        {
            // The lantern only works against the monsters of Grobe, which put that state on the characters (refused each turn against Kolosso, 24 Dec).
            if ((spell == Lantern && !HasState(_me, 2083)) || _summonedWith.Contains((spell, _round)))
            {
                continue;
            }

            if (await GoAndCastAsync($"{name} summon {spell}", origin =>
            {
                if (slot.EffectiveAp(spell, level.Ap) > _apLeft || !_monsters.TryGetValue(boss, out var bossCell))
                {
                    return null;
                }

                var cells = Enumerable.Range(0, 560).Where(c => FreeCell(c, floor) && c != origin && (!near || Distance(c, bossCell) == 1))
                    .OrderBy(c => near ? 0 : Distance(c, origin));
                foreach (var cell in cells)
                {
                    if (CanCast(origin, cell, level.MinRange, level.Range, level.Boostable, level.Los, level.InLine, level.InDiagonal))
                    {
                        return (spell, cell);
                    }
                }

                return null;
            }))
            {
                // Each rests several turns: the server says so when the next turn begins.
                _summonedWith.Add((spell, _round));
            }
        }
    }

    /// <summary>"healNear": heals a fighter of the team that stands beside the boss (the character itself, after walking there, if need be).</summary>
    private async Task HealNearAsync(long boss, string name)
    {
        foreach (var (spell, level) in MySpellsOfKind("heal").ToList())
        {
            var landed = await GoAndCastAsync($"{name} heal {spell}", origin =>
            {
                if (!_monsters.TryGetValue(boss, out var bossCell))
                {
                    return null;
                }

                foreach (var cell in _allies.Values.Append(origin).Where(c => Distance(c, bossCell) == 1))
                {
                    if (CanCast(origin, cell, level.MinRange, level.Range, level.Boostable, level.Los, level.InLine, level.InDiagonal))
                    {
                        return (spell, cell);
                    }
                }

                return null;
            });
            if (landed)
            {
                return;
            }
        }
    }

    /// <summary>
    /// "castNear": { "spell": S, "range": R, "ap": A, "castRange": C } — casts spell S on a cell at most R cells from the boss: on a free cell
    /// in reach, or on the character's own cell when the spell is cast on oneself (castRange 0). Shogun Tofugawa: the Lanterne des
    /// Spiritueurs (17295, cast on oneself: 17292 is only what it sets off) gives everything within 3 cells « Lueur d'Externam », which takes his invulnerability off for 2 turns.
    /// </summary>
    private async Task CastNearAsync(long boss, string name, JsonElement near)
    {
        // Open for two turns already: the same spell again would be wasted.
        if (!FullyShielded(boss))
        {
            return;
        }

        var spell = (int)Long(near, "spell");
        var range = (int)Long(near, "range");
        if (!_spells.TryGetValue(spell, out var grade))
        {
            if (_actionsTried.Add($"{name} no {spell}"))
            {
                log($"BOSS {name}: the character does not know spell {spell}: a character that has it must cast it");
            }

            return;
        }

        var level = Utility().TryGetValue(spell, out var grades) && grades.Count > 0
            ? grades.GetValueOrDefault(grade) ?? grades.Values.First()
            : new UtilitySpell((int)Long(near, "ap"), 0, (int)Long(near, "castRange"), false, false, false, false, false, [], false);
        // The lantern put down beside oneself is another thing: it stays there, and nobody can light it again.
        if (near.TryGetProperty("castRange", out _))
        {
            level = level with { Range = (int)Long(near, "castRange"), Boostable = false };
        }

        var floor = WalkableNow();
        await GoAndCastAsync($"{name} cast {spell} near", origin =>
        {
            if (!_monsters.TryGetValue(boss, out var bossCell) || slot.EffectiveAp(spell, level.Ap) > _apLeft || _cooldownUntil.GetValueOrDefault(spell) > _round)
            {
                return null;
            }

            var cells = Enumerable.Range(0, 560).Where(c => FreeCell(c, floor) && Distance(c, bossCell) <= range).Prepend(origin)
                .Where(c => Distance(c, bossCell) <= range).OrderBy(c => Distance(c, origin));
            foreach (var cell in cells)
            {
                if (CanCast(origin, cell, level.MinRange, level.Range, level.Boostable, level.Los, level.InLine, level.InDiagonal))
                {
                    return (spell, cell);
                }
            }

            return null;
        });
    }

    /// <summary>"standWithin": R — walks to a cell at most R cells from the boss (Cire Momore is vulnerable while someone stands that close).</summary>
    private async Task StandWithinAsync(long boss, string name, int range)
    {
        if (!_monsters.TryGetValue(boss, out var bossCell) || Distance(_myCell, bossCell) <= range || !_actionsTried.Add($"{name} stand"))
        {
            return;
        }

        var (depth, previous) = Reach(_myCell, MpLeft);
        var target = depth.Keys.Where(c => Distance(c, bossCell) <= range).OrderBy(c => _hazards.Contains(c) ? 1 : 0).ThenBy(c => depth[c]).FirstOrDefault(-1);
        if (target < 0)
        {
            log($"BOSS {name}: no reachable cell within {range} of it this turn");
            return;
        }

        var path = new List<int>();
        for (var c = target; c != _myCell && previous.ContainsKey(c); c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        if (path.Count > 0 && await WalkAsync(path, (int)MpLeft))
        {
            _lastBossAction = _round;
            log($"BOSS {name}: now {Distance(_myCell, bossCell)} cell(s) from it");
        }
    }

    /// <summary>"healBoss": heals the boss itself (its protection goes when it is healed).</summary>
    private async Task HealBossAsync(long boss, string name)
    {
        foreach (var (spell, level) in MySpellsOfKind("heal").ToList())
        {
            var landed = await GoAndCastAsync($"{name} heal boss {spell}", origin =>
                _monsters.TryGetValue(boss, out var cell)
                && CanCast(origin, cell, level.MinRange, level.Range, level.Boostable, level.Los, level.InLine, level.InDiagonal) ? (spell, cell) : null);
            if (landed)
            {
                return;
            }
        }
    }

    /// <summary>"pushBoss": pushes the boss (its protection goes when it is pushed), with a damage spell that pushes, else a push spell.</summary>
    private async Task PushBossAsync(long boss, string name, JsonElement actions)
    {
        if (Has(boss, "fixed") || Has(boss, "noPush"))
        {
            log($"BOSS {name}: a state keeps it where it is, not pushed");
            return;
        }

        var landed = await GoAndCastAsync($"{name} push", origin =>
        {
            if (!_monsters.TryGetValue(boss, out var cell))
            {
                return null;
            }

            var found = DamageSpell(origin, cell, level => level.Pushes);
            return found is { } f ? (f.Spell, cell) : null;
        });
        if (landed)
        {
            return;
        }

        foreach (var (spell, level) in MySpellsOfKind("push").ToList())
        {
            if (await GoAndCastAsync($"{name} push {spell}", origin =>
                _monsters.TryGetValue(boss, out var cell)
                && CanCast(origin, cell, level.MinRange, level.Range, level.Boostable, level.Los, level.InLine, level.InDiagonal) ? (spell, cell) : null))
            {
                return;
            }
        }
    }

    /// <summary>
    /// "pushAllyInto": pushes an ally that stands beside the boss against it (the push is blocked by the boss: push damage takes its
    /// protection off, Obsidiantre). The character stands in line behind the ally and casts a push spell on it.
    /// </summary>
    private async Task PushAllyIntoAsync(long boss, string name)
    {
        bool Behind(int origin, int ally, int bossCell)
        {
            var (ox, oy) = Pathfinder.Coords(origin);
            var (ax, ay) = Pathfinder.Coords(ally);
            var (bx, by) = Pathfinder.Coords(bossCell);
            int dx = bx - ax, dy = by - ay;
            if (Distance(ally, bossCell) != 1 || Math.Abs(dx) + Math.Abs(dy) == 0)
            {
                return false;
            }

            // The origin is on the line boss -> ally, beyond the ally.
            int ex = ax - ox, ey = ay - oy;
            var steps = Math.Max(Math.Abs(ex), Math.Abs(ey));
            return steps > 0 && ex * Math.Sign(dx) >= 0 && ey * Math.Sign(dy) >= 0 && ex * dy == ey * dx;
        }

        var pushers = MySpellsOfKind("push").Select(p => (p.Spell, (Func<int, int, bool>)((o, c) =>
            CanCast(o, c, p.Level.MinRange, p.Level.Range, p.Level.Boostable, p.Level.Los, p.Level.InLine, p.Level.InDiagonal)))).ToList();
        await GoAndCastAsync($"{name} push ally", origin =>
        {
            if (!_monsters.TryGetValue(boss, out var bossCell))
            {
                return null;
            }

            // Any body beside the boss will do: an ally, a summon or another monster (Klime, Obsidiantre).
            var bodies = _allies.Values.Concat(_monsters.Where(m => m.Key != boss && !Spared(m.Key)).Select(m => m.Value));
            foreach (var ally in bodies.Where(a => Behind(origin, a, bossCell)))
            {
                foreach (var (spell, can) in pushers)
                {
                    if (can(origin, ally))
                    {
                        return (spell, ally);
                    }
                }

                // A damage spell that pushes, when the character has no plain push spell.
                if (DamageSpell(origin, ally, level => level.Pushes) is { } hit)
                {
                    return (hit.Spell, ally);
                }
            }

            return null;
        });
    }

    /// <summary>"mirrorSwap": from the cell halfway between the boss and an ally, hits the boss so that it is sent onto the ally and swaps with it.</summary>
    private async Task MirrorSwapAsync(long boss, string name, string parity)
    {
        // "state:N": only while the boss has state N (Comte Harebourg: 7153 "Téléportation du Comte", put on every other round).
        var even = _round % 2 == 0;
        var wrongState = parity.StartsWith("state:", StringComparison.Ordinal) && long.TryParse(parity[6..], out var needed) && !HasState(boss, needed);
        if (wrongState || (parity == "even" && !even) || (parity == "odd" && even) || !_monsters.TryGetValue(boss, out var bossCell))
        {
            return;
        }

        var (bx, by) = Pathfinder.Coords(bossCell);
        var halfway = new HashSet<int>();
        foreach (var ally in _allies.Values)
        {
            var (ax, ay) = Pathfinder.Coords(ally);
            if ((ax + bx) % 2 == 0 && (ay + by) % 2 == 0 && Pathfinder.CellAt((ax + bx) / 2, (ay + by) / 2) is var middle and >= 0)
            {
                halfway.Add(middle);
            }
        }

        if (Has(boss, "fixed") || Has(boss, "noSwap"))
        {
            log($"BOSS {name}: a state keeps it where it is, not swapped");
            return;
        }

        if (halfway.Count == 0)
        {
            log($"BOSS {name}: no cell halfway between it and an ally (round {_round})");
            return;
        }

        var swapped = await GoAndCastAsync($"{name} mirror", origin =>
        {
            if (!halfway.Contains(origin) || !_monsters.TryGetValue(boss, out var cell))
            {
                return null;
            }

            var found = DamageSpell(origin, cell, level => !level.Pushes);
            return found is { } f ? (f.Spell, cell) : null;
        });
        if (swapped)
        {
            // It may be vulnerable now: what the bot learnt about it taking no damage is forgotten (FightBot.Immune.cs).
            _immuneAt.Remove(boss);
            _everImmune.Remove(boss);
            _misses.Remove(boss);
        }
    }
}
