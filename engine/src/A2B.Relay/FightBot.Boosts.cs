using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The character's spells that are not attacks, as the game client describes them (data/alea-self-spells.json, tools/GearData/self_spells.py):
/// what each one gives its caster, for how long, and whether anything harmful comes with it. The AP spells that give more than they cost are
/// cast before the attacks; the heals, shields and lasting boosts with the AP left after them, which were lost until now.
/// Every spell of the character and its effects are listed in data/spells-effects.&lt;name&gt;.txt.
/// </summary>
internal sealed partial class FightBot
{
    private const double HealUnder = 0.7;

    private sealed record OwnSpell(int Ap, int MinRange, int Range, bool Los, bool InLine, bool InDiagonal, bool FreeCell, int PerTurn, int PerTarget,
        int Interval, string States, IReadOnlyDictionary<string, (int Amount, int Turns)> Boosts, bool Clean, bool Hits, string[] Does)
    {
        /// <summary>Whether the character can simply cast it on itself: it only does good, and is no attack.</summary>
        public bool IsBoost => Clean && !Hits && MinRange == 0 && !FreeCell && Boosts.Count > 0;
    }

    private static readonly object OwnSpellsLock = new();
    private static JsonDocument? _ownSpells;
    private static readonly Dictionary<(int Spell, int Grade), OwnSpell?> OwnSpellsRead = [];

    /// <summary>The boosts still running, by spell: the last round each one covers.</summary>
    private readonly Dictionary<int, int> _boostUntil = [];

    /// <summary>The boosts the server refused in this fight.</summary>
    private readonly HashSet<int> _boostRefused = [];
    private long _fullLife;

    private OwnSpell? OwnSpellOf(int spell, int grade)
    {
        lock (OwnSpellsLock)
        {
            if (OwnSpellsRead.TryGetValue((spell, grade), out var known))
            {
                return known;
            }

            OwnSpell? found = null;
            try
            {
                if (_ownSpells is null)
                {
                    var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-self-spells.json");
                    _ownSpells = JsonDocument.Parse(File.Exists(path) ? File.ReadAllBytes(path) : "{}"u8.ToArray());
                }

                if (_ownSpells.RootElement.TryGetProperty(spell.ToString(CultureInfo.InvariantCulture), out var grades)
                    && grades.EnumerateObject().Where(g => int.Parse(g.Name, CultureInfo.InvariantCulture) <= grade)
                        .OrderByDescending(g => int.Parse(g.Name, CultureInfo.InvariantCulture)).Select(g => (JsonElement?)g.Value).FirstOrDefault() is { } row)
                {
                    int I(string n) => row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt32() : 0;
                    bool B(string n) => row.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.True;
                    var boosts = new Dictionary<string, (int, int)>();
                    if (row.TryGetProperty("boosts", out var list))
                    {
                        foreach (var boost in list.EnumerateObject())
                        {
                            boosts[boost.Name] = (boost.Value[0].GetInt32(), boost.Value[1].GetInt32());
                        }
                    }

                    found = new OwnSpell(I("ap"), I("minRange"), I("range"), B("los"), B("inLine"), B("inDiagonal"), B("freeCell"), I("perTurn"), I("perTarget"),
                        I("interval"), row.TryGetProperty("states", out var states) ? states.GetString() ?? string.Empty : string.Empty, boosts, B("clean"), B("hits"),
                        row.TryGetProperty("does", out var does) ? does.EnumerateArray().Select(d => d.GetString() ?? string.Empty).ToArray() : []);
                }
            }
            catch (Exception e) when (e is IOException or JsonException or InvalidOperationException or FormatException or IndexOutOfRangeException)
            {
                log($"spell effects not read: {e.Message}");
                _ownSpells ??= JsonDocument.Parse("{}");
            }

            return OwnSpellsRead[(spell, grade)] = found;
        }
    }

    private void TrackBoosts(string name, IReadOnlyDictionary<string, object?> fields)
    {
        TrackTeam(name, fields);
        if (name is "GameActionFightLifePointsLostMessage" or "GameActionFightLifeAndShieldPointsLostMessage" && fields.TryGetValue("permanentDamages", out var forGood) && Signed(forGood!) is var worn and > 0)
        {
            var worse = ToLong(fields["targetId"]);
            _worn[worse] = _worn.GetValueOrDefault(worse) + worn;
        }

        if (name is "GameFightStartingMessage" or "GameFightEndMessage")
        {
            _boostUntil.Clear();
            _boostRefused.Clear();
            _healVain.Clear();
            _worn.Clear();
            _fullLife = 0;
        }
        else if (_inFight)
        {
            _fullLife = Math.Max(_fullLife, _hp.GetValueOrDefault(_me));
        }
    }

    /// <summary>Whether the caster's states allow the spell: the client's criterion, such as "HS=498" (has it) or "HS!7300&amp;HS!7291" (has none).</summary>
    private bool StatesAllow(string criterion) =>
        criterion.Length == 0 || (!criterion.Contains('(', StringComparison.Ordinal) && criterion.Split('|').Any(any => any.Split('&').All(StateAllows)));

    private bool StateAllows(string one) =>
        one.Length > 3 && one.StartsWith("HS", StringComparison.Ordinal) && long.TryParse(one[3..], out var state)
        && one[2] switch { '=' => HasState(_me, state), '!' => !HasState(_me, state), _ => false };

    /// <summary>
    /// Casts the character's own boosts. Before the attacks (<paramref name="first"/>) only those that give more AP than they cost; after them,
    /// with the AP left: a heal when it is hurt, shields, then what still lasts next turn.
    /// </summary>
    private async Task BoostAsync(bool first)
    {
        for (var casts = 0; casts < 4 && _inFight && _monsters.Count > 0 && _myCell >= 0 && !_diedThisFight; casts++)
        {
            (int Spell, OwnSpell Level, double Worth, string Why)? best = null;
            foreach (var (spell, grade) in _spells)
            {
                if (spell == CaptureSpell || _boostRefused.Contains(spell) || _stateRefused.Contains(spell) || _castCount.ContainsKey(spell)
                    || _cooldownUntil.GetValueOrDefault(spell) > _round || _boostUntil.GetValueOrDefault(spell) > _round
                    || slot.SpellRules.GetValueOrDefault(spell) is { Enabled: false } || OwnSpellOf(spell, grade) is not { IsBoost: true } level
                    || slot.EffectiveAp(spell, level.Ap) > _apLeft || !StatesAllow(level.States))
                {
                    continue;
                }

                var (worth, why) = BoostWorth(level, slot.EffectiveAp(spell, level.Ap), first);
                if (worth > 0 && (best is null || worth > best.Value.Worth))
                {
                    best = (spell, level, worth, why);
                }
            }

            if (best is not { } chosen)
            {
                return;
            }

            log($"BOOST {BotHub.SpellName(chosen.Spell)} ({chosen.Spell}) on itself with {_apLeft} AP: {chosen.Why}");
            if (!await CastAsync(chosen.Spell, _myCell))
            {
                _boostRefused.Add(chosen.Spell);
                continue;
            }

            _castCount[chosen.Spell] = _castCount.GetValueOrDefault(chosen.Spell) + 1;
            _cooldownUntil[chosen.Spell] = _round + chosen.Level.Interval;
            _boostUntil[chosen.Spell] = _round + chosen.Level.Boosts.Values.Max(b => b.Turns) - 1;
        }
    }

    private (double Worth, string Why) BoostWorth(OwnSpell level, int cost, bool first)
    {
        (int Amount, int Turns) Of(string kind) => level.Boosts.GetValueOrDefault(kind);
        if (first)
        {
            // The AP come back at once: worth it only when more come than go.
            var gain = Of("ap").Amount - cost;
            return (gain > 0 ? 10 + gain : 0, $"{gain} AP more than it costs");
        }

        var life = _fullLife > 0 ? _hp.GetValueOrDefault(_me) / (double)_fullLife : 1;
        if ((Of("heal").Amount > 0 || Of("healLife").Amount > 0) && life is > 0 and < HealUnder)
        {
            return (300 + Of("healLife").Amount, $"heals, life at {life * 100:0} %");
        }

        if (Of("shieldLevel").Amount + Of("shield").Amount + Of("shieldLife").Amount > 0)
        {
            return (200 + (Of("shieldLevel").Amount / 10.0), "a shield");
        }

        // A boost that ends with this turn is lost on leftover AP.
        var lasting = level.Boosts.Where(b => b.Value.Turns >= 2 && b.Key is not ("heal" or "healLife")).ToList();
        var worth = lasting.Sum(b => b.Value.Amount * b.Key switch
        {
            "ap" => 40.0,
            "mp" => 10,
            "power" => 0.3,
            "damage" => 0.5,
            "crit" => 1,
            "range" => 4,
            "stat" => 0.2,
            "finalDamage" or "spellDamage" or "rangedDamage" => 3,
            "lessDamage" => 2,
            "resist" => 1,
            _ => 0,
        });
        return (worth, string.Join(", ", lasting.Select(b => $"{b.Key} {b.Value.Amount} for {b.Value.Turns} turns")));
    }

    /// <summary>Lists every spell of the character, what it does, and whether the bot attacks with it, boosts itself with it, or does not use it.</summary>
    private void ListSpellEffects()
    {
        var lines = new List<string>();
        int attacks = 0, boosts = 0, others = 0;
        foreach (var (spell, grade) in _spells.OrderBy(s => s.Key))
        {
            var own = OwnSpellOf(spell, grade);
            string use;
            if (LevelOf(spell) is { HitsEnemies: true })
            {
                (use, attacks) = ("attack", attacks + 1);
            }
            else if (own is { IsBoost: true })
            {
                (use, boosts) = ("boost", boosts + 1);
            }
            else
            {
                var kinds = Utility().TryGetValue(spell, out var grades) && grades.Values.FirstOrDefault() is { } u ? string.Join(", ", u.Kinds) : string.Empty;
                (use, others) = (kinds.Length > 0 ? $"for bosses: {kinds}" : "not used", others + 1);
            }

            lines.Add($"{spell} {BotHub.SpellName(spell)} g{grade} [{use}] AP{own?.Ap.ToString(CultureInfo.InvariantCulture) ?? "?"}: {(own is null ? "no effect in the client's tables" : string.Join(" ; ", own.Does))}");
        }

        try
        {
            File.WriteAllLines(SidePath("spells-effects.txt"), lines);
        }
        catch (IOException)
        {
        }

        log($"SPELLS {_spells.Count} known: {attacks} attacks, {boosts} boosts, {others} others (data/spells-effects)");
    }

    /// <summary>The fighter whose turn it is, until its turn is played by the bot.</summary>
    private long _turnOf;

    /// <summary>
    /// The turn of a creature the game gives the character to play (SlaveSwitchContextMessage: Reine Amirukam's Roi Imagami). Nobody played
    /// it: each of its turns ran its full 90 s. It casts what hits a monster from where it stands, then ends its turn; a double whose death
    /// opens its boss kills itself (FightBot.Puppet.cs).
    /// </summary>
    private async Task PlayCreatureTurnAsync(IReadOnlyDictionary<string, object?> fields)
    {
        var creature = ToLong(fields["slaveId"]);
        var spells = fields.GetValueOrDefault("slaveSpells") is List<object?> list
            ? list.OfType<IReadOnlyDictionary<string, object?>>().Select(s => (Spell: (int)ToLong(s["spellId"]), Grade: (int)ToLong(s["spellLevel"]))).ToList() : [];
        var landed = 0;
        try
        {
            await PaceAsync(1.0);
            if (_kindOf.TryGetValue(creature, out var kind) && Openers.ContainsKey(kind))
            {
                // Its other spell only pushes the boss away from it.
                landed += await OpenBossAsync(creature) ? 1 : 0;
                spells.Clear();
            }

            var shut = ShutBossOf(creature);
            foreach (var (spell, grade) in spells)
            {
                // Only plain hits: one of its spells kills its target, itself included.
                if (OwnSpellOf(spell, grade) is not { Hits: true, States.Length: 0 } level || level.Does.Any(d => d.StartsWith("Tue ", StringComparison.Ordinal)))
                {
                    continue;
                }

                // Before it dies, two hits at most, and none on a monster they cannot hurt: the AP of its last spell must be left.
                var left = shut != 0 ? 2 - landed : level.PerTurn > 0 ? Math.Min(level.PerTurn, 6) : 3;
                foreach (var monster in _monsters.Keys.Where(m => shut == 0 || !FullyShielded(m)).OrderBy(m => FullyShielded(m) ? 1 : 0).ToList())
                {
                    for (var n = 0; n < (level.PerTarget > 0 ? level.PerTarget : 6) && left > 0 && _inFight; n++)
                    {
                        if (!_creatures.TryGetValue(creature, out var from) || !_monsters.TryGetValue(monster, out var at)
                            || !CanCast(from, at, level.MinRange, level.Range, false, level.Los, level.InLine, level.InDiagonal))
                        {
                            break;
                        }

                        await PaceAsync(1.0);
                        await SendAsync("GameActionFightCastRequestMessage", new Dictionary<string, object?> { ["spellId"] = spell, ["cellId"] = at });
                        var accepted = false;
                        await WaitAsync((name, f) =>
                        {
                            accepted |= name == "GameActionFightSpellCastMessage" && ToLong(f["sourceId"]) == creature && ToLong(f["spellId"]) == spell;
                            return name is "GameActionFightNoSpellCastMessage" or "GameFightEndMessage" || (accepted && name == "SequenceEndMessage");
                        }, 3);
                        if (!accepted)
                        {
                            left = 0;
                            break;
                        }

                        landed++;
                        left--;
                    }
                }
            }

            if (shut != 0)
            {
                await SacrificeAsync(creature, shut, spells);
            }
        }
        finally
        {
            if (!_token.IsCancellationRequested)
            {
                DrainFightEvents();
            }

            // A creature that died, or whose time ran out, has no turn left to end: the server closes the connection on that.
            if (_inFight && !_token.IsCancellationRequested && _turnRunning == creature)
            {
                log($"CREATURE {creature} given by the fight: {landed} cast(s), then its turn ends (spells {string.Join(", ", spells.Select(s => $"{s.Spell} {BotHub.SpellName(s.Spell)}"))})");
                await SendAsync("GameFightTurnFinishMessage", new Dictionary<string, object?> { ["isAfk"] = false });
            }
        }
    }

    /// <summary>The creatures summoned on the character's side that it may have to play, by fight id: their cell.</summary>
    private readonly Dictionary<long, int> _creatures = [];

    /// <summary>
    /// What they are. The server tells it once, in a summon made by the character itself (24 Dec: Reine Amirukam's double was not known for
    /// one, and passed its turns instead of killing itself).
    /// </summary>
    private readonly Dictionary<long, long> _creatureKind = [];

    private void TrackCreatures(string name, IReadOnlyDictionary<string, object?> fields)
    {
        void At(string who, string cell)
        {
            if (_creatures.ContainsKey(ToLong(fields[who])))
            {
                _creatures[ToLong(fields[who])] = (int)ToLong(fields[cell]);
            }
        }

        switch (name)
        {
            case "GameFightTurnStartMessage":
                _turnOf = ToLong(fields["id"]);
                break;
            case "GameActionFightSummonMessage" when ToLong(fields["sourceId"]) > 0 && fields.GetValueOrDefault("summons") is List<object?> summons:
                foreach (var summon in summons.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    if (ToLong(summon["contextualId"]) is var id and < 0 && summon.GetValueOrDefault("disposition") is IReadOnlyDictionary<string, object?> at && at.TryGetValue("cellId", out var cell))
                    {
                        _creatures[id] = (int)ToLong(cell);
                        if (summon.TryGetValue("creatureGenericId", out var kind))
                        {
                            _creatureKind[id] = ToLong(kind);
                        }
                    }
                }

                break;
            case "GameMapMovementMessage" when _creatures.ContainsKey(ToLong(fields["actorId"])) && fields["keyMovements"] is List<object?> { Count: > 0 } path:
                _creatures[ToLong(fields["actorId"])] = (int)(ToLong(path[^1]) & 4095);
                break;
            case "GameActionFightSlideMessage":
                At("targetId", "endCellId");
                break;
            case "GameActionFightTeleportOnSameMapMessage":
                At("targetId", "cellId");
                break;
            case "GameActionFightExchangePositionsMessage":
                At("sourceId", "casterCellId");
                At("targetId", "targetCellId");
                break;
            case "GameEntitiesDispositionMessage" when fields["dispositions"] is List<object?> all:
                foreach (var entry in all.OfType<IReadOnlyDictionary<string, object?>>().Where(e => _creatures.ContainsKey(ToLong(e["id"]))))
                {
                    _creatures[ToLong(entry["id"])] = (int)ToLong(entry["cellId"]);
                }

                break;
            case "GameActionFightDeathMessage":
                _creatures.Remove(ToLong(fields["targetId"]));
                break;
            case "GameFightStartingMessage" or "GameFightEndMessage":
                _creatures.Clear();
                _creatureKind.Clear();
                _turnOf = 0;
                break;
        }
    }
}
