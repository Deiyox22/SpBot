using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Before attacking a group (Zia): whether the fight can be won. Each monster's life and resistances come from the game
/// (data/&lt;game&gt;/alea-monster-stats.json, tools/ZiaData/monsters.py), the bot's damage from its own spells and characteristics, and
/// what each kind of monster deals a round from the fights seen (a guess from its level and strength until then). A group with a
/// monster the bot cannot hurt (Scarafeuille Bleu: 100 % Eau against a Chance Ecaflip), or that would take more life than there is,
/// is left alone.
/// </summary>
internal sealed partial class FightBot
{
    private readonly Dictionary<long, List<(long Kind, int Grade, long Level)>> _groupMembers = [];
    private readonly Dictionary<long, long> _oddsTaken = [];
    private readonly Dictionary<long, long> _oddsFighters = [];
    private readonly Dictionary<string, bool> _oddsSaid = [];
    private static Dictionary<long, int[][]>? _monsterStats;
    private Dictionary<long, (double PerRound, int Rounds)>? _monsterHits;

    private static Dictionary<long, int[][]> MonsterStats()
    {
        if (_monsterStats is null)
        {
            var found = new Dictionary<long, int[][]>();
            try
            {
                var path = Path.Combine(BotHub.DataDir, "alea-monster-stats.json");
                if (File.Exists(path))
                {
                    foreach (var (id, grades) in JsonSerializer.Deserialize<Dictionary<string, int[][]>>(File.ReadAllText(path)) ?? [])
                    {
                        found[long.Parse(id, System.Globalization.CultureInfo.InvariantCulture)] = grades;
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException)
            {
                Console.WriteLine($"odds: alea-monster-stats.json not read ({e.Message})");
            }

            _monsterStats = found;
        }

        return _monsterStats;
    }

    private string HitsPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "monster-hits.json");

    /// <summary>What each kind of monster was seen to deal a round to the character (an average over the rounds seen).</summary>
    private Dictionary<long, (double PerRound, int Rounds)> MonsterHits()
    {
        if (_monsterHits is null)
        {
            _monsterHits = [];
            try
            {
                if (File.Exists(HitsPath))
                {
                    foreach (var (id, v) in JsonSerializer.Deserialize<Dictionary<string, double[]>>(File.ReadAllText(HitsPath)) ?? [])
                    {
                        _monsterHits[long.Parse(id, System.Globalization.CultureInfo.InvariantCulture)] = (v[0], (int)v[1]);
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException)
            {
                log($"odds: monster-hits.json not read ({e.Message})");
            }
        }

        return _monsterHits;
    }

    private void NoteHitOnMe(long source, long loss)
    {
        if (_kindOf.TryGetValue(source, out var kind) && loss > 0)
        {
            _oddsTaken[kind] = _oddsTaken.GetValueOrDefault(kind) + loss;
        }
    }

    private void NoteRoundForOdds()
    {
        if (_round != 1)
        {
            return;
        }

        _oddsTaken.Clear();
        _oddsFighters.Clear();
        foreach (var monster in _monsters.Keys)
        {
            if (_kindOf.TryGetValue(monster, out var kind))
            {
                _oddsFighters[kind] = _oddsFighters.GetValueOrDefault(kind) + 1;
            }
        }
    }

    /// <summary>At the end of a fight: what each kind dealt a round, folded into what was known (the last fights weigh more).</summary>
    private void NoteFightForOdds()
    {
        if (!Zia || _round < 1 || _oddsFighters.Count == 0)
        {
            return;
        }

        var hits = MonsterHits();
        foreach (var (kind, count) in _oddsFighters)
        {
            var perRound = _oddsTaken.GetValueOrDefault(kind) / (double)(count * _round);
            var (known, rounds) = hits.GetValueOrDefault(kind);
            var weight = Math.Min(rounds, 8);
            hits[kind] = (((known * weight) + (perRound * _round)) / (weight + _round), rounds + _round);
        }

        _oddsFighters.Clear();
        _oddsTaken.Clear();
        SaveNet();
        try
        {
            File.WriteAllText(HitsPath, JsonSerializer.Serialize(hits.ToDictionary(h => h.Key.ToString(System.Globalization.CultureInfo.InvariantCulture), h => new[] { Math.Round(h.Value.PerRound, 1), h.Value.Rounds })));
        }
        catch (IOException e)
        {
            log($"odds: monster-hits.json not written ({e.Message})");
        }
    }

    /// <summary>The damage of the best spell on a monster in one round, with its resistances (Terre, Eau, Air, Feu, Neutre).</summary>
    /// <summary>A characteristic out of a fight: the character sheet (gear included), else the last fight's figures.</summary>
    private double OddsStat(int id) => slot.Sheet.TryGetValue(id, out var v) ? v[0] + v[1] + v[2] : Stat(id);

    /// <summary>
    /// A round's damage on one monster: Single, the best spell aimed at it; Area, the best spell with an area, counted on every monster
    /// it is likely to catch (a wide area such as Tout ou rien's catches most of a group: 4 of 5 on 19 Dec, 16:00).
    /// </summary>
    /// <summary>One cast's damage on one monster by the spell's figures (the bot's characteristics, the monster's resistances).</summary>
    private double FormulaHit(SpellLevel level, int[] grade)
    {
        double hit = 0;
        foreach (var effect in level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies && !e.TargetMask.Contains('*')))
        {
            var average = effect.Max <= 0 ? effect.Min : (effect.Min + effect.Max) / 2.0;
            var stat = effect.Element switch { 2 => OddsStat(15), 3 => OddsStat(13), 4 => OddsStat(14), 5 => new[] { 10, 13, 14, 15 }.Max(OddsStat), _ => OddsStat(10) };
            var resist = grade[3 + ResistIndex(effect.Element == 5 ? BestElement() : effect.Element)];
            hit += ((average * (100 + stat + OddsStat(25)) / 100) + OddsStat(16)) * Math.Max(0, 1 - (resist / 100.0));
        }

        return hit;
    }

    private (double Single, double Area) RoundDamage(int[] grade)
    {
        var ap = (int)OddsStat(1);
        double best = 0, area = 0;
        foreach (var spell in _spells.Keys.Where(s => s != CaptureSpell && slot.SpellRules.GetValueOrDefault(s) is not { Enabled: false }))
        {
            if (LevelOf(spell) is not { HitsEnemies: true, Ap: > 0 } level || level.Ap > ap)
            {
                continue;
            }

            var hit = FormulaHit(level, grade);
            var casts = Math.Min(ap / level.Ap, level.MaxPerTurn > 0 ? level.MaxPerTurn : 3);
            var round = hit * casts * OddsFactor(spell) * NetFactor(spell);
            best = Math.Max(best, round);
            var radius = level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies).Select(e => e.Radius).DefaultIfEmpty(0).Max();
            if (radius > 0)
            {
                area = Math.Max(area, round * (radius >= 3 ? 0.75 : 0.45));
            }
        }

        return (best, area);
    }

    /// <summary>
    /// Whether the group can be beaten: every monster can be hurt, and killing them one by one (the quickest first) costs less than
    /// 80 % of the life there is. Said once in the journal for each group and outcome.
    /// </summary>
    private bool CanWin(long group)
    {
        // Nothing to judge with (no spells or characteristics known yet): attacked as before.
        if (slot.Settings.Risk <= 0 || !_groupMembers.TryGetValue(group, out var members) || members.Count == 0 || _spells.Count == 0 || _lifeMax <= 0 || OddsStat(1) <= 0)
        {
            return true;
        }

        var stats = MonsterStats();
        var hits = MonsterHits();
        var team = 1 + Heroes;
        var foes = new List<(string Name, double Life, double Single, double Area, double Hits)>();
        foreach (var (kind, grade, level) in members)
        {
            if (!stats.TryGetValue(kind, out var grades) || grades.Length == 0)
            {
                return true;
            }

            var g = grades[Math.Clamp(grade - 1, 0, grades.Length - 1)];
            var (single, area) = RoundDamage(g);
            var name = NamesOf([kind]);
            if (single * team < g[1] * 0.02)
            {
                return Say(group, false, $"{name} ne peut pas être blessé par les sorts autorisés (résistances {g[3]}/{g[4]}/{g[5]}/{g[6]}/{g[7]} % Terre/Eau/Air/Feu/Neutre)");
            }

            // A kind never met: a round of its level and strength. What was seen counts, but never below 35 % of that guess: the rounds
            // it stood far away make it look weaker than it is (19 Dec, 16:00: Scarafeuille Rouge "0.4 a round" over the fights seen,
            // 35 to 52 a hit in the one that killed; the guess for it is 74).
            var guess = g[0] * 1.3 * (1 + (g[8] / 100.0));
            var perRound = hits.TryGetValue(kind, out var seen) && seen.Rounds >= 3 ? Math.Max(seen.PerRound, guess * 0.35) : guess * 0.6;
            foes.Add((name, g[1], single * team, area * team, perRound / team));
        }

        // Round by round: the bot plays first, either on the monster it kills the quickest or with its area on all of them, whichever
        // takes off the most life; then every monster still standing hits.
        double taken = 0;
        var rounds = 0;
        var life = foes.Select(f => f.Life).ToArray();
        while (life.Any(l => l > 0) && rounds < 30)
        {
            rounds++;
            var alive = Enumerable.Range(0, foes.Count).Where(i => life[i] > 0).ToList();
            var focus = alive.MinBy(i => life[i] / foes[i].Single);
            var byArea = alive.Sum(i => Math.Min(life[i], foes[i].Area));
            if (byArea > Math.Min(life[focus], foes[focus].Single))
            {
                foreach (var i in alive)
                {
                    life[i] -= foes[i].Area;
                }
            }
            else
            {
                life[focus] -= foes[focus].Single;
            }

            taken += Enumerable.Range(0, foes.Count).Where(i => life[i] > 0).Sum(i => foes[i].Hits);
        }

        var mine = Math.Max(1, LifeNow > 0 ? LifeNow : _lifeMax);
        var why = $"{foes.Count} monstre(s) en ~{rounds} tour(s), ~{taken:0} PV perdus sur {mine}";
        // The share of its life the player lets it risk (Prudent 40 %, Normal 60 %, Audacieux 80 %); longer fights for the bolder.
        var risk = Math.Clamp(slot.Settings.Risk, 1, 100) / 100.0;
        return taken < mine * risk && rounds <= 8 + (risk * 8) ? Say(group, true, why) : Say(group, false, why);
    }

    private bool Say(long group, bool win, string why)
    {
        var key = _groupSig.GetValueOrDefault(group, string.Empty) + win;
        if (_oddsSaid.TryAdd(key, win))
        {
            log($"ODDS group {_groupSig.GetValueOrDefault(group, group.ToString(System.Globalization.CultureInfo.InvariantCulture))}: {(win ? "can win" : "left alone")}, {why}");
            if (!win)
            {
                Tell("Groupe évité", "Combat jugé perdu d'avance : " + why);
            }
        }

        return win;
    }
}
