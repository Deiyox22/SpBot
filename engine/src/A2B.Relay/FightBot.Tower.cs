namespace A2B.Relay;

/// <summary>
/// What the bot does and why, said in French for the control tower: the action under way, the plan of the turn with its done
/// steps first, the walk's cells and the cell the next spell aims at.
/// </summary>
internal sealed partial class FightBot
{
    private readonly List<BotHub.PlanStep> _turnDone = [];

    private void Tell(string doing, string why = "")
    {
        slot.Doing = doing;
        slot.Why = why;
    }

    /// <summary>A new turn: the old plan goes.</summary>
    private void TellTurnStart()
    {
        _turnDone.Clear();
        slot.Plan = [];
        slot.Aim = -1;
        Tell("Prépare son tour", $"{_apLeft} PA, {MpLeft} PM, tour {_round}");
    }

    private string MonsterAt(int cell)
    {
        var id = _monsters.FirstOrDefault(m => m.Value == cell).Key;
        return id != 0 && _kindOf.TryGetValue(id, out var kind) ? NamesOf([kind]) : $"la case {cell}";
    }

    private BotHub.PlanStep StepOf(SearchStep step, string state) => step.Cast is { } cast
        ? new BotHub.PlanStep($"{BotHub.SpellName(cast.Spell)} sur {MonsterAt(cast.Cell)}", $"{cast.Estimates.Count} monstre(s) touché(s) · ~{(long)cast.Score:N0} dégâts", state)
        : new BotHub.PlanStep($"Se placer case {step.Cell}", "déplacement", state);

    /// <summary>The searched turn: what is done, then the steps still to play, the first one under way.</summary>
    private void TellPlan(SearchState best)
    {
        var steps = new List<BotHub.PlanStep>(_turnDone);
        steps.AddRange(best.Steps.Select((s, i) => StepOf(s, i == 0 ? "now" : "next")));
        slot.Plan = steps;
        slot.Aim = best.Steps.FirstOrDefault(s => s.Cast is not null)?.Cast?.Cell ?? -1;
        var left = _monsters.Keys.Count(m => best.Hps.GetValueOrDefault(m, long.MaxValue / 4) > 0);
        var casts = best.Steps.Count(s => s.Cast is not null);
        Tell(best.Steps.Count > 0 ? StepOf(best.Steps[0], "now").Text : "Finit son tour",
            left == 0 ? $"Gagne le combat ce tour, en {casts} sort(s)." : $"{casts} sort(s) prévus ce tour ; {left} monstre(s) sur {_monsters.Count} resteront debout.");
    }

    /// <summary>A step of the turn was played.</summary>
    private void TellDone(SearchStep step) => _turnDone.Add(StepOf(step, "done"));

    /// <summary>The group the bot goes to fight, with what it knows of it.</summary>
    private void TellAttack(long group)
    {
        var sig = _groupSig.GetValueOrDefault(group, string.Empty);
        var (wins, losses) = _outcomes.GetValueOrDefault(sig);
        var names = NamesOf(KindsIn(sig));
        Tell($"Attaque le groupe : {(names.Length > 0 ? names : "monstres")}", wins + losses == 0 ? "Groupe jamais affronté." : $"Déjà {wins} victoire(s) et {losses} défaite(s) contre ce groupe.");
        slot.Plan = [];
    }
}
