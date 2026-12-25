using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Healing in a fight. Until 22 Dec the bot gave itself life only with the AP left after its attacks, and only with spells that do nothing else:
/// Mot Turbulent (a hit that heals its own team, +4,878 on Deixa when the player cast it on itself) and Twix's full heal were never used so.
/// Under the life chosen by the player (healLife, in %), a heal now comes before the attacks, unless this turn can win the fight; the steals are
/// then worth more than plain damage; and the AP left at the end of a turn go to whoever of the team is hurt.
/// The spells: data/alea-heals.json, from the game's tables (engine/tools/AleaData/heals.py).
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>A heal of more than half the life is kept for when it is really needed: its rest is long, and nothing heals its target for a while.</summary>
    private const double BigHealUnder = 0.35;
    private const double LeftoverUnder = 0.8;

    private sealed record HealSpell(int Ap, int Min, int Max, bool Los, bool Line, bool Diag, bool Boost, int Turn, int Target, int Rest, string States,
        bool Self, bool Team, double Flat, int El, int Part);

    private sealed record Hurt(long Id, int Cell, long Life, long Full, long Worn)
    {
        /// <summary>What can still be given back: a part of each loss never can.</summary>
        public long Missing => Math.Max(0, Full - Worn - Life);

        public double Share => Life / (double)Full;
    }

    private static readonly object HealLock = new();
    private static readonly Dictionary<string, Dictionary<int, Dictionary<int, HealSpell>>> HealBooks = [];

    /// <summary>What each spell really gave back, the first figures being only computed.</summary>
    private readonly Dictionary<int, double> _healSeen = [];

    /// <summary>The heals that gave nothing to a fighter in this fight (its lost life can no longer be given back).</summary>
    private readonly HashSet<(int Spell, long Target)> _healVain = [];

    /// <summary>The life each fighter lost for good in this fight ("permanentDamages").</summary>
    private readonly Dictionary<long, long> _worn = [];

    private Dictionary<int, Dictionary<int, HealSpell>> HealBook()
    {
        // By folder: each server has its own data.
        var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-heals.json");
        lock (HealLock)
        {
            if (HealBooks.TryGetValue(path, out var known))
            {
                return known;
            }

            var all = new Dictionary<int, Dictionary<int, HealSpell>>();
            try
            {
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllText(path));
                    foreach (var spell in document.RootElement.EnumerateObject())
                    {
                        all[int.Parse(spell.Name, CultureInfo.InvariantCulture)] = spell.Value.EnumerateObject().Where(g => !g.Value.GetProperty("free").GetBoolean())
                            .ToDictionary(g => int.Parse(g.Name, CultureInfo.InvariantCulture), g => Read(g.Value));
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                log($"table of heals not read: {e.Message}");
            }

            return HealBooks[path] = all;
        }

        static HealSpell Read(JsonElement g)
        {
            int I(string name) => (int)g.GetProperty(name).GetDouble();
            bool B(string name) => g.GetProperty(name).GetBoolean();
            return new(I("ap"), I("min"), I("max"), B("los"), B("line"), B("diag"), B("boost"), I("turn"), I("target"), I("rest"), g.GetProperty("states").GetString() ?? string.Empty,
                B("self"), B("team"), g.GetProperty("flat").GetDouble(), I("el"), I("part"));
        }
    }

    private long FullLife(long fighter) => fighter == _me
        ? Math.Max(_fullLife, (long)(Stat(0) + Stat(11)))
        : _fighterStats.TryGetValue(fighter, out var stats) ? stats.GetValueOrDefault(0).Total + stats.GetValueOrDefault(11).Total : 0;

    /// <summary>The character and its team (never a summon) under a share of their life, the worst first.</summary>
    private List<Hurt> HurtUnder(double share) =>
        [.. _allies.Where(a => a.Key > 0 && a.Key != _me).Select(a => new Hurt(a.Key, a.Value, _hp.GetValueOrDefault(a.Key), FullLife(a.Key), _worn.GetValueOrDefault(a.Key)))
            .Append(new Hurt(_me, _myCell, _hp.GetValueOrDefault(_me), FullLife(_me), _worn.GetValueOrDefault(_me)))
            .Where(h => h.Life > 0 && h.Full > 0 && h.Share < (h.Id == _me ? share : TeamShare(share)) && !Has(h.Id, "noHeal")).OrderBy(h => h.Share)];

    /// <summary>The life the character would like back now: 0 above the player's limit.</summary>
    private double LifeWanted()
    {
        var full = FullLife(_me);
        var life = _hp.GetValueOrDefault(_me);
        return slot.Settings.HealLife > 0 && life > 0 && full > 0 && life * 100 < slot.Settings.HealLife * full && !Has(_me, "noHeal") ? Math.Max(0, full - _worn.GetValueOrDefault(_me) - life) : 0;
    }

    /// <summary>What a cast gives back through its steals: half of what they take (58 taken, 29 back: Boomerang Perfide, 22 Dec).</summary>
    private static double LifeBack(SpellLevel level, double dealt, double wanted)
    {
        double all = 0, stolen = 0;
        foreach (var effect in level.Effects.Where(e => e.Element >= 0 && e.HitsEnemies))
        {
            var average = effect.Max <= 0 ? effect.Min : (effect.Min + effect.Max) / 2.0;
            all += average;
            stolen += effect.EffectId is (>= 91 and <= 95) or 2828 ? average : 0;
        }

        return all > 0 ? Math.Min(wanted, dealt * stolen / all / 2) : 0;
    }

    private double HealAmount(int spell, HealSpell level, Hurt who) =>
        (level.Part * who.Full / 100.0) + (level.Flat <= 0 ? 0 : _healSeen.GetValueOrDefault(spell, level.Flat * (100 + Stat(level.El switch { 2 => 15, 3 => 13, 4 => 14, _ => 10 })) / 100));

    /// <summary>The heal that gives the most life per AP to the one who needs it most, with the cell to cast it from.</summary>
    private (int Spell, HealSpell Level, Hurt Who, int From, double Amount)? BestHeal(List<Hurt> hurt, bool first)
    {
        // Leaving a cell beside an enemy costs AP and MP: the character then heals from where it stands.
        var held = _monsters.Values.Any(m => Distance(_myCell, m) <= 1);
        var depth = held ? new Dictionary<int, int> { [_myCell] = 0 } : Reach(_myCell, MpLeft).Depth;
        foreach (var who in hurt)
        {
            (int Spell, HealSpell Level, Hurt Who, int From, double Amount)? best = null;
            foreach (var (spell, grade) in _spells)
            {
                if (!HealBook().TryGetValue(spell, out var grades) || grades.Where(g => g.Key <= grade).OrderByDescending(g => g.Key).Select(g => g.Value).FirstOrDefault() is not { } level
                    || !(who.Id == _me ? level.Self && level.Min == 0 : level.Team) || _healVain.Contains((spell, who.Id)))
                {
                    continue;
                }

                var rule = slot.SpellRules.GetValueOrDefault(spell);
                var limit = rule is { MaxPerTurn: > 0 } ? rule.MaxPerTurn : level.Turn;
                var ap = slot.EffectiveAp(spell, level.Ap);
                if (rule is { Enabled: false } || ap > _apLeft || (limit > 0 && _castCount.GetValueOrDefault(spell) >= limit)
                    || (level.Target > 0 && _castCount.GetValueOrDefault(TargetKey(spell, who.Id)) >= level.Target)
                    || _cooldownUntil.GetValueOrDefault(spell) > _round || _stateRefused.Contains(spell) || _boostRefused.Contains(spell) || !StatesAllow(level.States)
                    || (level.Part >= 50 && who.Share >= BigHealUnder))
                {
                    continue;
                }

                var amount = Math.Min(who.Missing, HealAmount(spell, level, who));
                if (amount < who.Full * (first ? 0.08 : 0.04) || amount / Math.Max(1, ap) <= (best is { } b ? b.Amount / Math.Max(1, slot.EffectiveAp(b.Spell, b.Level.Ap)) : 0))
                {
                    continue;
                }

                var from = who.Id == _me ? _myCell : depth.Keys.Where(c => !_hazards.Contains(c) || c == _myCell).OrderBy(c => depth[c])
                    .FirstOrDefault(c => CanCast(c, who.Cell, level.Min, level.Max, level.Boost, level.Los, level.Line, level.Diag), -1);
                if (from >= 0)
                {
                    best = (spell, level, who, from, amount);
                }
            }

            if (best is not null)
            {
                return best;
            }
        }

        return null;
    }

    /// <summary>Whether the search sees every monster dead by the end of this turn: the best way not to lose more life.</summary>
    private bool WinsNow()
    {
        _threat.Clear();
        ReviveCounted();
        return Cleared(FindBest(_myCell, _apLeft, MpLeft, SearchBudgetMs / 2));
    }

    /// <summary>
    /// Before the attacks (<paramref name="first"/>), brings back whoever of the team is under the player's limit; after them, spends the AP left
    /// on whoever is hurt.
    /// </summary>
    private async Task HealAsync(bool first)
    {
        for (var casts = 0; casts < 3 && slot.Settings.HealLife > 0 && _inFight && _monsters.Count > 0 && _myCell >= 0 && !_diedThisFight; casts++)
        {
            var under = first ? slot.Settings.HealLife / 100.0 : Math.Max(LeftoverUnder, slot.Settings.HealLife / 100.0);
            if (HurtUnder(under) is not { Count: > 0 } hurt || BestHeal(hurt, first) is not { } heal)
            {
                return;
            }

            if (first && casts == 0 && WinsNow())
            {
                log($"HEAL not now: this turn can win the fight (life {heal.Who.Share * 100:0} %)");
                return;
            }

            if (heal.From != _myCell)
            {
                var (_, previous) = Reach(_myCell, MpLeft);
                var path = new List<int>();
                for (var c = heal.From; c != _myCell && previous.ContainsKey(c); c = previous[c])
                {
                    path.Add(c);
                }

                path.Reverse();
                if (path.Count == 0 || !await WalkAsync(path, (int)MpLeft) || _myCell != heal.From)
                {
                    return;
                }
            }

            var mine = heal.Who.Id == _me;
            log($"HEAL {BotHub.SpellName(heal.Spell)} ({heal.Spell}) on {(mine ? "itself" : $"its team ({heal.Who.Id})")} at {heal.Who.Share * 100:0} % of its life with {_apLeft} AP: about {heal.Amount:0} expected");
            var accepted = await CastAsync(heal.Spell, mine ? _myCell : heal.Who.Cell);
            if (!accepted)
            {
                _boostRefused.Add(heal.Spell);
                continue;
            }

            CountCast(_castCount, new CastPlan(heal.Spell, heal.Who.Cell, heal.Level.Ap, 0, [], heal.Who.Id));
            if (Math.Max(heal.Level.Rest, LevelOf(heal.Spell) is { } level ? Math.Max(level.Interval, level.GlobalCooldown) : 0) is var rest and > 0)
            {
                _cooldownUntil[heal.Spell] = _round + rest;
            }

            DrainFightEvents();
            var given = _hp.GetValueOrDefault(heal.Who.Id) - heal.Who.Life;
            log($"HEAL gave {given} life");
            if (given < heal.Who.Full * 0.02)
            {
                _healVain.Add((heal.Spell, heal.Who.Id));
            }
            else if (heal.Level.Part == 0 && given < heal.Who.Missing * 0.9)
            {
                // Not one cut short by the life left to give back: that is what the spell is worth.
                _healSeen[heal.Spell] = given;
            }
        }
    }
}
