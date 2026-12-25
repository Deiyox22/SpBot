namespace A2B.Relay;

/// <summary>
/// The monsters that take no damage although the game shows no invulnerable state on them (14 Dec: Moon, in a Songe, hit again and again
/// for nothing; the fight was lost). A monster the bot's casts hit twice in a fight without any loss of life is treated as invulnerable
/// (see <see cref="Shielded"/>), and tried again three rounds later. When every monster left is treated so for three of the character's
/// turns in a row, nothing can be won: the bot leaves the fight (GameContextQuitMessage, the fight's "Abandonner" button).
/// </summary>
internal sealed partial class FightBot
{
    private const int ImmuneAfterMisses = 2;
    private const int ImmuneRetryRounds = 3;
    private const int HopelessTurns = 3;

    /// <summary>
    /// The most turns waited for a protection to end by itself (Reine Amirukam: 4 turns invulnerable at each tenth of her life, data:
    /// Lotus du Wukin 18455; Misère: 1 turn at half her life, Appel du Vautour 15244).
    /// </summary>
    private const int MostWaitingTurns = 8;

    /// <summary>The same against a boss opened by leading its totems onto their glyphs (Moon: they may all fall and be summoned again) or by bringing it beside its barrels (Gourlo).</summary>
    private const int MostWaitingTurnsWithTotems = 14;

    // A boss opened by summons of a random element (one in five is right): the wait costs little out of its reach, leaving costs the fight.
    private int WaitingLimit => BesideRules().Any() ? 30 : _monsters.Keys.Any(m => ActionsOf(_ruleOf.GetValueOrDefault(m)) is { } a && (a.TryGetProperty("pull", out _) || a.TryGetProperty("beside", out _) || a.TryGetProperty("endOnGround", out _) || a.TryGetProperty("twoStates", out _) || a.TryGetProperty("castNear", out _))) ? MostWaitingTurnsWithTotems : MostWaitingTurns;

    private int _waitingTurns;

    /// <summary>The most rounds fought while none of the monsters the fight began with loses life.</summary>
    private const int MostRoundsWithoutProgress = 15;

    /// <summary>The last round one of them lost life, or -1 before the first turn.</summary>
    private int _progressRound = -1;

    /// <summary>How many times each monster was found to take no damage in this fight: once it is tried again, a second time is believed.</summary>
    private readonly Dictionary<long, int> _immuneTimes = [];

    /// <summary>Per monster of the fight: the casts in a row that hit it for nothing, and the round it was found invulnerable.</summary>
    private readonly Dictionary<long, int> _misses = [];
    private readonly Dictionary<long, int> _immuneAt = [];

    /// <summary>The monsters found invulnerable in this fight and not hurt since (even while they are being tried again).</summary>
    private readonly HashSet<long> _everImmune = [];
    private int _hopelessTurns;
    private bool _gaveUp;

    private void TrackImmunity(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "GameActionFightLifePointsLostMessage" or "GameActionFightLifeAndShieldPointsLostMessage":
                // Hurt by anyone: it can be hurt again.
                var target = ToLong(fields["targetId"]);
                if (target < 0 && !_summoned.Contains(target) && Signed(fields.GetValueOrDefault("loss") ?? 0L) > 0)
                {
                    _progressRound = _round;
                }

                _misses.Remove(target);
                _everImmune.Remove(target);
                if (_immuneAt.Remove(target))
                {
                    log($"IMMUNE {target} lost life: it can be hurt again");
                }

                break;
            case "GameActionFightDispellEffectMessage" when ToLong(fields["targetId"]) is var ended && _immuneAt.ContainsKey(ended):
                // One of its timed effects ended: the nothing may have come from it (14 Dec, Songes: the Craqueleur Légendaire's Peau de
                // Silex, +50 % resistance for one turn, made two hits do nothing; the bot then left it alone for three rounds, stood
                // beside it with 17 AP, and the character died). It is tried again at once.
                _immuneAt.Remove(ended);
                _misses[ended] = ImmuneAfterMisses - 1;
                log($"IMMUNE {ended}: one of its effects ended, it is tried again");
                break;
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _misses.Clear();
                _immuneAt.Clear();
                _everImmune.Clear();
                _hopelessTurns = 0;
                _waitingTurns = 0;
                _progressRound = -1;
                _immuneTimes.Clear();
                _gaveUp = false;
                if (name == "GameFightStartingMessage")
                {
                    slot.GaveUpFight = slot.DiedInFight = false;
                }

                _quitUnmanaged = string.Empty;
                break;
        }
    }

    /// <summary>After one of the bot's casts: the monsters it was to hit that lost nothing.</summary>
    private void NoteImmunity(CastPlan plan)
    {
        foreach (var (monster, estimate) in plan.Estimates)
        {
            if (estimate <= 0 || !_monsters.ContainsKey(monster) || _losses.GetValueOrDefault(monster) > 0 || _healedByMe.ContainsKey(monster) || _shieldHit.Contains(monster))
            {
                continue;
            }

            var misses = _misses[monster] = _misses.GetValueOrDefault(monster) + 1;
            if (misses >= ImmuneAfterMisses && !_immuneAt.ContainsKey(monster))
            {
                _immuneAt[monster] = _round;
                _everImmune.Add(monster);
                _immuneTimes[monster] = _immuneTimes.GetValueOrDefault(monster) + 1;
                var who = _kindOf.TryGetValue(monster, out var kind) ? NamesOf([kind]) : monster.ToString(System.Globalization.CultureInfo.InvariantCulture);
                log($"IMMUNE {who} ({monster}) hit {misses} times for nothing: treated as invulnerable for {ImmuneRetryRounds} rounds");
            }
        }
    }

    /// <summary>Whether <paramref name="fighter"/> was found to take no damage, and is not yet due to be tried again.</summary>
    private bool FoundImmune(long fighter)
    {
        if (!_immuneAt.TryGetValue(fighter, out var at))
        {
            return false;
        }

        if (_round - at < ImmuneRetryRounds)
        {
            return true;
        }

        // Tried again: one more cast for nothing and it is set aside again.
        _immuneAt.Remove(fighter);
        _misses[fighter] = ImmuneAfterMisses - 1;
        return false;
    }

    /// <summary>Whether the game shows a state on <paramref name="fighter"/> that keeps it from any damage, in melee and at range.</summary>
    private bool FullyShielded(long fighter)
    {
        var shield = Shield.None;
        foreach (var s in StatesOn.Where(s => s.Target == fighter))
        {
            if (ShieldStates().TryGetValue(s.State, out var known))
            {
                shield |= known.Shield;
            }
        }

        return shield == Shield.All;
    }

    /// <summary>
    /// At the start of the character's turn: when no monster left can be hurt, for <see cref="HopelessTurns"/> turns in a row, the fight
    /// is left rather than lost slowly. True when the bot left it.
    /// </summary>
    private async Task<bool> GiveUpIfHopelessAsync()
    {
        if (await LeaveOnRequestAsync())
        {
            return true;
        }

        if (Follows)
        {
            // Leaving is the leader's choice: a follower stays in its fight.
            return false;
        }

        if (leader is { GaveUpFight: true } && !_gaveUp)
        {
            // Left alone in it, the companion would hold the main character back until it dies.
            _gaveUp = true;
            log("IMMUNE the main character left the fight: leaving it too");
            _leftWhy = "Abandonné : le personnage principal a quitté le combat";
            Tell("Abandonne le combat", "Le personnage principal l'a quitté.");
            await SendAsync("GameContextQuitMessage", new Dictionary<string, object?>());
            return true;
        }

        if (_quitUnmanaged.Length == 0 && _mode == "dreams" && _dream.Active && !IsCompanion && _spells.Count > 0 && MissingMeans() is { } missing)
        {
            log($"BOSS it cannot be beaten here: {missing}");
            _quitUnmanaged = missing;
        }

        // A boss the bot cannot play, in a Songe: the fight is left at once, the room is drawn again (or the run abandoned).
        if (_quitUnmanaged.Length > 0 && !_gaveUp && _mode == "dreams" && _dream.Active)
        {
            _gaveUp = slot.GaveUpFight = true;
            log($"BOSS {_quitUnmanaged}: not handled by the bot, leaving the fight");
            RecordNote($"left: {_quitUnmanaged}");
            var why = _quitUnmanaged.Contains(" : ", StringComparison.Ordinal) ? _quitUnmanaged : $"{_quitUnmanaged} n'est pas géré par le bot";
            Tell("Abandonne le combat", $"{why}. Le combat est abandonné et la salle sera changée.");
            _dreamGaveUpRoom = _dream.Current;
            _dreamGaveUpWhy = why;
            _leftWhy = "Abandonné : " + _dreamGaveUpWhy;
            await SendAsync("GameContextQuitMessage", new Dictionary<string, object?>());
            return true;
        }

        var alive = _monsters.Keys.ToList();
        // Boss actions that still land (pulling totems, summoning...) are progress: the fight is not hopeless while they do.
        // "Waiting": nothing can be hurt now, but something may change by itself (a protection that lasts some turns, a monster that
        // opens the boss still alive, a monster not tried again yet). "Hopeless": nothing will (see ProtectedForGood).
        var waiting = alive.Count > 0 && _round - _lastBossAction >= HopelessTurns && alive.All(m => !CanHurtNow(m));
        var hopeless = waiting && alive.All(m => Spared(m) || ProtectedForGood(m) is not null);
        _hopelessTurns = hopeless ? _hopelessTurns + 1 : 0;
        _waitingTurns = waiting ? _waitingTurns + 1 : 0;
        if (_progressRound < 0)
        {
            _progressRound = _round;
        }

        // Killing what the boss summons again and again is no progress (20 Dec: Moon, 101 rounds without losing a point of life).
        var stalled = alive.Count > 0 && _round - _progressRound >= Math.Max(MostRoundsWithoutProgress, WaitingLimit);
        if (_gaveUp || (!stalled && _hopelessTurns < HopelessTurns && _waitingTurns < WaitingLimit))
        {
            if (hopeless)
            {
                log($"IMMUNE no monster can be hurt ({_hopelessTurns}/{HopelessTurns} turns)");
            }
            else if (waiting)
            {
                RecordNote($"waiting {_waitingTurns}");
                log($"IMMUNE no monster can be hurt now, waiting for a change ({_waitingTurns}/{WaitingLimit} turns): {string.Join(", ", alive.Where(m => !Spared(m)).Select(m => $"{NameOf(m)} {WaitingWhy(m)}"))}");
            }

            return false;
        }

        if (leader is { DiedInFight: false })
        {
            // Leaving is the main character's choice while it plays.
            return false;
        }

        _gaveUp = slot.GaveUpFight = true;
        var names = NamesOf(alive.Where(_kindOf.ContainsKey).Select(m => _kindOf[m]));
        var reasons = stalled ? $"aucune vie perdue par le boss depuis {_round - _progressRound} tours" : string.Join(" ; ", alive.Where(m => !Spared(m)).Select(m => $"{NameOf(m)} : {ProtectedForGood(m) ?? $"toujours protégé après {_waitingTurns} tours ({WaitingWhy(m)})"}").Distinct());
        log($"IMMUNE no monster could be hurt for {(stalled ? _round - _progressRound : HopelessTurns)} turns ({names}): leaving the fight ({reasons})");
        RecordNote($"left: {reasons}");
        Tell("Abandonne le combat", $"Aucun monstre ne peut être blessé : {reasons}.");
        _leftWhy = $"Abandonné : impossible à blesser ({reasons})";
        if (_mode == "dreams" && _dream.Active)
        {
            _dreamGaveUpRoom = _dream.Current;
            _dreamGaveUpWhy = "Des monstres de cette salle ne peuvent pas être blessés";
        }

        await SendAsync("GameContextQuitMessage", new Dictionary<string, object?>());
        return true;
    }

    /// <summary>Whether the character may hurt <paramref name="monster"/> now, from some cell, as far as the bot knows.</summary>
    private bool CanHurtNow(long monster) =>
        !(_everImmune.Contains(monster) || FullyShielded(monster) || WaitingForWindow(monster) || Spared(monster) || Untouchable(monster) || NoMeansAgainst(monster) is not null);

    /// <summary>
    /// Why <paramref name="monster"/> will not be hurt in this fight whatever the bot waits for, in the words told to the player; null when
    /// something may still change: a protection with an end, a monster not tried again yet, a boss whose opening depends on the fight.
    /// </summary>
    private string? ProtectedForGood(long monster)
    {
        // A boss whose resistances the fight itself lowers (Gourlo's barrels, on their third turn) is waited for.
        if (Untouchable(monster) && !(HasOpening(monster) && !IsLearnt(_ruleOf[monster])))
        {
            return "il résiste à tous les éléments des sorts du personnage";
        }

        if (NoMeansAgainst(monster) is { } means)
        {
            return means;
        }

        if (HasOpening(monster) && MissingMeans() is { } lacking && _ruleOf.TryGetValue(monster, out var opened) && lacking.StartsWith(opened.Name, StringComparison.Ordinal))
        {
            // What opens it needs a spell or a second character the character has not got (FightBot.Stuck.cs).
            return lacking[(opened.Name.Length + 3)..];
        }

        if (PermanentShield(monster) == Shield.All && !HasOpening(monster))
        {
            var states = StatesOn.Where(s => s.Target == monster && s.TurnsLeft <= 0 && ShieldStates().ContainsKey(s.State)).Select(s => ShieldStates()[s.State].Name).Distinct();
            return $"invulnérable sans fin ({string.Join(", ", states)})";
        }

        if (FullyShielded(monster) || WaitingForWindow(monster))
        {
            // A protection that ends by itself, or a boss rule whose opening may still come.
            return null;
        }

        return _everImmune.Contains(monster) && _immuneTimes.GetValueOrDefault(monster) >= 2 ? "frappé sans perdre de vie, deux fois (cause inconnue)" : null;
    }

    /// <summary>Whether a rule says how <paramref name="monster"/> is opened (a condition, monsters to kill, boss actions).</summary>
    private bool HasOpening(long monster) =>
        _ruleOf.TryGetValue(monster, out var rule) && (rule.VulnerableWhen is not null || rule.KillFirst is { Length: > 0 } || rule.Actions is not null);

    /// <summary>What the bot is waiting for with <paramref name="monster"/>, for the log and the reason.</summary>
    private string WaitingWhy(long monster) =>
        FullyShielded(monster) ? "invulnérable pour quelques tours"
        : WaitingForWindow(monster) && _ruleOf.TryGetValue(monster, out var rule) ? $"attend « {rule.VulnerableWhen} »"
        : _everImmune.Contains(monster) ? "frappé sans perdre de vie, sera réessayé"
        : "rien à portée";

    /// <summary>The protections on <paramref name="monster"/> that last until taken away (no number of turns).</summary>
    private Shield PermanentShield(long monster)
    {
        var shield = Shield.None;
        foreach (var s in StatesOn.Where(s => s.Target == monster && s.TurnsLeft <= 0))
        {
            if (ShieldStates().TryGetValue(s.State, out var known))
            {
                shield |= known.Shield;
            }
        }

        return shield;
    }

    /// <summary>
    /// A monster that can only be hurt in melee (or only at range) for good, when the character has no damage spell for that distance
    /// (Nagate: Invulnérable à Distance for the whole fight, data: Retraite de la Dame 16821). Null when the character has one.
    /// </summary>
    private string? NoMeansAgainst(long monster)
    {
        var shield = PermanentShield(monster);
        if (shield is Shield.None or Shield.All)
        {
            return null;
        }

        var levels = _spells.Keys.Where(s => s != CaptureSpell && slot.SpellRules.GetValueOrDefault(s) is not { Enabled: false })
            .Select(LevelOf).OfType<SpellLevel>().Where(l => l.HitsEnemies).ToList();
        if (levels.Count == 0)
        {
            return null;
        }

        return shield == Shield.Range && !levels.Any(l => l.MinRange <= 1)
            ? "il ne peut être blessé qu'au corps à corps, et le personnage n'a pas de sort de dégâts au contact"
            : shield == Shield.Melee && !levels.Any(l => l.Range >= 2)
                ? "il ne peut être blessé qu'à distance, et le personnage n'a pas de sort de dégâts à distance"
                : null;
    }

    private string NameOf(long monster) =>
        _kindOf.TryGetValue(monster, out var kind) ? NamesOf([kind]) : monster.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
