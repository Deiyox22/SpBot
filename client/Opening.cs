using static SpBot.Client.Link;

namespace SpBot.Client;

/// <summary>
/// The bosses opened by blows that take no life, or by a death at the right place, from the game's data and Deixa's lost fights of 22 to 24 Dec:
/// L'Éternel Conflit's two counters, Grolloum's Zombi, Croqueleur's Pépites. What is guessed: Croqueleur's life (he never played in a recorded
/// fight), the whole of Tal Kasha's curse beyond its texts (she never played either: her life, when the dead come back), that a hit without loss counts on the diablotins (seen for hits from afar only), and how many cells a push moves.
/// </summary>
internal static class Opening
{
    public const int Conflict = 6792, Bonraphin = 6793, Braklotin = 6794, Nightmare = 6804, Grolloum = 2942, Croqueleur = 5664, Nugget = 5665, Zombi = 74, Kasha = 4744, KashaGlyph = 8145;

    public static readonly int[] Bosses = [Conflict, Grolloum, Croqueleur, Kasha, .. Grounds.Bosses, Klime.Boss];

    public static bool Brought(int kind) => kind is Bonraphin or Braklotin or Nightmare or Nugget || Grounds.Brought(kind);
}

internal sealed partial class Game
{
    private readonly Dictionary<int, int> _back = [];
    private readonly Dictionary<long, int> _leaves = [];
    private readonly Dictionary<int, int> _rage = [];
    private (int Kind, int Life)? _lastDead;
    private int _colere, _haine, _armor, _armorTurns, _cycle, _phase;
    private long _openFor, _offUid;

    /// <summary>Tal Kasha: the glyph of each monster come back, the monsters whose glyph has served, and how many did.</summary>
    private readonly Dictionary<long, (int Id, int Cell)> _curse = [];
    private readonly HashSet<long> _served = [];

    /// <summary>Her turn begins: on a glyph not used yet she goes one step on; the third takes her invulnerability. Then the dead come back.</summary>
    private void KashaActs(Fighter queen)
    {
        if (!_states.ContainsKey((queen.Id, 56)))
        {
            return;
        }

        foreach (var (who, glyph) in _curse.Where(c => c.Value.Cell == queen.Cell).ToList())
        {
            _curse.Remove(who);
            Unmark(_fighters.First(f => f.Id == who), glyph.Id);
            _served.Add(who);
            Note($"Tal Kasha commence son tour sur un glyphe : {_served.Count} sur 3.", "good");
            if (_served.Count < 3)
            {
                Put(queen, queen, 492 + _served.Count, -1000);
            }
            else
            {
                Take(queen, 56);
                Note("Tal Kasha n'est plus invulnérable.", "good");
                return;
            }
        }

        foreach (var dead in _fighters.Where(f => !f.Mine && !f.Alive && f.Summoner == 0 && On(f.Cell) is null).ToList())
        {
            dead.Life = Math.Max(1, dead.LifeMax / 2);
            Tell("GameActionFightSummonMessage", ("actionId", 780L), ("sourceId", (double)queen.Id), ("summons", new List<object?> { Picture(dead) }));
            Tell("GameFightShowFighterMessage", ("informations", Picture(dead)));
            Note($"Tal Kasha ranime {dead.Name}.", "foe");
            if (!_served.Contains(dead.Id))
            {
                _curse[dead.Id] = (++_glyphId, dead.Cell);
                Mark(dead, _glyphId, Opening.KashaGlyph, [dead.Cell]);
            }
        }
    }

    private void OpeningPassives()
    {
        _back.Clear();
        _leaves.Clear();
        _rage.Clear();
        _lastDead = null;
        (_colere, _haine, _armor, _armorTurns, _cycle, _phase, _openFor) = (0, 0, 0, 0, 0, 0, 0);
        if (Here(Opening.Conflict) is { } war)
        {
            Diablotin(war, Opening.Bonraphin);
            Diablotin(war, Opening.Braklotin);
        }

        _curse.Clear();
        _served.Clear();
        if (Here(Opening.Kasha) is { } queen)
        {
            Put(queen, queen, 56, -1000);
        }

        if (Here(Opening.Grolloum) is { } rock)
        {
            Put(rock, rock, 56, -1000);
        }

        if (Here(Opening.Croqueleur) is { } cake)
        {
            Put(cake, cake, 56, -1000);
            Put(cake, cake, 1088, -1000);
        }

        GroundPassives();
    }

    private void Diablotin(Fighter war, int kind)
    {
        if (Summon(war, kind, 11830) is { } one)
        {
            var good = kind == Opening.Bonraphin;
            Put(one, one, good ? 375 : 376, -1000);
            Put(one, war, good ? 2608 : 2619, -1000);
        }
    }

    /// <summary>One more on a counter of the boss, whose state goes from one level to the next.</summary>
    private void Fill(Fighter war, bool good)
    {
        _rage[good ? Opening.Bonraphin : Opening.Braklotin] = _rage.GetValueOrDefault(good ? Opening.Bonraphin : Opening.Braklotin) + 1;
        ref var count = ref good ? ref _colere : ref _haine;
        if (count >= 10)
        {
            return;
        }

        var first = good ? 2609 : 2620;
        if (count > 0)
        {
            Take(war, first + count - 1);
        }

        Put(war, war, first + count++, -1000);
        Note($"L'Éternel Conflit : Colère {_colere}, Haine {_haine}.", "good");
    }

    /// <summary>What a character's hit is worth on these bosses, given what it would be.</summary>
    private int OpeningWithstood(Fighter hero, Fighter hit, int amount)
    {
        var far = World.Far(hero.Cell, hit.Cell) > 1;
        if ((Has(hit, 376) && !far) || (hit.Kind!.Id == Opening.Conflict && ((far && Has(hit, 2608)) || (!far && Has(hit, 2619)))))
        {
            return 0;
        }

        if (hit.Kind!.Id == Opening.Conflict && !Has(hit, 2699))
        {
            return Math.Max(0, Math.Min(amount, hit.Life - (hit.LifeMax / 5)));
        }

        if (hit.Kind.Id == Opening.Conflict && _armor > 0)
        {
            var held = Math.Min(_armor, amount);
            _armor -= held;
            return amount - held;
        }

        return amount;
    }

    private void OpeningAnswer(Fighter hero, Fighter hit, HashSet<int> elements)
    {
        var kind = hit.Kind!.Id;
        if (kind is Opening.Bonraphin or Opening.Braklotin && Here(Opening.Conflict) is { } war)
        {
            var good = kind == Opening.Bonraphin;
            if (World.Far(hero.Cell, hit.Cell) > 1 == good)
            {
                Fill(war, good);
            }

            if (!hit.Alive)
            {
                Gone(war, kind);
                if (Here(Opening.Nightmare) is null && Summon(war, Opening.Nightmare, 17000) is { } bad)
                {
                    _leaves[bad.Id] = 1;
                }
            }
        }
        else if (kind == Opening.Croqueleur && hit.Alive && elements.Contains(new[] { 2, 4, 3, 1 }[_phase]) && Here(Opening.Nugget) is null)
        {
            Put(hit, hit, 1142 + _phase, 1);
        }
        else if (kind == Opening.Nugget && !hit.Alive && Here(Opening.Croqueleur) is { } cake)
        {
            Take(cake, 1088 + _phase++);
            Note($"Pépite tuée : Croqueleur passe à la phase {_phase + 1}.", "good");
            Hurt(hero, cake, _phase == 4 ? cake.Life : Math.Min(cake.Life - 1, cake.LifeMax / 4), "Pépite");
            if (cake.Alive)
            {
                Put(cake, cake, 1088 + _phase, -1000);
            }
        }

        if (!hit.Alive && _curse.Remove(hit.Id, out var gone))
        {
            Unmark(hit, gone.Id);
        }

        if (!hit.Alive && Here(Opening.Grolloum) is { } rock && hit != rock)
        {
            if (Has(hit, Opening.Zombi) && World.Far(hit.Cell, rock.Cell) == 1)
            {
                Take(rock, 56);
                _states.Remove((rock.Id, 56));
                (_openFor, _offUid) = (hero.Id, ++_uid);
                Note("Le Zombi meurt à côté de Grolloum : il peut être blessé.", "good");
            }
            else if (Has(hit, Opening.Zombi))
            {
                Note($"Le Zombi meurt à {World.Far(hit.Cell, rock.Cell)} cases de Grolloum : rien ne change.", "bad");
            }

            _lastDead = (kind, hit.LifeMax > 0 && !Has(hit, Opening.Zombi) ? hit.LifeMax : _lastDead?.Life ?? hit.LifeMax);
        }
    }

    /// <summary>
    /// The boss' two fists do 20 more basic damage for each point its counters took since the last death of that diablotin (spells 20962 and
    /// 20967, taken off by 20957 and 20971), in % of what was measured, taken as five points.
    /// </summary>
    private int Rage(Fighter foe, int spell) => foe.Kind!.Id != Opening.Conflict ? 100 : spell switch
    {
        20910 => (50 + (20 * _rage.GetValueOrDefault(Opening.Bonraphin))) * 100 / 150,
        20909 => (90 + (20 * _rage.GetValueOrDefault(Opening.Braklotin))) * 100 / 190,
        _ => 100,
    };

    private void Gone(Fighter war, int kind)
    {
        Take(war, kind == Opening.Bonraphin ? 2608 : 2619);
        _back[kind] = 2;
        _rage.Remove(kind);
    }

    /// <summary>A push moves these; the others keep to their place, as before.</summary>
    private static bool Movable(Fighter hit) => hit.Kind!.Id is Opening.Grolloum or Opening.Croqueleur or Opening.Kasha or Grounds.Sphincter or Grounds.Korriandre || Grounds.Brought(hit.Kind!.Id);

    private void Nudged(Fighter hero, Fighter hit, int by)
    {
        var from = hit.Cell;
        Pushed(hero, hit, by);
        if (from != hit.Cell)
        {
            GroundMoved(hit);
        }

        if (from != hit.Cell && hit.Kind!.Id == Opening.Croqueleur && Has(hit, 1142 + _phase) && Here(Opening.Nugget) is null)
        {
            Take(hit, 1142 + _phase);
            if (Summon(hit, Opening.Nugget, hit.LifeMax * new[] { 25, 35, 45, 55 }[_phase] / 100) is { } nugget)
            {
                _leaves[nugget.Id] = _phase == 0 ? 1 : 2;
                if (_phase == 0)
                {
                    Put(nugget, nugget, 375, -1000);
                }
            }
        }
    }

    private void OpeningActs(Fighter foe)
    {
        GroundActs(foe);
        switch (foe.Kind!.Id)
        {
            case Opening.Conflict:
                _armorTurns = Math.Max(0, _armorTurns - 1);
                _armor = _armorTurns == 0 ? 0 : _armor;
                if (_colere >= 10 && _haine >= 10 && !Has(foe, 2699))
                {
                    foreach (var kind in new[] { Opening.Bonraphin, Opening.Braklotin })
                    {
                        if (Here(kind) is { } one)
                        {
                            Fall(one, foe);
                            Gone(foe, kind);
                        }
                    }

                    Put(foe, foe, 2699, -1000);
                    (_armor, _armorTurns) = (9000, 3);
                    Note("Les deux compteurs sont pleins : L'Éternel Conflit peut être achevé.", "good");
                    break;
                }

                foreach (var kind in _back.Keys.ToList())
                {
                    if (--_back[kind] <= 0)
                    {
                        _back.Remove(kind);
                        Diablotin(foe, kind);
                    }
                }

                break;
            case Opening.Kasha:
                KashaActs(foe);
                break;
            case Opening.Bonraphin or Opening.Braklotin when Here(Opening.Conflict) is { } war:
                Fill(war, foe.Kind.Id == Opening.Bonraphin);
                break;
            case Opening.Grolloum when _cycle++ % 2 == 0 && _lastDead is { } dead:
                if (Summon(foe, dead.Kind, Math.Max(1, dead.Life / 4)) is { } zombi)
                {
                    // Where he put it in the recorded fights: 5 to 10 cells away.
                    var spots = Enumerable.Range(0, World.Cells).Where(c => _floor[c] && On(c) is null && World.Far(c, foe.Cell) is >= 5 and <= 10).ToList();
                    if (spots.Count > 0)
                    {
                        var from = zombi.Cell;
                        zombi.Cell = spots[_dice.Next(spots.Count)];
                        Tell("GameActionFightTeleportOnSameMapMessage", ("actionId", 4L), ("sourceId", (double)foe.Id), ("targetId", (double)zombi.Id), ("cellId", (long)zombi.Cell));
                    }

                    Put(foe, zombi, Opening.Zombi, -1000);
                    _lastDead = null;
                }

                break;
        }

        if (_leaves.TryGetValue(foe.Id, out var left) && left <= 0)
        {
            _leaves.Remove(foe.Id);
            Fall(foe, foe);
            Note($"{foe.Name} s'en va.", "foe");
        }
        else if (_leaves.ContainsKey(foe.Id))
        {
            _leaves[foe.Id]--;
        }
    }

    /// <summary>Grolloum closes again when the turn of the character that opened him comes back.</summary>
    private void OpeningTurn(Fighter hero)
    {
        if (_openFor == hero.Id && Here(Opening.Grolloum) is { } rock)
        {
            _openFor = 0;
            Put(rock, rock, 56, -1000);
        }
    }
}
