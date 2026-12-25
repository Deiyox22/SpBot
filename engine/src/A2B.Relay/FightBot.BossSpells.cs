namespace A2B.Relay;

/// <summary>
/// Zia servers, against a boss: "Capture d'âmes" and "Coffre Animé" from the first turn, when the character knows them. The server never says
/// that a fight holds a boss (0 of the 8050 fights of 19 to 21 Dec, among them some 2100 with the Coffre des Forgerons): the monsters' own
/// kind tells. The capture lasts 5 turns and rests for 6, so it is cast again in a long fight; a chest that fell is summoned again when rested.
/// </summary>
internal sealed partial class FightBot
{
    private static readonly int[] ChestSpells = [7516, 13347, 15793];

    /// <summary>The empty stones, from "Petite" to "Gigantesque".</summary>
    private static readonly int[] EmptyStones = [9686, 9687, 9688, 9689, 9690];

    /// <summary>The refusals of each of these spells in this fight: two, and it is left alone.</summary>
    private readonly Dictionary<int, int> _bossSpellRefused = [];

    /// <summary>The chest the character summoned in this fight; 0 before.</summary>
    private long _chest;

    private bool FightHasBoss() => _boss || _monsters.Keys.Any(m => WeakFights.IsBoss(NameOf(m)));

    /// <summary>What the page shows beside the two switches.</summary>
    private void PublishBossSpells() =>
        slot.BossSpells = !Zia || _spells.Count == 0 ? null : new BotHub.BossSpellsKnown(_spells.ContainsKey(CaptureSpell), ChestSpells.Any(_spells.ContainsKey), _items.Values.Where(i => EmptyStones.Contains(i.Gid)).Sum(i => i.Quantity));

    private bool BossSpellReady(int spell, int ap) =>
        _spells.ContainsKey(spell) && _apLeft >= ap && _cooldownUntil.GetValueOrDefault(spell) <= _round && !_stateRefused.Contains(spell) && _bossSpellRefused.GetValueOrDefault(spell) < 2;

    private async Task PlayBossSpellsAsync()
    {
        if (_round <= 1)
        {
            _bossSpellRefused.Clear();
            _chest = 0;
        }

        if (!Zia || !_inFight || Carrying || _myCell < 0 || !FightHasBoss())
        {
            return;
        }

        if (slot.Settings.BossCapture && !IsCompanion && _mode != "arena" && OwnSpellOf(CaptureSpell, _spells.GetValueOrDefault(CaptureSpell)) is var capture && BossSpellReady(CaptureSpell, capture?.Ap ?? 2))
        {
            log($"BOSS casting Capture d'âmes with {_apLeft} AP ({_items.Values.Where(i => EmptyStones.Contains(i.Gid)).Sum(i => i.Quantity)} empty stone(s) held)");
            await CastBossSpellAsync(CaptureSpell, _myCell, capture?.Interval ?? 6);
        }

        if (!slot.Settings.BossChest || !_inFight || ChestSpells.FirstOrDefault(_spells.ContainsKey) is not (> 0 and var chest) || OwnSpellOf(chest, _spells[chest]) is not { } level || !BossSpellReady(chest, level.Ap))
        {
            return;
        }

        if (_chest != 0 && _creatures.ContainsKey(_chest))
        {
            return;
        }

        // Out of the monsters' way: it must still stand when the boss falls.
        var floor = WalkableNow();
        var cell = Enumerable.Range(0, 560).Where(c => FreeCell(c, floor) && !_fightBlocked.Contains(c) && !_hazards.Contains(c) && CanCast(_myCell, c, level.MinRange, level.Range, false, level.Los, level.InLine, level.InDiagonal))
            .OrderByDescending(c => _monsters.Values.Select(m => Distance(c, m)).DefaultIfEmpty(0).Min()).ThenBy(c => Distance(c, _myCell)).Select(c => (int?)c).FirstOrDefault();
        if (cell is not { } at)
        {
            log("BOSS no free cell in reach for the Coffre Animé: tried again next turn");
            return;
        }

        log($"BOSS summoning the Coffre Animé ({chest}) at cell {at} with {_apLeft} AP");
        var before = _creatures.Keys.ToHashSet();
        await CastBossSpellAsync(chest, at, level.Interval);
        _chest = _creatures.Keys.FirstOrDefault(c => !before.Contains(c));
    }

    private async Task CastBossSpellAsync(int spell, int cell, int rest)
    {
        if (await CastAsync(spell, cell))
        {
            _castCount[spell] = _castCount.GetValueOrDefault(spell) + 1;
            _cooldownUntil[spell] = _round + Math.Max(1, rest);
            DrainFightEvents();
            return;
        }

        _bossSpellRefused[spell] = _bossSpellRefused.GetValueOrDefault(spell) + 1;
        log($"BOSS {BotHub.SpellName(spell)} ({spell}) refused by the server");
    }
}
