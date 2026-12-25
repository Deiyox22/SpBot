namespace A2B.Relay;

/// <summary>
/// The fight's challenges the bot can keep without changing how it fights: the turn search counts a broken rule as a heavy loss (less than
/// winning the fight, which always comes first). When the challenges keep the bot from casting for two turns in a row, it drops them.
/// Names and rules from the client's Challenges.d2o.
/// </summary>
internal sealed partial class FightBot
{
    private const double ChallengeCost = 20000;

    private static readonly Dictionary<int, string> Followed = new()
    {
        [2] = "Statue",
        [3] = "Premier",
        [4] = "Dernier",
        [11] = "Mystique",
        [31] = "Focus",
        [32] = "Élitiste",
        [37] = "Collant",
        [38] = "Blitzkrieg",
        [39] = "Anachorète",
        [40] = "Pusillanime",
    };

    // The challenges of the fight under way that the bot keeps, with their target (0 for none).
    private readonly Dictionary<int, long> _challenges = [];
    private readonly Dictionary<long, long> _hpFull = [];
    private int _turnStartCell = -1;
    private int _idleTurns;

    private bool Keeps(int challenge) => _challenges.ContainsKey(challenge);

    private void TrackChallenges(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _challenges.Clear();
                _hpFull.Clear();
                _idleTurns = 0;
                break;
            case "ChallengeInfoMessage":
            {
                var id = (int)ToLong(fields["challengeId"]);
                var target = ToLong(fields["targetId"]);
                if (!slot.Settings.Challenges)
                {
                    log($"challenge {id}: not followed (switched off)");
                }
                else if (Followed.TryGetValue(id, out var label))
                {
                    _challenges[id] = target;
                    log($"challenge {id} ({label}) followed" + (target != 0 ? $", target {target}" : string.Empty));
                }
                else
                {
                    log($"challenge {id}: not one the bot knows how to keep");
                }

                break;
            }

            case "ChallengeTargetUpdateMessage":
            {
                var id = (int)ToLong(fields["challengeId"]);
                if (_challenges.ContainsKey(id))
                {
                    _challenges[id] = ToLong(fields["targetId"]);
                }

                break;
            }

            case "ChallengeResultMessage":
            {
                var id = (int)ToLong(fields["challengeId"]);
                var success = fields["success"] is true;
                if (_challenges.Remove(id) || Followed.ContainsKey(id))
                {
                    log($"challenge {id} ({Followed.GetValueOrDefault(id, "?")}) {(success ? "won" : "lost")}");
                }

                break;
            }
        }
    }

    /// <summary>Notes the life a fighter starts with, to know later which monsters were already hit.</summary>
    private void NoteFullLife(long fighter, long hp)
    {
        if (hp > _hpFull.GetValueOrDefault(fighter))
        {
            _hpFull[fighter] = hp;
        }
    }

    /// <summary>At the start of the bot's turn: where it stands (Statue).</summary>
    private void StartChallengeTurn() => _turnStartCell = _myCell;

    /// <summary>At the end of the bot's turn: two turns in a row without a cast and the challenges are dropped, so the fight goes on.</summary>
    private void EndChallengeTurn(int landed)
    {
        if (_challenges.Count == 0)
        {
            return;
        }

        _idleTurns = landed > 0 ? 0 : _idleTurns + 1;
        if (_idleTurns >= 2)
        {
            log($"challenges dropped: no cast for two turns while keeping {string.Join(", ", _challenges.Keys.Select(c => Followed.GetValueOrDefault(c, c.ToString(System.Globalization.CultureInfo.InvariantCulture))))}");
            _challenges.Clear();
        }
    }

    /// <summary>Statue: the character may not walk at all (it ends where it began).</summary>
    private long ChallengeMp(long mp) => Keeps(2) || _stay ? 0 : mp;

    /// <summary>Mystique: spells only, never the weapon (spell 0).</summary>
    private bool ChallengeAllows(CastPlan plan) => !(Keeps(11) && plan.Spell == 0);

    /// <summary>
    /// How many rules on kills and hits a sequence breaks, its casts replayed in order: Premier, Dernier, Élitiste, Focus, Blitzkrieg.
    /// </summary>
    private double OrderCost(SearchState state)
    {
        if (_challenges.Count == 0)
        {
            return 0;
        }

        var hps = new Dictionary<long, long>(_monsters.Keys.ToDictionary(m => m, m => _hp.GetValueOrDefault(m, long.MaxValue / 4)));
        bool Alive(long m) => hps.GetValueOrDefault(m) > 0;
        var engaged = _monsters.Keys.Where(m => Alive(m) && _hpFull.TryGetValue(m, out var full) && hps[m] < full).ToHashSet();
        var broken = 0;
        foreach (var plan in state.Steps.Select(s => s.Cast).OfType<CastPlan>())
        {
            foreach (var (monster, expected) in plan.Estimates)
            {
                if (!hps.ContainsKey(monster) || !Alive(monster) || expected <= 0)
                {
                    continue;
                }

                if (_challenges.TryGetValue(32, out var elite) && elite != 0 && Alive(elite) && monster != elite)
                {
                    broken++;
                }

                if (Keeps(31) && engaged.Any(e => e != monster && Alive(e)))
                {
                    broken++;
                }

                engaged.Add(monster);
                hps[monster] = Math.Max(0, hps[monster] - (long)expected);
                if (Alive(monster))
                {
                    continue;
                }

                if (_challenges.TryGetValue(3, out var first) && first != 0 && monster != first && Alive(first))
                {
                    broken++;
                }

                if (_challenges.TryGetValue(4, out var last) && last != 0 && monster == last && hps.Keys.Any(m => m != last && Alive(m)))
                {
                    broken++;
                }
            }
        }

        if (Keeps(38))
        {
            // Blitzkrieg: a monster hit this turn must die before it plays.
            broken += hps.Keys.Count(m => Alive(m) && hps[m] < _hp.GetValueOrDefault(m, long.MaxValue / 4));
        }

        return broken * ChallengeCost;
    }

    /// <summary>The rules on where the turn ends: Pusillanime (not beside an enemy), Anachorète (not beside an ally), Collant (beside one).</summary>
    private double PlaceCost(SearchState state)
    {
        if (_challenges.Count == 0)
        {
            return 0;
        }

        var broken = 0;
        if (Keeps(40) && AdjacentAlive(state.Cell, state) > 0)
        {
            broken++;
        }

        var besideAlly = _allies.Any(a => a.Key != _me && Distance(state.Cell, a.Value) <= 1);
        if (Keeps(39) && besideAlly)
        {
            broken++;
        }

        if (Keeps(37) && !besideAlly && _allies.Any(a => a.Key != _me))
        {
            broken++;
        }

        if (Keeps(2) && _turnStartCell >= 0 && state.Cell != _turnStartCell)
        {
            broken++;
        }

        return broken * ChallengeCost;
    }
}
