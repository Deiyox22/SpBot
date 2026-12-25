namespace A2B.Relay;

/// <summary>
/// A monster that comes under the character's control once beaten, and that opens its boss (Dramak, 18 Dec). Read in the game's data:
///   Dramak (3482) is invulnerable for good (state 56, spell 3861). Its Pantin (3483), brought to 0 life, does not die: for 2 turns it is
///   invulnerable, in state 2130 and played by whoever beat it (spell 30668, effect 2027). Its spell 30669, at 1 or 2 cells, takes the
///   invulnerability off Dramak for 2 turns and kills the Pantin.
/// The server gives its turn with SlaveSwitchContextMessage, as for any creature (FightBot.Boosts.cs).
/// </summary>
internal sealed partial class FightBot
{
    private const int ControlEffect = 2027;

    /// <summary>By kind of puppet: the spell that opens the boss, the boss, and the puppet's MP.</summary>
    private static readonly Dictionary<long, (int Spell, long Boss, int Mp)> Openers = new() { [3483] = (30669, 3482, 3) };

    /// <summary>
    /// The doubles whose death opens a boss, by kind. Under 75, 50 and 25 % of its life, Reine Amirukam (6478) is invulnerable for 5 turns, heals
    /// itself at each of them and gives whoever hit it a double of Roi Imagami (6490); Roi Imagami (6472) does the same with a double of her
    /// (6496). Seen on 23 Dec: the player had the double cast "Tue la cible" (29314) on its own cell, and state 56 left the queen at once.
    /// </summary>
    private static readonly Dictionary<long, long> Doubles = new() { [6490] = 6478, [6496] = 6472 };

    /// <summary>The puppets played by one of our characters now: no enemies any more, but still in the way.</summary>
    private readonly HashSet<long> _controlled = [];

    /// <summary>The fighter whose turn runs now; 0 between two turns. Nothing may be sent for a creature once its turn is over.</summary>
    private long _turnRunning;

    private void TrackPuppets(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameFightTurnStartMessage":
                _turnRunning = ToLong(fields["id"]);
                break;
            case "GameFightTurnEndMessage" when ToLong(fields["id"]) == _turnRunning:
                _turnRunning = 0;
                break;
            case "GameActionFightDeathMessage":
                _controlled.Remove(ToLong(fields["targetId"]));
                if (ToLong(fields["targetId"]) == _turnRunning)
                {
                    _turnRunning = 0;
                }

                break;
            case "GameActionFightDispellableEffectMessage" when fields.GetValueOrDefault("effect") is IReadOnlyDictionary<string, object?> effect
                && ToLong(effect.GetValueOrDefault("effectId") ?? 0L) == ControlEffect && ToLong(fields["sourceId"]) > 0:
                TakeControl(ToLong(effect.GetValueOrDefault("targetId") ?? 0L));
                break;
            case "SlaveSwitchContextMessage":
                TakeControl(ToLong(fields["slaveId"]));
                break;
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _controlled.Clear();
                _turnRunning = 0;
                break;
        }
    }

    private void TakeControl(long puppet)
    {
        if (!_kindOf.TryGetValue(puppet, out var kind) || !Openers.ContainsKey(kind) || !_monsters.Remove(puppet, out var cell))
        {
            return;
        }

        _controlled.Add(puppet);
        _ourSummons.Add(puppet);
        _creatures[puppet] = _allies[puppet] = cell;
        log($"PUPPET {NameOf(puppet)} ({puppet}) is played by our side now, at cell {cell}");
    }

    /// <summary>The boss this creature opens by dying, while it is invulnerable; 0 otherwise.</summary>
    private long ShutBossOf(long creature) =>
        (_creatureKind.TryGetValue(creature, out var kind) || _kindOf.TryGetValue(creature, out kind)) && Doubles.TryGetValue(kind, out var boss) ? _monsters.Keys.FirstOrDefault(m => _kindOf.GetValueOrDefault(m) == boss && FullyShielded(m)) : 0;

    /// <summary>The double kills itself with the spell the game gave it for that, on its own cell: its boss can be hurt again.</summary>
    private async Task SacrificeAsync(long creature, long boss, List<(int Spell, int Grade)> spells)
    {
        var end = spells.FirstOrDefault(s => OwnSpellOf(s.Spell, s.Grade) is { MinRange: 0, Range: 0 } level && level.Does.Any(d => d.StartsWith("Tue ", StringComparison.Ordinal))).Spell;
        if (end == 0 || !_inFight || _turnRunning != creature || !_creatures.TryGetValue(creature, out var cell))
        {
            log($"DOUBLE {creature} cannot kill itself to open {NameOf(boss)} (spell {end})");
            return;
        }

        await PaceAsync(1.0);
        await SendAsync("GameActionFightCastRequestMessage", new Dictionary<string, object?> { ["spellId"] = end, ["cellId"] = cell });
        var gone = false;
        await WaitAsync((name, f) =>
        {
            gone |= name == "GameActionFightDeathMessage" && ToLong(f["targetId"]) == creature;
            return name is "GameActionFightNoSpellCastMessage" or "GameFightEndMessage" || (gone && name is "SequenceEndMessage" or "GameFightTurnEndMessage");
        }, 4);
        if (!gone)
        {
            log($"DOUBLE {creature}: its spell {end} was refused");
            return;
        }

        log($"DOUBLE {creature} killed itself with {end}: {NameOf(boss)} {(FullyShielded(boss) ? "is still invulnerable" : "can be hurt again")}");
        _immuneAt.Remove(boss);
        _everImmune.Remove(boss);
        _misses.Remove(boss);
        _waitingTurns = _hopelessTurns = 0;
    }

    /// <summary>The puppet's turn: it walks within reach of its boss and opens it. True when it did (it dies of it, and its turn with it).</summary>
    private async Task<bool> OpenBossAsync(long puppet)
    {
        if (!_kindOf.TryGetValue(puppet, out var kind) || !Openers.TryGetValue(kind, out var opener) || OwnSpellOf(opener.Spell, 1) is not { } spell
            || !_creatures.TryGetValue(puppet, out var from))
        {
            return false;
        }

        var boss = _monsters.Keys.FirstOrDefault(m => _kindOf.GetValueOrDefault(m) == opener.Boss);
        if (boss == 0)
        {
            return false;
        }

        bool Reaches(int cell) => _monsters.TryGetValue(boss, out var at) && !LineBetween(cell, at).Contains(_myCell)
            && CanCast(cell, at, spell.MinRange, spell.Range, false, spell.Los, spell.InLine, spell.InDiagonal);

        // Its own body is not in its way.
        _allies.Remove(puppet);
        List<int>? path = null;
        bool there;
        try
        {
            there = Reaches(from);
            if (!there)
            {
                var floor = WalkableNow();
                var blocked = _monsters.Values.Concat(_fightBlocked).Concat(_allies.Values).Append(_myCell).ToHashSet();
                path = Enumerable.Range(0, 560).Where(c => c != from && !blocked.Contains(c) && (floor is null || floor[c]) && Reaches(c))
                    .Select(c => Pathfinder.Find(floor, blocked, from, c, true)).Where(p => p is { Count: > 0 }).MinBy(p => p!.Count);
            }
        }
        finally
        {
            _allies[puppet] = from;
        }

        if (!there)
        {
            if (path is null)
            {
                log($"PUPPET {puppet} has no way to {NameOf(boss)}");
                return false;
            }

            var steps = path.Take(opener.Mp).ToList();
            log($"PUPPET {puppet} walks from cell {from} to cell {steps[^1]}, towards {NameOf(boss)}");
            await PaceAsync(1.0);
            await SendAsync("GameMapMovementRequestMessage", new Dictionary<string, object?> { ["keyMovements"] = Pathfinder.Keys(from, steps), ["mapId"] = _mapId });
            var walked = false;
            await WaitAsync((name, f) =>
            {
                walked |= name == "GameMapMovementMessage" && ToLong(f["actorId"]) == puppet;
                return name is "GameMapNoMovementMessage" or "GameFightEndMessage" || _turnRunning != puppet || (walked && name == "SequenceEndMessage");
            }, 4);
            if (!walked || _turnRunning != puppet || !_creatures.TryGetValue(puppet, out from))
            {
                log($"PUPPET {puppet} could not walk there");
                return false;
            }

            _allies.Remove(puppet);
            there = Reaches(from);
            _allies[puppet] = from;
            if (!there)
            {
                log($"PUPPET {puppet} is still too far: it goes on at its next turn");
                return false;
            }
        }

        if (!_inFight || _turnRunning != puppet || !_monsters.TryGetValue(boss, out var target))
        {
            return false;
        }

        await PaceAsync(1.0);
        await SendAsync("GameActionFightCastRequestMessage", new Dictionary<string, object?> { ["spellId"] = opener.Spell, ["cellId"] = target });
        var opened = false;
        await WaitAsync((name, f) =>
        {
            opened |= name == "GameActionFightSpellCastMessage" && ToLong(f["sourceId"]) == puppet && ToLong(f["spellId"]) == opener.Spell;
            return name is "GameActionFightNoSpellCastMessage" or "GameFightEndMessage" || _turnRunning != puppet;
        }, 4);
        log(opened ? $"PUPPET {puppet} opened {NameOf(boss)}: it can be hurt for 2 turns" : $"PUPPET {puppet}: its spell was refused");
        if (opened)
        {
            // The boss may have been set aside as hit for nothing.
            _immuneAt.Remove(boss);
            _everImmune.Remove(boss);
            _misses.Remove(boss);
            _waitingTurns = _hopelessTurns = 0;
            if (FullyShielded(boss))
            {
                // The effect itself was never recorded: should the server say it some other way, the cast it accepted is enough.
                log($"PUPPET nothing said {NameOf(boss)} lost its protection: taken as open for 2 rounds");
                foreach (var state in _activeStates.Values.Where(s => s.Target == boss && !s.Off && ShieldStates().TryGetValue(s.State, out var known) && known.Shield != Shield.None).Select(s => s.State).Distinct().ToList())
                {
                    _activeStates[(boss, -state)] = new ActiveState(boss, state, puppet, 0, true, _round + 2);
                }
            }
        }

        return opened;
    }
}
