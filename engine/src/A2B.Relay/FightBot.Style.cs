namespace A2B.Relay;

/// <summary>
/// How the player wants this character to fight (Comportement, « Style de combat »): the risk it takes, the distance it keeps, whether it
/// finishes monsters off or spreads its damage, how early it heals its team, and which monsters and spells come first or last. Each setting
/// weighs on the marks the search gives (FightBot.Search.cs); at its middle value it changes nothing. A boss' own mechanics stay above them.
/// </summary>
internal sealed partial class FightBot
{
    private const double WantedFirst = 5;
    private const double WantedLast = 0.3;

    /// <summary>1 at 50, 4 at 100, a quarter at 0.</summary>
    private static double Weigh(int setting) => Math.Pow(2, (setting - 50) / 25.0);

    /// <summary>What the blows to come weigh: less for who takes risks.</summary>
    private double RiskFactor => Weigh(100 - slot.Settings.FightRisk);

    private double KillFactor => Weigh(slot.Settings.FightFinish);

    private int WantedRange => slot.Settings.FightRange;

    /// <summary>What each cell away from the distance the player wants costs.</summary>
    private double OffRange(int nearest) => 600.0 * Math.Abs(nearest - WantedRange);

    /// <summary>The player wants this character beside the monsters.</summary>
    private bool WantsClose => WantedRange is 1 or 2 || _mustClose;

    /// <summary>A hit on a monster already hurt is worth up to half more to who finishes off, up to half less to who spreads.</summary>
    private double FocusFactor(long monster, long life)
    {
        var focus = (slot.Settings.FightFinish - 50) / 50.0;
        return focus == 0 || !_hpFull.TryGetValue(monster, out var full) || full <= 0 ? 1 : 1 + (0.5 * focus * (1 - Math.Clamp(life / (double)full, 0, 1)));
    }

    /// <summary>The player's order of targets, by kind of monster. While a boss' mechanic names what must fall first, only that counts.</summary>
    private double PlayerTarget(long kind)
    {
        var (first, last) = (slot.Settings.FightFirst.Contains((int)kind), slot.Settings.FightLast.Contains((int)kind));
        if (!first && !last)
        {
            return 1;
        }

        var asked = _monsters.Keys.SelectMany(m => _ruleOf.GetValueOrDefault(m)?.KillFirst ?? []).ToHashSet();
        return _monsters.Keys.Any(m => asked.Contains((int)_kindOf.GetValueOrDefault(m))) ? 1 : first ? WantedFirst : WantedLast;
    }

    /// <summary>A spell the player prefers, or keeps for when nothing else does as well.</summary>
    private double SpellWish(int spell) => slot.SpellRules.GetValueOrDefault(spell)?.Wish switch { > 0 => 1.5, < 0 => 0.3, _ => 1 };

    /// <summary>Under which share of its life a team-mate is healed: the player's limit for the character, sooner or later.</summary>
    private double TeamShare(double share) => slot.Settings.FightSupport == 0 ? 0 : slot.Settings.FightSupport == 50 ? share : Math.Min(0.95, share * Math.Pow(2, (slot.Settings.FightSupport - 50) / 50.0));
}
