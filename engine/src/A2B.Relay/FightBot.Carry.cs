namespace A2B.Relay;

/// <summary>
/// The character has someone in its arms (state Porteur). The game then refuses every spell but the one that throws. On 22 Dec, 12:31 (Maître des
/// Pantins), a monster ended up in Deixa's arms between two of its turns: 20 spells refused one after the other ("Impossible dans votre état
/// actuel") until the end of the turn. The load is now thrown first; without a spell for that, nothing is asked of the server.
/// </summary>
internal sealed partial class FightBot
{
    private const int CarrierState = 3;
    private const int RefusalsInRow = 4;

    /// <summary>The spells the game allows with someone in the arms (criterion "HS=3", effect 51) and how far they throw.</summary>
    private static readonly Dictionary<int, int> ThrowSpells = new() { [7632] = 6, [12787] = 4, [12788] = 4, [12793] = 4, [12808] = 4, [12810] = 4, [12811] = 5, [12823] = 5 };

    /// <summary>The spells refused one after the other because of the character's state, none landing in between.</summary>
    private int _stateRefusedInRow;

    private bool Carrying => HasState(_me, CarrierState);

    /// <summary>Whether the game would refuse the spell because of the load. Only seen on Alea: elsewhere the server's first answers tell.</summary>
    private bool ArmsFull(int spell) => !Zia && Carrying && !ThrowSpells.ContainsKey(spell);

    /// <summary>No other spell is asked for this turn.</summary>
    private void NoMoreSpells(string why)
    {
        _stateRefused.UnionWith(_spells.Keys);
        log($"no more spells this turn: {why}");
    }

    private void SpellRefusedByState()
    {
        if (++_stateRefusedInRow == RefusalsInRow)
        {
            NoMoreSpells($"{RefusalsInRow} refused in a row in the character's present state");
        }
    }

    /// <summary>Throws whoever is in the character's arms, so that it can cast again: an enemy away from the team and near the others, a friend away from them.</summary>
    private async Task PutDownAsync()
    {
        if (!_inFight || _myCell < 0 || !Carrying)
        {
            return;
        }

        var foe = _monsters.Where(m => m.Value == _myCell).Select(m => m.Key).FirstOrDefault();
        var friend = _allies.Where(a => a.Key != _me && a.Value == _myCell).Select(a => a.Key).FirstOrDefault();
        var floor = WalkableNow();
        var others = _monsters.Where(m => m.Key != foe).Select(m => m.Value).ToList();
        var team = _allies.Where(a => a.Key != friend && a.Key != _me).Select(a => a.Value).Append(_myCell).ToList();
        double Worth(int cell) => foe == 0 && friend != 0
            ? (others.Count > 0 ? others.Min(o => Distance(o, cell)) : 0) - (_hazards.Contains(cell) ? 50 : 0)
            : (2 * Math.Min(4, team.Min(t => Distance(t, cell)))) - (others.Count > 0 ? 0.5 * others.Min(o => Distance(o, cell)) : 0);

        foreach (var (spell, range) in ThrowSpells.Where(t => _spells.ContainsKey(t.Key) && !_stateRefused.Contains(t.Key) && slot.SpellRules.GetValueOrDefault(t.Key) is not { Enabled: false }))
        {
            var cells = Enumerable.Range(0, 560).Where(c => FreeCell(c, floor) && InLine(_myCell, c) && Distance(_myCell, c) is >= 1 and var far && far <= range).OrderByDescending(Worth).Take(4).ToList();
            foreach (var cell in cells)
            {
                if (_apLeft < 1 || !_inFight || !Carrying)
                {
                    break;
                }

                log($"CARRY {(foe != 0 ? foe : friend)} is in its arms: thrown at {cell} to be able to cast");
                if (await CastAsync(spell, cell))
                {
                    DrainFightEvents();
                    break;
                }
            }

            if (!Carrying)
            {
                return;
            }
        }

        if (!Zia)
        {
            NoMoreSpells("someone is in its arms and could not be thrown");
        }
    }
}
