using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Boss rules read off the game's own data (data/boss-mechanics.json) for bosses the other rule files got wrong. They take the place of
/// any other rule for that kind, as soon as the fighter is known (FightBot.BossRules.cs).
///   L'Éternel Conflit (6792): Bonraphin (6793) makes it invulnerable at range and Brâklotin (6794) in melee, as long as they live
///                         (Colère Bontarienne 20954, Haine Brâkmarienne 20964): they are killed first. Their own protections are fight states.
///                         At 20 % of its life it loses no more until Bonraphin took 10 ranged hits and Brâklotin 10 melee ones (FightBot.BossStacks.cs).
///   Dramak (3482): invulnerable for good until its Pantin (3483), beaten and then played by the character, opens it (FightBot.Puppet.cs).
/// </summary>
internal sealed partial class FightBot
{
    private static readonly Dictionary<long, MonsterRule> MoreRules = new()
    {
        [3482] = new MonsterRule("Dramak", false, false, false, 1, [3483], "noState:56"),
    };

    private static JsonElement Actions(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    /// <summary>Puts the rules above on the fighters of their kind.</summary>
    private void UseMoreRules()
    {
        foreach (var (fighter, kind) in _kindOf)
        {
            if (MoreRules.TryGetValue(kind, out var rule) && !ReferenceEquals(_ruleOf.GetValueOrDefault(fighter), rule))
            {
                _ruleOf[fighter] = rule;
            }
        }
    }
}
