namespace A2B.Relay;

/// <summary>
/// "feed": { "need": 4 } — a monster no blow hurts, that dies of what it eats: the Poupée Affamée (130 % resistances) kills each summon beside
/// it (Coupe-faim, 1 AP) and gains 1 AP for 4 turns; with 8 of them it casts Digestion Explosive, which hurts the whole team and kills it.
/// On 24 December (15:28) the bot had struck it for 96 rounds; the player gave it four summons in two rounds and it blew up at its next turn.
/// </summary>
internal sealed partial class FightBot
{
    /// <summary>Once nothing else can be hurt: every summon the character has, beside the monster, else as near as the spell allows.</summary>
    private async Task FeedAsync(long boss, string name, System.Text.Json.JsonElement actions)
    {
        if (Part(actions, "feed") is null || !OutOfHarm(boss) || _monsters.Keys.Any(m => m != boss && CanHurtNow(m)))
        {
            return;
        }

        var before = _apLeft;
        await SummonAsync(boss, name, near: true);
        if (_inFight && _monsters.ContainsKey(boss) && MySpellsOfKind("summon", l => !l.Static).Any(s => s.Spell != Lantern))
        {
            // It walks up to them.
            await SummonAsync(boss, $"{name} (not beside it)", near: false);
        }

        if (_apLeft < before)
        {
            Tell($"Nourrit la {name}", $"Il lui faut {Long(Part(actions, "feed")!.Value, "need")} invocations pour exploser");
        }
    }
}
