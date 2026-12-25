using System.Globalization;

namespace A2B.Relay;

/// <summary>
/// The character's knowledge of itself and of the monsters (characteristics, life) and the choice of spells:
/// each cast is the one (spell, target cell) that deals the most damage to the monsters its area covers.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>A 32-bit value the server may send unsigned: above 2^31 it is a negative number (a life "loss" that is a heal).</summary>
    private static long Signed(object? value)
    {
        var raw = ToLong(value);
        return raw is > int.MaxValue and <= uint.MaxValue ? raw - 0x1_0000_0000L : raw;
    }

    private string _restingLine = string.Empty;

    private const double AreaFalloffPerCell = 0.1;
    private const int BounceSpell = 32450;
    private const int ExplosiveSpell = 32445;

    // How many cells of range bonus the server did not grant although the character's characteristics say so (learned from refusals far away).
    private int _rangePenalty;

    private readonly Dictionary<int, int> _spells = [];
    private readonly Dictionary<int, (long Total, long Used)> _myStats = [];
    private readonly Dictionary<long, Dictionary<int, (long Total, long Used)>> _fighterStats = [];
    private readonly Dictionary<long, long> _hp = [];
    private readonly Dictionary<long, long> _losses = [];

    /// <summary>
    /// Life the bot's own last cast gave back to a monster. On RetroZia, Tout ou rien heals the target about one time in three (19 Dec,
    /// Prairies d'Astrub: 8 heals of 70 to 88 on a Sam Sagaz, the fight lost): counted against the damage, the estimate is the real average.
    /// </summary>
    private readonly Dictionary<long, long> _healedByMe = [];

    /// <summary>The monsters the character's last cast hurt, in life or in shield points.</summary>
    private readonly HashSet<long> _shieldHit = [];
    private readonly Dictionary<int, double> _calibration = [];
    private readonly Dictionary<int, int> _castCount = [];
    private readonly Dictionary<int, int> _cooldownUntil = [];
    private int _round;
    private readonly Dictionary<long, long> _dealt = [];
    private readonly Dictionary<long, int> _monsterTurns = [];
    private const double DefaultHit = 350;
    private readonly HashSet<int> _fightBlocked = [];
    private long _apLeft = 12;

    private sealed record CastPlan(int Spell, int Cell, int Ap, double Score, Dictionary<long, double> Estimates, long Target = 0, double Back = 0);

    private static Dictionary<int, (long Total, long Used)> ReadCharacteristics(object? stats)
    {
        var result = new Dictionary<int, (long, long)>();
        if (stats is not IReadOnlyDictionary<string, object?> top
            || top["characteristics"] is not IReadOnlyDictionary<string, object?> inner
            || inner["characteristics"] is not List<object?> list)
        {
            return result;
        }

        foreach (var item in list.OfType<IReadOnlyDictionary<string, object?>>())
        {
            var id = (int)ToLong(item["characteristicId"]);
            if (item.TryGetValue("total", out var total))
            {
                // A negative value arrives as an unsigned one (-5 as 4294967291).
                var value = ToLong(total);
                result[id] = (value is > int.MaxValue and <= uint.MaxValue ? unchecked((int)value) : value, 0);
                continue;
            }

            long sum = 0;
            foreach (var part in new[] { "base", "additional", "objectsAndMountBonus", "alignGiftBonus" })
            {
                sum += unchecked((int)ToLong(item[part]));
            }

            var modified = unchecked((int)ToLong(item["contextModif"]));
            sum += modified;
            if (modified != 0)
            {
                // Kept apart under the negative id: says that the fight's boosts are already counted in the total (see ResistOf).
                result[-id] = (modified, 0);
            }

            result[id] = (sum, item.TryGetValue("used", out var used) ? ToLong(used) : 0);
        }

        return result;
    }

    private double Stat(int id) => _myStats.TryGetValue(id, out var s) ? s.Total : 0;

    private void TrackStats(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "SpellListMessage" when fields["spells"] is List<object?> spells:
                _spells.Clear();
                foreach (var spell in spells.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    _spells[(int)ToLong(spell["spellId"])] = (int)ToLong(spell["spellLevel"]);
                }

                slot.RulesPath = SidePath("spell-rules.json");
                slot.LoadRules();
                log($"spells known: {_spells.Count}");
                SpellsChanged();
                ListSpellEffects();
                break;
            case "CharacterStatsListMessage" or "FighterStatsListMessage":
                ReadModifiers(fields["stats"]);
                break;
            case "UpdateSpellModifierMessage" when ToLong(fields["actorId"]) == _me && fields["spellModifier"] is IReadOnlyDictionary<string, object?> modifier:
                ReadModifier(modifier);
                break;
            case "RefreshCharacterStatsMessage":
                StoreStats(ToLong(fields["fighterId"]), ReadCharacteristics(fields["stats"]));
                break;
            case "GameFightShowFighterMessage" when fields["informations"] is IReadOnlyDictionary<string, object?> fighter && fighter.TryGetValue("stats", out var stats):
                StoreStats(ToLong(fighter["contextualId"]), ReadCharacteristics(stats));
                break;
            case "GameActionFightLifePointsLostMessage" when Signed(fields["loss"]) < 0:
                // A negative loss is life given back. RetroZia sends it as an unsigned number (19 Dec, 13:24: "loss":4294967233, i.e. -63, at
                // the start of the turn after Tout ou rien): read as a loss of 4 billion it put the monster at 0 life, and the bot stopped
                // attacking it (a boost then "no spell can hit a monster" every turn).
                var regained = ToLong(fields["targetId"]);
                if (_hp.TryGetValue(regained, out var before))
                {
                    _hp[regained] = before - Signed(fields["loss"]);
                }

                if (ToLong(fields["sourceId"]) == _me && regained != _me)
                {
                    _healedByMe[regained] = _healedByMe.GetValueOrDefault(regained) - Signed(fields["loss"]);
                    NoteLateHeal(regained, -Signed(fields["loss"]));
                }

                break;
            case "GameActionFightLifePointsLostMessage":
                var target = ToLong(fields["targetId"]);
                var loss = Signed(fields["loss"]);
                if (_hp.TryGetValue(target, out var hp))
                {
                    _hp[target] = Math.Max(0, hp - loss);
                }

                if (ToLong(fields["sourceId"]) == _me)
                {
                    _losses[target] = _losses.GetValueOrDefault(target) + loss;
                    NoteDealt(target, loss);
                }

                if (target == _me && ToLong(fields["sourceId"]) == _me)
                {
                    LearnSelfHit();
                }

                if (target == _me && ToLong(fields["sourceId"]) < 0)
                {
                    NoteHitOnMe(ToLong(fields["sourceId"]), loss);
                    _dealt[ToLong(fields["sourceId"])] = _dealt.GetValueOrDefault(ToLong(fields["sourceId"])) + loss;
                }

                break;
            case "GameActionFightLifeAndShieldPointsLostMessage":
                // The same, with a shield in front (17 Dec, Fabrique de Malléfisk: every hit on Malléfisk gives him 500 shield points, the
                // Reine Amirukam's Buvard gives 20 % of her life): the life lost counts as above, the shield lost is no "hit for nothing".
                var shielded = ToLong(fields["targetId"]);
                var lifeLost = Signed(fields["loss"]);
                if (_hp.TryGetValue(shielded, out var shieldedHp))
                {
                    _hp[shielded] = Math.Max(0, shieldedHp - lifeLost);
                }

                if (ToLong(fields["sourceId"]) == _me)
                {
                    _losses[shielded] = _losses.GetValueOrDefault(shielded) + lifeLost;
                    if (lifeLost + ToLong(fields.GetValueOrDefault("shieldLoss") ?? 0L) > 0)
                    {
                        _shieldHit.Add(shielded);
                    }
                }

                if (shielded == _me && ToLong(fields["sourceId"]) < 0)
                {
                    _dealt[ToLong(fields["sourceId"])] = _dealt.GetValueOrDefault(ToLong(fields["sourceId"])) + lifeLost;
                }

                break;
            case "GameActionFightLifePointsGainMessage" when _hp.TryGetValue(ToLong(fields["targetId"]), out var healed):
                _hp[ToLong(fields["targetId"])] = healed + ToLong(fields["delta"]);
                break;
            case "GameFightTurnStartMessage" when ToLong(fields["id"]) < 0:
                _monsterTurns[ToLong(fields["id"])] = _monsterTurns.GetValueOrDefault(ToLong(fields["id"])) + 1;
                break;
            case "GameActionFightSpellCastMessage" when ToLong(fields["sourceId"]) == _me:
                _lastCrit = ToLong(fields["critical"]) == 2;
                _lastCast = ((int)ToLong(fields["spellId"]), (int)ToLong(fields["destinationCellId"]), _myCell);
                break;
            case "GameFightNewRoundMessage":
                _round++;
                NoteRoundForOdds();
                break;
            case "GameFightResumeMessage" or "GameFightResumeWithSlavesMessage" when fields.GetValueOrDefault("spellCooldowns") is List<object?> cooldowns:
                // The spells still resting when the fight starts (or resumes): some may not be cast in the first turns (13 Dec, 14:30:
                // "spellId=23750 cooldown=1", Muspel, asked 9 times at round 1, refused each time with "Impossible dans votre état actuel").
                var turn = Math.Max(1, (int)ToLong(fields.GetValueOrDefault("gameTurn") ?? 1L));
                foreach (var rest in cooldowns.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    if (ToLong(rest["cooldown"]) > 0)
                    {
                        _cooldownUntil[(int)ToLong(rest["spellId"])] = turn + (int)ToLong(rest["cooldown"]);
                    }
                }

                // The server resends this many times a fight (1,294 identical lines in one session): said again only when it changes.
                var resting = $"spells resting at the start: {string.Join(", ", cooldowns.OfType<IReadOnlyDictionary<string, object?>>().Select(r => $"{r["spellId"]} for {r["cooldown"]} turn(s)"))}";
                if (cooldowns.Count > 0 && resting != _restingLine)
                {
                    _restingLine = resting;
                    log(resting);
                }

                break;
            case "GameFightStartingMessage":
                _round = 0;
                _fightBlocked.Clear();
                _hp.Clear();
                _dealt.Clear();
                _monsterTurns.Clear();
                _fighterStats.Clear();
                _resistWrong.Clear();
                _cooldownUntil.Clear();
                break;
            default:
                break;
        }
    }

    private void StoreStats(long fighter, Dictionary<int, (long Total, long Used)> stats)
    {
        if (stats.Count == 0)
        {
            return;
        }

        _damageMemo.Clear();
        if (fighter == _me)
        {
            _myStats.Clear();
            foreach (var (id, value) in stats)
            {
                _myStats[id] = value;
            }

            foreach (var stat in new[] { ApStat, MpStat })
            {
                if (stats.TryGetValue(stat, out var points))
                {
                    TrackPoints(stat, points);
                }
            }

            if (!_hp.ContainsKey(_me) && _myStats.GetValueOrDefault(0).Total + _myStats.GetValueOrDefault(11).Total > 0)
            {
                // 97: the life already lost when the fight starts (a negative number).
                var full = _myStats.GetValueOrDefault(0).Total + _myStats.GetValueOrDefault(11).Total;
                _hp[_me] = Math.Clamp(full + Math.Min(0, _myStats.GetValueOrDefault(97).Total), 1, full);
            }

            return;
        }

        _fighterStats[fighter] = stats;
        if (!_hp.ContainsKey(fighter))
        {
            // Life is the base life plus vitality.
            _hp[fighter] = stats.GetValueOrDefault(0).Total + stats.GetValueOrDefault(11).Total;
        }

        NoteFullLife(fighter, stats.GetValueOrDefault(0).Total + stats.GetValueOrDefault(11).Total);
    }

    private void StartTurn()
    {
        _castCount.Clear();
        _badShots.Clear();
        _stateRefused.Clear();
        _stateRefusedInRow = 0;
        _stateRefused.UnionWith(_stateRefusals.Where(r => r.Value >= StateRefusalsMost).Select(r => r.Key));
        _damageMemo.Clear();
        log($"turn: AP {_apLeft}, MP {MpLeft}, round {_round}");
        TellTurnStart();
    }

    private double ExpectedDamage(int spell, SpellLevel level, long monster, int distanceFromCenter)
    {
        // Effects that need a state ("*E…") are alternatives: they never all apply at once. The plain ones count, else the best single one.
        double total = 0;
        double alternative = 0;
        foreach (var effect in level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies))
        {
            var average = effect.Max <= 0 ? effect.Min : (effect.Min + effect.Max) / 2.0;
            var stat = effect.Element switch { 2 => Stat(15), 3 => Stat(13), 4 => Stat(14), 5 => new[] { 10, 13, 14, 15 }.Max(Stat), _ => Stat(10) };
            var hit = ((average * (100 + stat + Stat(25)) / 100) + Stat(16));
            var (percent, flat) = ResistOf(monster, ResistIndex(effect.Element == 5 ? BestElement() : effect.Element));
            hit = Math.Max(0, hit - flat) * (1 - (percent / 100));
            if (effect.TargetMask.Contains('*'))
            {
                alternative = Math.Max(alternative, hit);
            }
            else
            {
                total += hit;
            }
        }

        total = total > 0 ? total : alternative;

        // Flèche explosive's falloff is measured (2600 hits).
        var falloff = spell == BounceSpell ? (distanceFromCenter == 0 ? 1 : 0.7)
            : spell == ExplosiveSpell ? distanceFromCenter switch { 0 => 1, 1 => 0.91, _ => 0.84 }
            : Math.Max(0.2, 1 - (AreaFalloffPerCell * distanceFromCenter));
        return total * falloff * _calibration.GetValueOrDefault(spell, 1) * NetFactor(spell);
    }

    // The % and fixed resistances among the fighters' characteristics, in the order of ResistIndex: Terre, Eau, Air, Feu, Neutre.
    private static readonly int[] ResistPercentIds = [33, 35, 36, 34, 37];
    private static readonly int[] ResistFlatIds = [54, 56, 57, 55, 58];

    /// <summary>The monsters hurt although their resistances say they cannot be.</summary>
    private readonly HashSet<long> _resistWrong = [];

    /// <summary>
    /// What a monster resists now in one element: % and fixed, as the server gives them, plus the boosts of the fight when its figures do not
    /// hold them yet. Until 16 Dec the mean of the five elements was used for every spell: on 9,988 recorded hits, Flèche Explosive's
    /// estimate was 22 % off, and 8 % with the resistance of its own element.
    /// </summary>
    private (double Percent, double Flat) ResistOf(long monster, int index)
    {
        var id = ResistPercentIds[index];
        if (!_fighterStats.TryGetValue(monster, out var theirs) || !theirs.ContainsKey(id))
        {
            // Zia does not send a monster's resistances in the fight: the game's own figures for its kind (Flammèche Eau: 100 % Eau).
            if (_kindOf.TryGetValue(monster, out var kind) && MonsterStats().TryGetValue(kind, out var grades) && grades.Length > 0)
            {
                double known = grades[0][3 + index] + _resistBoosts.Values.Where(b => b.Target == monster && b.Element == index).Sum(b => b.Delta);
                return (Math.Clamp(known, -400, _tryAnyway || _resistWrong.Contains(monster) ? 90 : 100), 0);
            }

            if (theirs is null)
            {
                return (0, 0);
            }
        }

        double percent = theirs.GetValueOrDefault(id).Total;
        if (!theirs.ContainsKey(-id))
        {
            percent += _resistBoosts.Values.Where(b => b.Target == monster && b.Element == index).Sum(b => b.Delta);
        }

        // From 100 % a spell does nothing, unless that proved wrong or is being put to the test.
        return (Math.Clamp(percent, -400, _tryAnyway || _resistWrong.Contains(monster) ? 90 : 100), theirs.GetValueOrDefault(ResistFlatIds[index]).Total);
    }

    /// <summary>The element of the character's highest characteristic, for the spells that hit in "the best element".</summary>
    private int BestElement() => new[] { (Element: 1, Stat: 10), (Element: 2, Stat: 15), (Element: 3, Stat: 13), (Element: 4, Stat: 14) }.MaxBy(e => Stat(e.Stat)).Element;

    private readonly Dictionary<(int Spell, long Monster, int Distance), double> _damageMemo = [];

    private double Damage(int spell, SpellLevel level, long monster, int distanceFromCenter)
    {
        if (!_damageMemo.TryGetValue((spell, monster, distanceFromCenter), out var value))
        {
            value = ExpectedDamage(spell, level, monster, distanceFromCenter);
            _damageMemo[(spell, monster, distanceFromCenter)] = value;
        }

        return value;
    }

    /// <summary>The AP a cast of the spell costs this character, which the game data says only for a character with no gear on it.</summary>
    private int ApCost(int spell, SpellLevel level) => slot.EffectiveAp(spell, level.Ap);

    /// <summary>Notes what a cast really cost, as the server counted it (gear changes it).</summary>
    private void LearnApCost(int spell, int paid)
    {
        if (paid is < 1 or > 12 || LevelOf(spell) is not { } level || ApCost(spell, level) == paid)
        {
            return;
        }

        slot.LearnedAp[spell] = paid;
        slot.SaveCosts();
        log($"spell {spell} costs {paid} AP for this character (expected {level.Ap})");
    }

    /// <summary>The spells the player wants used first (Flèche explosive, Flèche fulminante).</summary>
    private static readonly HashSet<int> PrioritySpells = [32445, 32450];

    /// <summary>Shots the server refused: (spell, from, to). They stay refused for the whole fight.</summary>
    private readonly HashSet<(int Spell, int From, int To)> _badShots = [];

    /// <summary>Whether a straight line from one cell to another is free: no fighter or known wall between them.</summary>
    private bool _ignoreSight;

    private bool ClearShot(int from, int to)
    {
        if (_ignoreSight)
        {
            return true;
        }

        var sight = maps.SightBlocked(_mapId);
        foreach (var best in LineBetween(from, to))
        {
            if (_monsters.ContainsValue(best) || _allies.ContainsValue(best) || (sight is not null && sight[best]))
            {
                return false;
            }
        }

        return true;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), int[]> Lines = new();

    /// <summary>The cells a straight line between two cells passes over (ends excluded); the geometry never changes, so it is kept.</summary>
    private static int[] LineBetween(int from, int to) => Lines.GetOrAdd((from, to), static k => ComputeLine(k.Item1, k.Item2));

    private static (int X, int Y) MapPoint(int cell) => ((cell % 14) + (((cell / 14) + 1) / 2), (cell % 14) - ((cell / 14) / 2));

    private static int CellOfPoint(int x, int y)
    {
        var row = x - y;
        var col = x - ((row + 1) / 2);
        return row is >= 0 and < 40 && col is >= 0 and < 14 ? (row * 14) + col : -1;
    }

    /// <summary>
    /// The cells a line between the centres of two cells passes over, ends excluded, as D3B counts them (measured on real fights):
    /// on the map's coordinates each cell is a square; the line passes over every square it enters, and through a corner it enters
    /// the cell across it only.
    /// </summary>
    private static int[] ComputeLine(int from, int to)
    {
        var result = new List<int>();
        var (x, y) = MapPoint(from);
        var (ex, ey) = MapPoint(to);
        var sx = Math.Sign(ex - x);
        var sy = Math.Sign(ey - y);
        var ax = Math.Abs(ex - x);
        var ay = Math.Abs(ey - y);
        int ix = 0, iy = 0;
        while (true)
        {
            long order = ix == ax ? 1 : iy == ay ? -1 : (((2L * ix) + 1) * ay) - (((2L * iy) + 1) * ax);
            if (order <= 0)
            {
                ix++;
                x += sx;
            }

            if (order >= 0)
            {
                iy++;
                y += sy;
            }

            if (ix >= ax && iy >= ay)
            {
                break;
            }

            var cell = CellOfPoint(x, y);
            if (cell >= 0)
            {
                result.Add(cell);
            }
        }

        return result.ToArray();
    }

    private IEnumerable<CastPlan> Plan() => Plan(_myCell, _apLeft, _castCount, _hp);

    private IEnumerable<CastPlan> Plan(int origin, long ap, Dictionary<int, int> counts, Dictionary<long, long> hps)
    {
        if (book is null || origin < 0)
        {
            yield break;
        }

        var rangeBonus = Math.Max(0, (int)Stat(19) - _rangePenalty);
        var wanted = LifeWanted();
        // A spell can only be cast on a cell a fighter may stand on (D3B's rule): walls, holes and cells blocked in fights are refused.
        var floor = WalkableNow();
        var targets = new Dictionary<int, int[]>();
        foreach (var spell in _spells.Keys)
        {
            var level = LevelOf(spell);
            if (level is null || spell == CaptureSpell || ApCost(spell, level) > ap || !level.HitsEnemies)
            {
                continue;
            }

            // The player's rule: a spell switched off is never cast; a cap replaces the game's limit.
            var spellRule = slot.SpellRules.GetValueOrDefault(spell);
            if (spellRule is { Enabled: false })
            {
                continue;
            }

            var limit = spellRule is { MaxPerTurn: > 0 } ? spellRule.MaxPerTurn : level.MaxPerTurn;
            if ((limit > 0 && counts.GetValueOrDefault(spell) >= limit) || _cooldownUntil.GetValueOrDefault(spell) > _round || _stateRefused.Contains(spell))
            {
                continue;
            }

            // Flèche fulminante bounces on the enemies stuck to its target or one cell away from it.
            var radius = Math.Max(level.Effects.Max(e => e.Radius), spell == BounceSpell ? 2 : 0);
            var best = new List<CastPlan>();
            var maxRange = level.Range + (level.RangeBoostable ? rangeBonus : 0);
            var hitsAllies = _hitsSelf.Contains(spell) || level.Effects.Any(e => e.TargetMask.Split(',').Any(t => t is "a" or "g"));

            // The caster is kept out of the area only when it is known to reach it: the spell hurt it already, or an area that hits allies
            // ("a") was made wider (a Flèche Explosive with +1 area hit the friend's character). Kept out for every spell that hits allies, the
            // bot lost Tumulte, Furie, Douleur Cuisante and Flasque Explosive near itself, and died at Nileza (11 Dec, 12:28 to 12:31).
            var hitsSelf = _hitsSelf.Contains(spell)
                || (_modifiers.GetValueOrDefault((spell, ModArea)) + _areaLearned.GetValueOrDefault(spell) > 0 && level.Effects.Any(e => e.TargetMask.Split(',').Contains("a")));
            if (!targets.TryGetValue(radius, out var cells))
            {
                // Only the cells whose area covers a monster are worth a look.
                targets[radius] = cells = Enumerable.Range(0, 560).Where(c => (floor is null || floor[c]) && _monsters.Values.Any(m => Distance(c, m) <= radius)).ToArray();
            }

            foreach (var cell in cells)
            {
                var distance = Distance(origin, cell);
                if (level.InLine || level.InDiagonal)
                {
                    var (ox, oy) = MapPoint(origin);
                    var (tx, ty) = MapPoint(cell);
                    var straight = level.InLine && (ox == tx || oy == ty);
                    var diagonal = level.InDiagonal && Math.Abs(ox - tx) == Math.Abs(oy - ty);
                    if (!straight && !diagonal)
                    {
                        continue;
                    }
                }

                if (distance < level.MinRange || distance > maxRange || _badShots.Contains((spell, origin, cell)))
                {
                    continue;
                }

                if (radius > 0 && ((hitsSelf && Distance(cell, origin) <= radius) || (hitsAllies && _allies.Values.Any(a => Distance(cell, a) <= radius))))
                {
                    continue;
                }

                var target = TargetAt(cell);

                // Flèche fulminante and others must be aimed at a fighter, and some spells at an empty cell: the server refuses the rest.
                if ((level.NeedsFighter && target == 0) || (level.NeedsFreeCell && (target != 0 || cell == origin || _allies.ContainsValue(cell))))
                {
                    continue;
                }

                if (target != 0 && level.MaxPerTarget > 0 && counts.GetValueOrDefault(TargetKey(spell, target)) >= level.MaxPerTarget)
                {
                    continue;
                }

                Dictionary<long, double>? estimates = null;
                double score = 0;
                foreach (var (monster, monsterCell) in _monsters)
                {
                    var fromCenter = Distance(cell, monsterCell);
                    if (fromCenter > radius)
                    {
                        continue;
                    }

                    var hp = hps.GetValueOrDefault(monster, long.MaxValue / 4);
                    if (hp <= 0)
                    {
                        continue;
                    }

                    if (TurnsAgainstUs(monster, level) || (MustLive(monster) && Damage(spell, level, monster, fromCenter) * (KeptAsBody(monster) ? 4 : 1.3) >= hp))
                    {
                        // Not even the edge of an area: what the boss would give back is worth more than the rest of the cast.
                        estimates = null;
                        break;
                    }

                    var rule = _ruleOf.GetValueOrDefault(monster);
                    if ((WaitingForWindow(monster) && !(_tryAnyway && LearntWindowClosed(monster))) || BossSkips(monster, level, origin, monsterCell) || rule is { Invulnerable: true } || (rule is { NeverMelee: true } && Distance(origin, monsterCell) <= 1) || Shielded(monster, origin, monsterCell))
                    {
                        continue;
                    }

                    var expected = Damage(spell, level, monster, fromCenter);
                    estimates ??= [];
                    estimates[monster] = expected;

                    // Damage beyond the monster's life is wasted; a kill is worth extra.
                    // A boss's "killFirst" monsters (data/monster-rules.json, FightBot.BossRules.cs) come before anything else.
                    score += (Math.Min(expected, hp) + (expected >= hp ? 0.25 * hp : 0)) * (rule?.Priority ?? 1) * KillFirstFactor(monster) * FocusFactor(monster, hp);
                }

                score *= (PrioritySpells.Contains(spell) ? 1.6 : 1) * SpellWish(spell);
                var back = wanted > 0 && estimates is not null ? LifeBack(level, estimates.Sum(e => Math.Min(e.Value, hps.GetValueOrDefault(e.Key, long.MaxValue / 4))), wanted) : 0;
                score += LifeBackWorth * back;

                if (estimates is not null && score > 0 && (!level.Los || ClearShot(origin, cell)))
                {
                    best.Add(new CastPlan(spell, cell, ApCost(spell, level), score, estimates, target, back));
                }
            }

            foreach (var plan in best.OrderByDescending(p => p.Score).Take(4))
            {
                yield return plan;
            }
        }
    }

    /// <summary>What a monster hits the character for each turn: what it did so far, or a default before it has played.</summary>
    private double AverageHit(long monster) =>
        _monsterTurns.GetValueOrDefault(monster) > 0 && _dealt.TryGetValue(monster, out var total) ? Math.Max(total / (double)_monsterTurns[monster], 50 / Scale) : DefaultHit * 2 / Scale;

    /// <summary>How much of its life the character stands to lose next round if it ends on a cell, the monsters in <paramref name="alive"/> still standing.</summary>
    private double Danger(int cell, IEnumerable<long> alive)
    {
        // Ending a turn on a cell an enemy marked (a glyph, a trap) is never worth it.
        double danger = (_hazards.Contains(cell) ? 20000 : 0) + (400 * PulledOntoGround(cell));
        double blows = 0;
        foreach (var monster in alive)
        {
            if (!_monsters.TryGetValue(monster, out var where))
            {
                continue;
            }

            // The monster hits the cell if its spells reach it from somewhere it can walk to; otherwise it would need two rounds.
            blows += (Harmless(monster) ? 0 : AverageHit(monster)) * (ThreatZone(monster)[cell] ? 1.0 : 0.1);
        }

        return danger + (blows * RiskFactor);
    }

    /// <summary>The weight of danger against damage: higher the less life the character has compared to what the monsters can deal.</summary>
    private double Caution(IEnumerable<long> alive)
    {
        var myHp = _hp.GetValueOrDefault(_me);
        if (myHp <= 0)
        {
            return 3;
        }

        var pressure = Math.Clamp(alive.Sum(AverageHit) / myHp, 0, 2);
        return 1 + (3 * pressure);
    }

    /// <summary>What the best casts from <paramref name="origin"/> would be worth this turn, with life and AP spent as they go, less the danger of ending there.</summary>
    private double Value(int origin)
    {
        var ap = _apLeft;
        var counts = new Dictionary<int, int>(_castCount);
        var hps = new Dictionary<long, long>(_hp);
        double total = 0;
        for (var i = 0; i < 8; i++)
        {
            var best = Plan(origin, ap, counts, hps).OrderByDescending(p => p.Score).FirstOrDefault();
            if (best is null)
            {
                break;
            }

            total += best.Score;
            ap -= best.Ap;
            CountCast(counts, best);
            foreach (var (monster, expected) in best.Estimates)
            {
                var before = hps.GetValueOrDefault(monster);
                hps[monster] = Math.Max(0, before - (long)expected);
                if (before > 0 && hps[monster] == 0)
                {
                    total += 3000;
                }
            }
        }

        var alive = _monsters.Keys.Where(m => hps.GetValueOrDefault(m, long.MaxValue / 4) > 0).ToList();
        return total - (Caution(alive) * Danger(origin, alive));
    }

    /// <summary>Walks (within the movement points) to the cell from which the turn's casts would deal the most damage.</summary>
    private async Task PositionAsync()
    {
        var steps = (int)MpLeft;
        if (book is null || _spells.Count == 0 || _monsters.Count == 0 || _myCell < 0 || steps <= 0)
        {
            return;
        }

        var blocked = _monsters.Values.Concat(_fightBlocked).Concat(_allies.Values).ToHashSet();
        blocked.Remove(_myCell);
        var floor = WalkableNow();
        var previous = new Dictionary<int, int> { [_myCell] = -1 };
        var depth = new Dictionary<int, int> { [_myCell] = 0 };
        var queue = new Queue<int>([_myCell]);
        while (queue.Count > 0)
        {
            var cell = queue.Dequeue();
            if (depth[cell] == steps)
            {
                continue;
            }

            var (x, y) = Pathfinder.Coords(cell);
            foreach (var (dx, dy) in Pathfinder.FightSteps)
            {
                var next = Pathfinder.CellAt(x + dx, y + dy);
                if (next < 0 || blocked.Contains(next) || previous.ContainsKey(next) || (floor is not null && !floor[next]))
                {
                    continue;
                }

                previous[next] = cell;
                depth[next] = depth[cell] + 1;
                queue.Enqueue(next);
            }
        }

        (int Cell, double Value, double Stay) Search()
        {
            var here = Value(_myCell);
            var bestAt = _myCell;
            var bestWorth = here;
            foreach (var cell in previous.Keys)
            {
                if (cell == _myCell)
                {
                    continue;
                }

                // A little caution: do not end next to the monsters unless it pays.
                var crowd = _monsters.Values.Count(m => Distance(cell, m) <= 1);
                var worth = Value(cell) - (300 * crowd) - (60 * depth[cell]);
                if (worth > bestWorth + (0.05 * Math.Abs(bestWorth)))
                {
                    bestWorth = worth;
                    bestAt = cell;
                }
            }

            return (bestAt, bestWorth, here);
        }

        var (bestCell, bestValue, stay) = Search();
        if (bestValue <= 0 && !_ignoreSight)
        {
            // Nothing can be cast from anywhere within reach with a clear line: head for the cell with the best range,
            // the line of sight changes as the monsters move, and casting is tried again from there.
            _ignoreSight = true;
            try
            {
                (bestCell, bestValue, stay) = Search();
            }
            finally
            {
                _ignoreSight = false;
            }

            log("no clear line to any monster from the cells within reach: moving to the best range anyway");
        }

        log($"position: staying is worth {(long)stay}, best cell {bestCell} is worth {(long)bestValue} ({depth[bestCell]} steps of {steps} MP)");
        if (bestCell == _myCell)
        {
            return;
        }

        var path = new List<int>();
        for (var c = bestCell; c != _myCell; c = previous[c])
        {
            path.Add(c);
        }

        path.Reverse();
        await WalkAsync(path, steps);
    }
    private const double KillValue = 1_000_000;

    /// <summary>
    /// Orders the casts so the first one starts the sequence that kills the most monsters this turn (then deals the most damage):
    /// each candidate is followed by what the best next casts would do with the AP, casts and life that remain.
    /// </summary>
    private List<CastPlan> RankByWipe(HashSet<(int Spell, int Cell)> refused)
    {
        var first = Plan().Where(p => !refused.Contains((p.Spell, p.Cell))).OrderByDescending(p => p.Score).Take(5).ToList();
        var scored = new List<(CastPlan Plan, double Value)>();
        foreach (var plan in first)
        {
            scored.Add((plan, Rollout(plan, _apLeft, _castCount, _hp, 2)));
        }

        var ranked = scored.OrderByDescending(s => s.Value).Select(s => s.Plan).ToList();
        ranked.AddRange(Plan().Where(p => !refused.Contains((p.Spell, p.Cell)) && !ranked.Contains(p)).OrderByDescending(p => p.Score).Take(3));
        return ranked;
    }

    private double Rollout(CastPlan plan, long ap, Dictionary<int, int> counts, Dictionary<long, long> hps, int depth)
    {
        var nextHps = new Dictionary<long, long>(hps);
        double value = 0;
        foreach (var (monster, expected) in plan.Estimates)
        {
            var before = nextHps.GetValueOrDefault(monster, long.MaxValue / 4);
            if (before <= 0)
            {
                continue;
            }

            var after = Math.Max(0, before - (long)expected);
            value += Math.Min(before, (long)expected);
            if (after == 0)
            {
                value += KillValue;
            }

            nextHps[monster] = after;
        }

        if (depth == 0)
        {
            return value;
        }

        var nextCounts = new Dictionary<int, int>(counts);
        CountCast(nextCounts, plan);
        var nextAp = ap - plan.Ap;
        var best = 0.0;
        foreach (var child in Plan(_myCell, nextAp, nextCounts, nextHps).OrderByDescending(p => p.Score).Take(2))
        {
            best = Math.Max(best, Rollout(child, nextAp, nextCounts, nextHps, depth - 1));
        }

        return value + best;
    }

    private async Task<int> PlanRoundAsync()
    {
        var landed = 0;
        var refused = new HashSet<(int Spell, int Cell)>();
        for (var casts = 0; casts < 12 && _monsters.Count > 0 && _inFight; casts++)
        {
            var plans = RankByWipe(refused);
            if (plans.Count == 0)
            {
                log($"nothing can be cast from cell {_myCell}: AP {_apLeft}, {_monsters.Count} monster(s) at {string.Join(' ', _monsters.Values)}");
            }

            if (plans.Count == 0)
            {
                break;
            }

            var done = false;
            foreach (var plan in plans)
            {
                _losses.Clear();
                _healedByMe.Clear();
                _shieldHit.Clear();
                var level = LevelOf(plan.Spell)!;
                log($"cast {plan.Spell} at cell {plan.Cell}: expects to hit {plan.Estimates.Count} monster(s), {(long)plan.Score} damage");
                var from = _myCell;
                var accepted = await CastAsync(plan.Spell, plan.Cell);
                if (accepted)
                {
                    NoteCast(plan, level);

                    Calibrate(plan);
                    landed++;
                    done = true;
                    break;
                }

                refused.Add((plan.Spell, plan.Cell));
                _badShots.Add((plan.Spell, _myCell, plan.Cell));
            }

            if (!done)
            {
                break;
            }
        }

        return landed;
    }

    /// <summary>Compares the damage really dealt with the estimate, so the next estimates are closer.</summary>
    private readonly Dictionary<int, double> _critBoost = [];
    private readonly Dictionary<int, int> _samples = [];
    private bool _lastCrit;

    // Damage estimates depend on the character (its characteristics), so each one has its own files.
    private string SidePath(string file) => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", Path.GetFileNameWithoutExtension(file) + "." + string.Concat(slot.Name.Where(char.IsLetterOrDigit)) + Path.GetExtension(file));

    /// <summary>
    /// Compares the damage really dealt with the estimate, so the next estimates are closer. Only monsters left alive count (the loss of
    /// a killed one stops at its life) and critical hits are kept apart; each sample is also written to damage-samples.jsonl.
    /// </summary>
    private void Calibrate(CastPlan plan)
    {
        NoteImmunity(plan);
        var old = _calibration.GetValueOrDefault(plan.Spell, 1);
        var ratios = new List<double>();
        foreach (var (monster, estimate) in plan.Estimates)
        {
            // What the cast really did: the life it took, less the life it gave back (Tout ou rien). Below zero, the ratio is too.
            var real = _losses.GetValueOrDefault(monster) - _healedByMe.GetValueOrDefault(monster);
            if (estimate <= 0 || real == 0 || _hp.GetValueOrDefault(monster) <= 0)
            {
                continue;
            }

            ratios.Add(real / estimate);
            try
            {
                var resist = _fighterStats.TryGetValue(monster, out var theirs) ? new[] { 33, 34, 35, 36, 37 }.Average(id => (double)theirs.GetValueOrDefault(id).Total) : 0;
                var sample = System.Text.Json.JsonSerializer.Serialize(new
                {
                    spell = plan.Spell,
                    grade = _spells.GetValueOrDefault(plan.Spell),
                    estimate = Math.Round(estimate / old, 1),
                    real,
                    crit = _lastCrit,
                    fromCenter = _monsters.TryGetValue(monster, out var at) ? Distance(plan.Cell, at) : -1,
                    intel = Stat(15),
                    str = Stat(10),
                    chance = Stat(13),
                    agi = Stat(14),
                    power = Stat(25),
                    flat = Stat(16),
                    resist,
                    kind = _kindOf.GetValueOrDefault(monster),
                    resists = Enumerable.Range(0, 5).Select(i => ResistOf(monster, i).Percent).ToArray(),
                });
                File.AppendAllText(SidePath("damage-samples.jsonl"), sample + Environment.NewLine);
            }
            catch (IOException)
            {
                // The samples are only for studying the estimate.
            }
        }

        if (ratios.Count == 0)
        {
            return;
        }

        var r = ratios.Average();
        if (_lastCrit)
        {
            _critBoost[plan.Spell] = _critBoost.TryGetValue(plan.Spell, out var boost) ? (boost * 0.7) + (r * 0.3) : r;
            log($"spell {plan.Spell}: a critical hit dealt {r:0.00} times the estimate");
            return;
        }

        var n = _samples.GetValueOrDefault(plan.Spell);
        _samples[plan.Spell] = n + 1;
        _calibration[plan.Spell] = Math.Max(0.05, n == 0 ? old * r : old * (0.7 + (0.3 * r)));
        _damageMemo.Clear();
        log($"spell {plan.Spell}: real damage is {r:0.00} times the estimate (factor now {_calibration[plan.Spell]:0.00})");
        SaveCalibration();
    }

    private void SaveCalibration()
    {
        try
        {
            File.WriteAllText(SidePath("calibration.json"), System.Text.Json.JsonSerializer.Serialize(_calibration.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value)));
        }
        catch (IOException)
        {
        }
    }

    private void LoadCalibration()
    {
        try
        {
            _calibration.Clear();
            if (File.Exists(SidePath("calibration.json")))
            {
                foreach (var (spell, factor) in System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, double>>(File.ReadAllText(SidePath("calibration.json"))) ?? [])
                {
                    _calibration[int.Parse(spell, CultureInfo.InvariantCulture)] = factor;
                    _samples[int.Parse(spell, CultureInfo.InvariantCulture)] = 3;
                }
            }
        }
        catch (Exception e) when (e is IOException or System.Text.Json.JsonException)
        {
        }
    }

    private string DescribeSelf() =>
        string.Create(CultureInfo.InvariantCulture, $"AP {_apLeft} intel {Stat(15)} str {Stat(10)} chance {Stat(13)} agi {Stat(14)} power {Stat(25)}");
}
