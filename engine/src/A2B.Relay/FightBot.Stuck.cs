using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The turns on which the bot has nothing it believes it can hurt (15 Dec, Songes: 72 of 176 turns in lost fights ended without one cast, beside
/// the boss with 16 AP). What it only supposes (hits for nothing, a rule it learnt) is put to the test with two casts; then it walks away from
/// the monsters. It also never ends a turn on a glyph that kills, and knows at once when a boss needs a spell the character does not have.
/// </summary>
internal sealed partial class FightBot
{
    private const int VainCasts = 2;

    /// <summary>On while the bot tries monsters it only supposes protected.</summary>
    private bool _tryAnyway;

    /// <summary>A glyph of this fight kills who ends its turn there (Korriandre's).</summary>
    private bool _deadlyGround;

    private static HashSet<int>? _bossSpells;

    /// <summary>The spells of the bosses and their creatures (data/boss-mechanics.json): a glyph of theirs is an enemy's, whoever the server names as its author.</summary>
    private HashSet<int> BossSpells()
    {
        if (_bossSpells is null)
        {
            var all = new HashSet<int>();
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "boss-mechanics.json");
                if (File.Exists(path))
                {
                    using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                    foreach (var boss in document.RootElement.GetProperty("bosses").EnumerateObject())
                    {
                        if (boss.Value.TryGetProperty("spells", out var spells))
                        {
                            foreach (var spell in spells.EnumerateObject())
                            {
                                all.Add(int.Parse(spell.Name, System.Globalization.CultureInfo.InvariantCulture));
                            }
                        }
                    }
                }
            }
            catch (Exception e) when (e is IOException or JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                log($"boss spells not read: {e.Message}");
            }

            _bossSpells = all;
        }

        return _bossSpells;
    }

    /// <summary>
    /// Whether a mark is an enemy's. Korriandre's glyph (2699) is put under the character at the start of its turn in the character's own name
    /// and kills it if it ends the turn there (15 Dec, 20:34 and 21:11).
    /// </summary>
    private bool EnemyMark(IReadOnlyDictionary<string, object?> mark)
    {
        var spell = (int)ToLong(mark.GetValueOrDefault("markSpellId") ?? 0L);
        return ToLong(mark["markAuthorId"]) < 0 || (!_spells.ContainsKey(spell) && BossSpells().Contains(spell));
    }

    private bool OutOfHarm(long monster) => FullyShielded(monster) || _immuneAt.ContainsKey(monster) || WaitingForWindow(monster) || Spared(monster) || Untouchable(monster);

    /// <summary>Whether the monster resists everything the character can cast: 100 % or more in each of its elements.</summary>
    private bool Untouchable(long monster)
    {
        if (!_fighterStats.ContainsKey(monster))
        {
            return false;
        }

        var any = false;
        foreach (var spell in _spells.Keys)
        {
            if (spell == CaptureSpell || slot.SpellRules.GetValueOrDefault(spell) is { Enabled: false } || LevelOf(spell) is not { HitsEnemies: true } level)
            {
                continue;
            }

            any = true;
            if (Damage(spell, level, monster, 0) > 0)
            {
                return false;
            }
        }

        return any;
    }

    /// <summary>Whether every monster left is believed protected.</summary>
    private bool NothingToHurt() => _monsters.Count > 0 && _monsters.Keys.All(OutOfHarm);

    /// <summary>Whether a boss of the fight is beaten from near it, as its rule tells: the bot must not walk away then.</summary>
    private bool BossWantsMeNear() => _strikesNear == _round || _monsters.Keys.Any(m => ActionsOf(_ruleOf.GetValueOrDefault(m)) is { } a
        && (new[] { "touch", "castNear", "mirrorSwap", "pull", "raiseAp", "shove" }.Any(n => a.TryGetProperty(n, out _))
            || new[] { "pushAllyInto", "pushSelfInto", "pushBoss", "healNear", "summonNear", "healBoss" }.Any(n => Flag(a, n)) || WithinOf(a) > 0));

    /// <summary>When nothing was cast: the monsters only supposed protected are tried again, at most two casts for nothing.</summary>
    private async Task<int> TryAnywayAsync()
    {
        // A boss opened by its own summons: known to resist everything until then, and walking up to it costs the life needed to wait.
        if (!_inFight || !NothingToHurt() || BesideRules().Any() || !_monsters.Keys.Any(m => !FullyShielded(m) && !Spared(m) && (_immuneAt.ContainsKey(m) || LearntWindowClosed(m) || Untouchable(m))))
        {
            return 0;
        }

        log("STUCK nothing the bot believes it can hurt: trying the monsters no state protects");
        _tryAnyway = true;
        _damageMemo.Clear();
        _threat.Clear();
        try
        {
            return await PlaySearchedTurnAsync();
        }
        finally
        {
            _tryAnyway = false;
            _damageMemo.Clear();
        }
    }

    /// <summary>Before the turn ends: off a glyph that hurts or kills, and away from monsters that cannot be hurt.</summary>
    private async Task StepToSafetyAsync()
    {
        DrainFightEvents();
        if (!_inFight || _myCell < 0 || _diedThisFight)
        {
            return;
        }

        // The team and the boss may have moved since the start of the turn.
        MarkAvoidedNeighbours();

        for (var attempt = 0; attempt < 2; attempt++)
        {
            var onGlyph = _hazards.Contains(_myCell);
            var mp = onGlyph && _deadlyGround ? MpLeft : ChallengeMp(MpLeft);
            if (mp <= 0 || (!onGlyph && (_monsters.Count == 0 || !NothingToHurt() || BossWantsMeNear())))
            {
                if (onGlyph)
                {
                    log($"STUCK on a glyph at cell {_myCell}: it cannot walk off it");
                }

                return;
            }

            _threat.Clear();
            var (depth, previous) = Reach(_myCell, mp);
            // A boss beaten from near its totems: the nearest cell off the glyph, not the far end of the map.
            var safest = onGlyph && !_deadlyGround && BossWantsMeNear() ? depth.Keys.OrderBy(c => _hazards.Contains(c) ? 1 : 0).ThenBy(c => depth[c]).First() : SafestCell(depth);
            if (onGlyph && _hazards.Contains(safest))
            {
                // Every cell within reach is marked (Korriandre's own ground in a corner he closes): only a teleport leaves it.
                if (!await LeapOffAsync(depth))
                {
                    log($"STUCK on a glyph at cell {_myCell}: the {depth.Count} cells within reach are all marked");
                }

                return;
            }

            if (safest == _myCell)
            {
                return;
            }

            var path = new List<int>();
            for (var c = safest; c != _myCell && previous.ContainsKey(c); c = previous[c])
            {
                path.Add(c);
            }

            path.Reverse();
            log($"{(onGlyph ? "leaving a glyph" : "nothing to hurt, keeping away")}: from cell {_myCell} to cell {safest} ({path.Count} steps)");
            if (await WalkAsync(path, (int)mp) && !_hazards.Contains(_myCell))
            {
                return;
            }
        }
    }

    /// <summary>Teleports from a cell within reach to an unmarked one, the one with the most unmarked cells around it first.</summary>
    private async Task<bool> LeapOffAsync(Dictionary<int, int> depth)
    {
        var floor = WalkableNow();
        foreach (var (spell, leap, _) in MyLeaps())
        {
            var best = (From: -1, To: -1, Worth: double.MinValue);
            foreach (var (from, steps) in depth)
            {
                foreach (var to in Enumerable.Range(0, 560).Where(c => CanLeap(spell, leap, from, c, floor)))
                {
                    var room = Reach(to, 4).Depth.Keys.Count(c => !_hazards.Contains(c));
                    var worth = room - steps - (Danger(to, _monsters.Keys) / 100);
                    if (worth > best.Worth)
                    {
                        best = (from, to, worth);
                    }
                }
            }

            if (best.To >= 0 && await LeapAsync("off the marked cells", spell, leap, best.From, best.To))
            {
                return true;
            }
        }

        return false;
    }

    private int SafestCell(Dictionary<int, int> depth) =>
        depth.Keys.OrderBy(c => Danger(c, _monsters.Keys) + (20 * depth[c]) - (30 * Math.Min(12, _monsters.Values.Select(m => Distance(c, m)).DefaultIfEmpty(12).Min()))).First();

    /// <summary>Takes in what the server already sent about the fight (a glyph put at the start of the turn), up to the first message that starts something.</summary>
    private void DrainFightEvents()
    {
        while (_events.Reader.TryPeek(out var next)
            && (next.Name.StartsWith("GameActionFight", StringComparison.Ordinal) || next.Name.StartsWith("Sequence", StringComparison.Ordinal) || next.Name.StartsWith("Alea", StringComparison.Ordinal)
                || next.Name is "RefreshCharacterStatsMessage" or "FighterStatsListMessage" or "GameFightResumeMessage" or "GameFightNewWaveMessage" or "GameFightSynchronizeMessage" or "GameFightTurnListMessage")
            && _events.Reader.TryRead(out var read))
        {
            Apply(read.Name, read.Fields);
        }
    }

    /// <summary>What the team lacks to beat a boss of this fight, as its written rule tells ("boss : reason"), or null. Another character of the team may have it.</summary>
    private string? MissingMeans()
    {
        foreach (var boss in _monsters.Keys)
        {
            // Each of the other monsters serves once (Tal Kasha): too few of them, and nothing opens her.
            if (Part(ActionsOf(_ruleOf.GetValueOrDefault(boss)), "throwOnto") is { } onto && FullyShielded(boss) && _round <= 1
                && _kindOf.Keys.Count(m => m < 0 && m != boss && !_summoned.Contains(m)) is var others && others < Long(onto, "need"))
            {
                return $"{_ruleOf[boss].Name} : il faut au moins {Long(onto, "need")} autres monstres pour lui retirer son invulnérabilité, il y en a {others}";
            }
        }

        if (_allies.Count > 0)
        {
            return null;
        }

        foreach (var boss in _monsters.Keys)
        {
            if (_ruleOf.GetValueOrDefault(boss) is not { } rule || IsLearnt(rule) || ActionsOf(rule) is not { } actions)
            {
                continue;
            }

            if (actions.TryGetProperty("castNear", out var near) && near.ValueKind == JsonValueKind.Object && (int)Long(near, "spell") is var spell && !_spells.ContainsKey(spell))
            {
                return $"{rule.Name} : il faut le sort {BotHub.SpellName(spell)}, que le personnage n'a pas";
            }

            if ((Flag(actions, "pushAllyInto") || actions.TryGetProperty("shove", out _)) && !CanPush())
            {
                return $"{rule.Name} : il faut un sort qui pousse, que le personnage n'a pas";
            }

            if (actions.TryGetProperty("mirrorSwap", out _))
            {
                return $"{rule.Name} : il faut un deuxième personnage pour échanger sa place";
            }
        }

        return null;
    }

    /// <summary>Whether the character has a spell that pushes at all, whatever its AP and rest now.</summary>
    private bool CanPush() => _spells.Keys.Any(s => slot.SpellRules.GetValueOrDefault(s) is not { Enabled: false }
        && (LevelOf(s) is { Pushes: true } || (Utility().TryGetValue(s, out var grades) && grades.Values.Any(g => g.Kinds.Contains("push")))));
}
