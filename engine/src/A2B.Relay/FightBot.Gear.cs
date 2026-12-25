using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Auto-equip: while a fight is being prepared (the only moment a companion may act for itself, and one where the game lets gear be changed),
/// the character puts on the wisdom and prospecting gear it owns. Switched off, it puts back what it wore before.
/// </summary>
internal sealed partial class FightBot
{
    private readonly Dictionary<long, GearItem> _gear = [];
    private readonly HashSet<long> _gearRefused = [];
    private GearPicker? _gearPicker;
    private bool _gearBroken;
    private int _wearSetTries;
    private int _gearLevel;
    private string _gearChecked = string.Empty;

    private static GearItem ReadGear(IReadOnlyDictionary<string, object?> item) => new(
        ToLong(item["objectUID"]),
        (int)ToLong(item["objectGID"]),
        (int)ToLong(item["position"]),
        (item["effects"] as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>()
            .Select(e => ((int)ToLong(e["actionId"]), e.TryGetValue("value", out var value) && value is not null and not string ? (int)ToLong(value) : 0))
            .ToList());

    private void TrackGear(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "InventoryContentMessage" when fields["objects"] is List<object?> all:
                _gear.Clear();
                foreach (var item in all.OfType<IReadOnlyDictionary<string, object?>>().Select(ReadGear))
                {
                    _gear[item.Uid] = item;
                }

                break;
            case "ObjectsAddedMessage" when fields["object"] is List<object?> many:
                foreach (var item in many.OfType<IReadOnlyDictionary<string, object?>>().Select(ReadGear))
                {
                    _gear[item.Uid] = item;
                }

                break;
            case "ObjectAddedMessage" or "ObjectModifiedMessage" when fields["object"] is IReadOnlyDictionary<string, object?> one:
                var read = ReadGear(one);
                _gear[read.Uid] = read;
                break;
            case "ObjectDeletedMessage":
                _gear.Remove(ToLong(fields["objectUID"]));
                break;
            case "ObjectMovementMessage" when _gear.TryGetValue(ToLong(fields["objectUID"]), out var moved):
                var position = (int)ToLong(fields["position"]);
                if (position != GearPicker.Bag)
                {
                    foreach (var other in _gear.Values.Where(i => i.Position == position && i.Uid != moved.Uid).ToList())
                    {
                        _gear[other.Uid] = other with { Position = GearPicker.Bag };
                    }
                }

                _gear[moved.Uid] = moved with { Position = position };
                break;
            default:
                break;
        }

        if (name is "ObjectAddedMessage" or "ObjectsAddedMessage" or "InventoryContentMessage")
        {
            GotFarmGear();
            GotFarmSet();
        }
    }

    /// <summary>
    /// A piece of the set the Farm mode is after came: the monsters are narrowed to the pieces still missing; with none missing the goal is
    /// reached and the set is put on (auto-equip off so it stays).
    /// </summary>
    private void GotFarmSet()
    {
        if (slot.Settings.FarmSet <= 0 || _gear.Count == 0 || SetBook.Get(slot.Settings.FarmSet) is not { } set)
        {
            return;
        }

        var owned = _gear.Values.Select(i => i.Gid).ToHashSet();
        var monsters = SetBook.MonstersFor(set, owned);
        if (monsters.Count > 0)
        {
            if (slot.Settings.FarmAdded.Any(m => !monsters.Contains(m)))
            {
                slot.Settings.SetFarmGoal(monsters);
                slot.SaveSettings();
                var missing = SetBook.Droppable(set).Count(g => !owned.Contains(g));
                log($"FARM set {set.Name}: {missing} piece(s) still to drop, {monsters.Count} monster(s) farmed");
                Tell("Panoplie à farmer", $"{set.Name} : il manque {missing} pièce(s).");
            }

            return;
        }

        slot.Settings.FarmSet = 0;
        slot.Settings.SetFarmGoal(null);
        slot.SaveSettings();
        slot.SetAutoGear(false);
        slot.GearBefore = null;
        slot.SaveGear();
        slot.WearSet = set.Id;
        log($"FARM set goal reached: {set.Name}, every piece that drops is in the bag; put on out of a fight");
        Tell("Panoplie obtenue", $"{set.Name} : toutes les pièces sont là, le bot la met.");
    }

    /// <summary>The piece of gear the Farm mode was after is in the bag: the goal is reached, the bot farms on and wears it from the next fight.</summary>
    private void GotFarmGear()
    {
        var wanted = slot.Settings.FarmGear;
        if (wanted <= 0 || !_gear.Values.Any(i => i.Gid == wanted))
        {
            return;
        }

        var name = DropBook.Pieces.TryGetValue(wanted, out var piece) ? piece.Name : $"item {wanted}";
        slot.Settings.FarmGear = 0;
        slot.Settings.SetFarmGoal(null);
        slot.SaveSettings();
        if (!slot.AutoGear)
        {
            slot.SetAutoGear(true);
        }

        log($"FARM gear goal reached: {name} is in the bag; worn from the next fight if it gives more {GearPicker.Goal}");
        Tell("Équipement obtenu", $"{name} est dans le sac : le bot le met au prochain combat s'il est meilleur.");
    }

    /// <summary>The level and the gear owned and worn: while it stays the same there is nothing to choose again.</summary>
    private string GearState(GearPicker picker) => _level + " " + string.Join(' ', _gear.Values.Where(i => picker.Knows(i.Gid)).OrderBy(i => i.Uid).Select(i => $"{i.Uid}@{i.Position}"));

    private List<GearItem> WornGear() => _gear.Values.Where(i => GearPicker.IsGearSlot(i.Position)).ToList();

    /// <summary>Changes the gear if the player asked for it. Whatever goes wrong here, the fight goes on.</summary>
    private async Task PrepareGearAsync()
    {
        if (_gearBroken || _gear.Count == 0 || _level <= 0 || (!slot.AutoGear && slot.GearBefore is null))
        {
            return;
        }

        try
        {
            _gearPicker ??= GearPicker.Load(Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-gear.json"));
            if (_gearPicker is null)
            {
                _gearBroken = true;
                log("gear: data/alea-gear.json is missing, auto-equip is off");
                return;
            }

            if (_level != _gearLevel)
            {
                _gearLevel = _level;
                _gearRefused.Clear();
            }

            if (slot.AutoGear)
            {
                await WearBestGearAsync(_gearPicker);
            }
            else
            {
                await WearFormerGearAsync(_gearPicker);
            }
        }
        catch (Exception e) when (e is InvalidOperationException or IOException or JsonException or KeyNotFoundException)
        {
            _gearBroken = true;
            log($"gear: auto-equip stopped until the next connection ({e.Message})");
        }
    }

    private async Task WearBestGearAsync(GearPicker picker)
    {
        if (slot.GearBefore is null)
        {
            slot.GearBefore = WornGear().ToDictionary(i => i.Position, i => i.Uid);
            slot.SaveGear();
        }

        if (GearState(picker) == _gearChecked)
        {
            return;
        }

        var before = picker.Total(WornGear());
        var changes = 0;
        var clock = System.Diagnostics.Stopwatch.StartNew();

        // After a refusal the choice is made again without the piece refused.
        while (clock.ElapsedMilliseconds < 8000)
        {
            var best = picker.Best(_gear.Values, _level, _gearRefused);
            var refused = false;
            foreach (var (position, item) in best.Where(b => b.Value.Position != b.Key))
            {
                var accepted = await MoveGearAsync(picker, item, position);
                if (accepted is null)
                {
                    return;
                }

                changes += accepted == true ? 1 : 0;
                refused |= accepted == false;
            }

            if (!refused)
            {
                _gearChecked = GearState(picker);
                break;
            }
        }

        if (changes > 0)
        {
            log($"gear: {changes} piece(s) put on, {GearPicker.Goal} from gear {before:0} -> {picker.Total(WornGear()):0}");
        }
    }

    private async Task WearFormerGearAsync(GearPicker picker)
    {
        var former = slot.GearBefore!;
        foreach (var item in WornGear().Where(i => !former.ContainsKey(i.Position)))
        {
            if (await MoveGearAsync(picker, item, GearPicker.Bag) is null)
            {
                return;
            }
        }

        foreach (var (position, uid) in former)
        {
            if (_gear.TryGetValue(uid, out var item) && item.Position != position && await MoveGearAsync(picker, item, position) is null)
            {
                return;
            }
        }

        _gearChecked = string.Empty;
        slot.GearBefore = null;
        slot.SaveGear();
        log("gear: the former gear is back on");
    }

    /// <summary>
    /// Puts on the set the player chose (site or app, "Équiper cette panoplie"), out of a fight: each piece owned that the level allows, in
    /// its slot. Pieces missing or too high are named in the journal; the rest of the gear stays as it is.
    /// </summary>
    private async Task WearSetAsync()
    {
        var id = slot.WearSet;

        // Only once the character is in game on a map: right after the connection the server does not answer the moves yet.
        if (id <= 0 || _inFight || _gear.Count == 0 || _level <= 0 || !_mapReady || _myCell < 0)
        {
            return;
        }

        slot.WearSet = 0;
        _gearPicker ??= GearPicker.Load(Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-gear.json"));
        if (SetBook.Get(id) is not { } set || _gearPicker is not { } picker)
        {
            log($"GEAR set {id}: unknown, nothing put on");
            return;
        }

        _gearBroken = false;
        var taken = new HashSet<int>();
        var on = 0;
        var silent = false;
        var left = new List<string>();
        foreach (var gid in set.Items)
        {
            var mine = _gear.Values.Where(i => i.Gid == gid).ToList();
            if (mine.Count == 0)
            {
                left.Add(ItemBook.Name(gid) + " (absent)");
                continue;
            }

            if (mine.FirstOrDefault(i => GearPicker.IsGearSlot(i.Position)) is { } worn)
            {
                taken.Add(worn.Position);
                continue;
            }

            if (ItemBook.Of(gid).Level > _level)
            {
                left.Add(ItemBook.Name(gid) + $" (niveau {ItemBook.Of(gid).Level})");
                continue;
            }

            var position = picker.PositionsOf(gid).Where(p => !taken.Contains(p)).DefaultIfEmpty(-1).First();
            if (position < 0)
            {
                left.Add(ItemBook.Name(gid) + " (pas de place)");
                continue;
            }

            taken.Add(position);

            // A piece without an answer does not stop the others: the set is looked at again below and asked once more.
            var accepted = await MoveGearAsync(picker, mine[0], position);
            silent |= accepted is null;
        }

        _gearBroken = false;
        _gearChecked = string.Empty;
        await Task.Delay(500, _token);
        on = set.Items.Count(g => _gear.Values.Any(i => i.Gid == g && GearPicker.IsGearSlot(i.Position)));
        if (silent && _wearSetTries < 2 && on < set.Items.Count(g => _gear.Values.Any(i => i.Gid == g)))
        {
            _wearSetTries++;
            slot.WearSet = id;
            log($"GEAR set {set.Name}: some moves got no answer, trying again ({_wearSetTries}/2)");
            return;
        }

        _wearSetTries = 0;
        log($"GEAR set {set.Name}: {on}/{set.Items.Length} piece(s) worn{(left.Count > 0 ? "; not put on: " + string.Join(", ", left) : string.Empty)}");
        Tell("Panoplie", $"{set.Name} : {on} pièce(s) sur {set.Items.Length} portée(s).{(left.Count > 0 ? " Pas mises : " + string.Join(", ", left) + "." : string.Empty)}");
    }

    /// <summary>Moves one piece: true when the server did it, false when it refused, null when it did not answer (nothing more is tried).</summary>
    private async Task<bool?> MoveGearAsync(GearPicker picker, GearItem item, int position)
    {
        bool? accepted = null;
        long reason = 0;
        await Task.Delay(100, _token);
        await SendAsync("ObjectSetPositionMessage", new Dictionary<string, object?> { ["objectUID"] = item.Uid, ["position"] = position, ["quantity"] = 1 });
        await WaitAsync(
            (name, fields) =>
            {
                if (name == "ObjectErrorMessage")
                {
                    accepted = false;
                    reason = ToLong(fields["reason"]);
                }
                else if ((name == "ObjectMovementMessage" && ToLong(fields["objectUID"]) == item.Uid)
                    || (name is "ObjectAddedMessage" or "ObjectModifiedMessage" or "ObjectQuantityMessage" or "ObjectDeletedMessage" && _gear.Values.Any(i => i.Gid == item.Gid && i.Position == position)))
                {
                    // One piece of a pile, or one joining a pile, comes back under another number.
                    accepted = true;
                }

                return accepted is not null;
            },
            2);
        if (accepted is null)
        {
            _gearBroken = true;
            log($"gear: no answer for {picker.NameOf(item.Gid)}, auto-equip stopped until the next connection");
        }
        else if (accepted == false)
        {
            _gearRefused.Add(item.Uid);
            log($"gear: {picker.NameOf(item.Gid)} refused (reason {reason})");
        }
        else
        {
            log($"gear: {picker.NameOf(item.Gid)} {(position == GearPicker.Bag ? "taken off" : "put on")}");
        }

        return accepted;
    }
}
