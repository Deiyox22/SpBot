using System.Text.Json;

namespace A2B.Relay;

/// <summary>Inventory tracking (dungeon keys) and the farm / auto modes.</summary>
internal sealed partial class FightBot
{
    // A2B_MODE: "dungeon" (default: play the dungeon the player started), "farm" (stay on the map and chain fights),
    // "auto" (farm until A2B_KEYS keys are held, then loop the dungeon A2B_DUNGEON while keys remain).
    // On Zia the dungeon mode is the one entered through its NPC (the app and the site name both "Donjon").
    // A server described by a file (data/servers) may leave an activity out: the bot then farms (ServerProfile).
    private string _mode => ServerProfile.Current.Mode(Follows ? "follow" : Zia && slot.Settings.Mode == "dungeon" ? "zdungeon" : slot.Settings.Mode);

    private int _keyGid => slot.Settings.KeyGid;

    private int _keysWanted => slot.Settings.KeysWanted;

    private int _dungeonId => slot.Settings.DungeonId;
    private readonly Dictionary<long, (int Gid, long Quantity)> _items = [];
    private Dictionary<string, string>? _keyNames;
    private long _keysAtStart = -1;
    private int _fights;
    private int _level;

    private long KeysHeld => _items.Values.Where(i => i.Gid == _keyGid).Sum(i => i.Quantity);

    private string KeyName(int gid)
    {
        if (_keyNames is null)
        {
            var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "alea-keys.json");
            _keyNames = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [] : [];
        }

        return _keyNames.TryGetValue(gid.ToString(System.Globalization.CultureInfo.InvariantCulture), out var name) ? name : $"item {gid}";
    }

    private bool IsKey(int gid)
    {
        KeyName(gid);
        return _keyNames!.ContainsKey(gid.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    private void SetItem(IReadOnlyDictionary<string, object?> item)
    {
        var uid = ToLong(item["objectUID"]);
        var gid = (int)ToLong(item["objectGID"]);
        var quantity = ToLong(item["quantity"]);
        var before = _items.TryGetValue(uid, out var old) ? old.Quantity : 0;
        _items[uid] = (gid, quantity);
        NoteGain(gid, quantity - before);
        ReportKey(gid, quantity - before);
    }

    private readonly Dictionary<int, long> _keysLogged = [];

    private void ReportKey(int gid, long delta)
    {
        if (!IsKey(gid))
        {
            return;
        }

        var held = _items.Values.Where(i => i.Gid == gid).Sum(i => i.Quantity);
        CountKeysFrom(gid == _keyGid ? held - delta : KeysHeld);
        if (gid == _keyGid && _keysAtStart < 0)
        {
            _keysAtStart = held - delta;
        }

        var gained = gid == _keyGid && _keysAtStart >= 0 ? $", {held - _keysAtStart:+#;-#;0} since the bot started" : string.Empty;

        // The whole bag is sent again on each inventory refresh (125 times in one session for 60 keys): a key is logged once, then on changes.
        if (delta == 0 && _keysLogged.GetValueOrDefault(gid, -1) == held)
        {
            return;
        }

        _keysLogged[gid] = held;
        log($"KEYS {KeyName(gid)}: {held}{(delta != 0 ? $" ({delta:+#;-#})" : string.Empty)}{gained}");
    }

    /// <summary>Follows the inventory messages so the bot always knows how many keys it holds.</summary>
    private void TrackInventory(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "InventoryContentMessage" when fields["objects"] is List<object?> all:
                _items.Clear();
                foreach (var item in all.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    _items[ToLong(item["objectUID"])] = ((int)ToLong(item["objectGID"]), ToLong(item["quantity"]));
                }

                foreach (var gid in _items.Values.Select(i => i.Gid).Where(IsKey).Distinct().ToList())
                {
                    ReportKey(gid, 0);
                }

                if (_keysAtStart < 0)
                {
                    _keysAtStart = KeysHeld;
                    _keysAtStartOf = _keyGid;
                }

                break;
            case "ObjectAddedMessage" when fields["object"] is IReadOnlyDictionary<string, object?> one:
                SetItem(one);
                break;
            case "ObjectsAddedMessage" when fields["object"] is List<object?> many:
                foreach (var item in many.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    SetItem(item);
                }

                break;
            case "ObjectQuantityMessage" when _items.TryGetValue(ToLong(fields["objectUID"]), out var current):
                var delta = ToLong(fields["quantity"]) - current.Quantity;
                _items[ToLong(fields["objectUID"])] = (current.Gid, ToLong(fields["quantity"]));
                NoteGain(current.Gid, delta);
                ReportKey(current.Gid, delta);
                break;
            case "ObjectDeletedMessage" when _items.TryGetValue(ToLong(fields["objectUID"]), out var gone):
                _items.Remove(ToLong(fields["objectUID"]));
                ReportKey(gone.Gid, -gone.Quantity);
                break;
            case "GameFightEndMessage":
                _fights++;
                log($"FARM fights won or finished this session: {_fights}; keys held: {KeysHeld}/{_keysWanted} wanted ({KeyName(_keyGid)})");
                break;
            default:
                break;
        }
    }

    /// <summary>The group to fight next: the closest one on the map.</summary>
    /// <summary>What the bot knows about a kind of monster (data/monster-rules.json): its special behaviour in a fight.</summary>
    private sealed record MonsterRule(string Name, bool SwapsOnRangedHit, bool NeverMelee, bool Invulnerable, double Priority,
        long[]? KillFirst = null, string? VulnerableWhen = null, long? BaseResist = null, JsonElement? Actions = null, string? Manual = null);

    private static Dictionary<long, MonsterRule>? _rulesByKind;

    /// <summary>Whether the rules the bot learnt by itself are played: off since 21 Dec (they sent the character into melee wrongly).</summary>
    private static readonly bool PlayLearnedRules = false;

    private static Dictionary<long, (string Name, string[] Flags, int Reflect, int Reach, int Mp)>? _traits;
    private readonly HashSet<long> _described = [];

    /// <summary>Mechanics read from the game's own data for every monster (data/monster-traits.json): what its spells do.</summary>
    private (string Name, string[] Flags, int Reflect, int Reach, int Mp)? TraitsOf(long genericId)
    {
        if (_traits is null)
        {
            // Filled before it is shared: the bots of two characters may ask at the same time.
            var all = new Dictionary<long, (string Name, string[] Flags, int Reflect, int Reach, int Mp)>();
            var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "monster-traits.json");
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var entry in document.RootElement.EnumerateObject())
                {
                    var value = entry.Value;
                    all[long.Parse(entry.Name, System.Globalization.CultureInfo.InvariantCulture)] = (
                        value.GetProperty("name").GetString() ?? string.Empty,
                        value.TryGetProperty("flags", out var f) ? f.EnumerateArray().Select(x => x.GetString() ?? string.Empty).ToArray() : [],
                        value.TryGetProperty("reflect", out var r) ? r.GetInt32() : 0,
                        value.TryGetProperty("reach", out var rc) ? rc.GetInt32() : 0,
                        value.TryGetProperty("mp", out var mpv) ? mpv.GetInt32() : 3);
                }
            }

            _traits = all;
        }

        return _traits.TryGetValue(genericId, out var found) ? found : null;
    }

    /// <summary>The rule of a kind of monster: the one written by hand, else one derived from what its spells do.</summary>
    private MonsterRule? RuleOfKind(long genericId)
    {
        var written = WrittenRule(genericId);
        if (_described.Add(genericId) && TraitsOf(genericId) is { } traits && (traits.Flags.Length > 0 || written is not null))
        {
            log($"monster {traits.Name}: {string.Join(", ", traits.Flags)}{(written is null ? string.Empty : $" [rule: {written.Name}]")}");
        }

        if (written is not null)
        {
            return written;
        }

        if (TraitsOf(genericId) is not { Flags.Length: > 0 } t)
        {
            return null;
        }

        // Kill first what disturbs most: summoners, healers, pullers, those who take AP or MP.
        var priority = 1.0
            + (t.Flags.Contains("summons") ? 0.3 : 0)
            + (t.Flags.Contains("heals") ? 0.2 : 0)
            + (t.Flags.Contains("pulls") ? 0.15 : 0)
            + (t.Flags.Contains("removesAP") || t.Flags.Contains("stealsAP") ? 0.1 : 0)
            + (t.Flags.Contains("removesMP") || t.Flags.Contains("stealsMP") ? 0.1 : 0);
        return new MonsterRule(t.Name, false, false, false, Math.Min(priority, 1.6));
    }

    private MonsterRule? WrittenRule(long genericId)
    {
        if (_rulesByKind is null)
        {
            var all = new Dictionary<long, MonsterRule>();

            // The rules written by hand first; then those read off the game data for every other boss (tools/GearData/boss_rules_auto.py).
            foreach (var file in new[] { "monster-rules.json", "boss-rules-auto.json" })
            {
            var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", file);
            if (File.Exists(path))
            {
                using var document = JsonDocument.Parse(File.ReadAllText(path));
                foreach (var rule in document.RootElement.GetProperty("rules").EnumerateArray())
                {
                    bool Flag(string name) => rule.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
                    var parsed = new MonsterRule(
                        rule.GetProperty("name").GetString() ?? string.Empty,
                        Flag("swapsOnRangedHit"),
                        Flag("neverMelee") || Flag("rangeOnly"),
                        Flag("invulnerable"),
                        rule.TryGetProperty("priority", out var p) ? p.GetDouble() : 1,
                        rule.TryGetProperty("killFirst", out var kf) && kf.ValueKind == JsonValueKind.Array ? kf.EnumerateArray().Select(x => x.GetInt64()).ToArray() : null,
                        rule.TryGetProperty("vulnerableWhen", out var vw) && vw.ValueKind == JsonValueKind.String ? vw.GetString() : null,
                        rule.TryGetProperty("baseResist", out var br) && br.ValueKind == JsonValueKind.Number ? br.GetInt64() : null,
                        rule.TryGetProperty("actions", out var ac) && ac.ValueKind == JsonValueKind.Object ? ac.Clone() : null,
                        Flag("manual") ? (rule.TryGetProperty("why", out var why) ? why.GetString() : null) ?? "mécanique non gérée par le bot" : null);
                    foreach (var id in rule.GetProperty("ids").EnumerateArray())
                    {
                        all.TryAdd(id.GetInt64(), parsed);
                    }
                }
            }
            }

            _rulesByKind = all;
        }

        // Only the rules written by hand or read off the game data. The rules learnt in fights (FightBot.BossLearning.cs) are still written
        // down but no longer played (21 Dec, player's choice): Dodox, hit beside it after Nileza's swap, was "learnt" as hurt only in melee,
        // and the character walked into Nileza's group to touch it and died.
        return _rulesByKind.GetValueOrDefault(genericId) ?? (PlayLearnedRules ? LearnedRule(genericId) : null);
    }

    // Fights against bosses whose mechanics are not solved are recorded in full, to study them (data/recordings).
    private StreamWriter? _recording;

    private void StartRecording(string what)
    {
        if (_recording is not null)
        {
            return;
        }

        try
        {
            var folder = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "recordings");
            Directory.CreateDirectory(folder);
            _recording = new StreamWriter(Path.Combine(folder, $"{what}-{string.Concat(slot.Name.Where(char.IsLetterOrDigit))}-{DateTime.Now:yyyyMMdd-HHmmss}.log")) { AutoFlush = true };
            log($"recording this fight ({what}) to data/recordings");
        }
        catch (IOException)
        {
            _recording = null;
        }
    }

    private void Record(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (_recording is null || name.StartsWith("client:", StringComparison.Ordinal) && !name.StartsWith("client:Game", StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            _recording.WriteLine($"{DateTime.Now:HH:mm:ss.fff} me@{_myCell} round {_round} {name} {A2B.Protocol.SchemaDecoder.Format(fields, 0, 6, 16)}");
        }
        catch (IOException)
        {
        }
    }

    private void StopRecording()
    {
        _recording?.Dispose();
        _recording = null;
    }

    // The rule of each monster of the fight, by its fight id.
    private readonly Dictionary<long, MonsterRule> _ruleOf = [];

    private bool Swaps(long monster) => _ruleOf.TryGetValue(monster, out var r) && r.SwapsOnRangedHit;

    // Cells an enemy marked (glyphs, traps): ending a turn on one hurts or kills, so the bot never ends there.
    private readonly HashSet<int> _hazards = [];
    private readonly Dictionary<int, List<int>> _hazardById = [];

    private void MarkHazard(IReadOnlyDictionary<string, object?> mark)
    {
        if (!EnemyMark(mark) || mark["cells"] is not List<object?> cells)
        {
            return;
        }

        if (HarmlessMark((int)ToLong(mark.GetValueOrDefault("markSpellId") ?? 0L)))
        {
            return;
        }

        _deadlyGround |= ToLong(mark["markAuthorId"]) >= 0;

        var covered = new List<int>();
        foreach (var cell in cells.OfType<IReadOnlyDictionary<string, object?>>())
        {
            var center = (int)ToLong(cell["cellId"]);
            var size = (int)ToLong(cell["zoneSize"]);
            for (var c = 0; c < 560; c++)
            {
                if (Distance(center, c) <= size)
                {
                    covered.Add(c);
                }
            }
        }

        _hazardById[(int)ToLong(mark["markId"])] = covered;
        _hazards.UnionWith(covered);
        log($"enemy mark {ToLong(mark["markId"])} covers {covered.Count} cell(s): the bot will not end a turn on them");
    }

    private void ClearHazard(int markId)
    {
        if (_hazardById.Remove(markId))
        {
            _hazards.Clear();
            foreach (var covered in _hazardById.Values)
            {
                _hazards.UnionWith(covered);
            }
        }
    }

    private readonly Dictionary<long, string> _groupSig = [];
    private readonly Dictionary<string, (int Wins, int Losses)> _outcomes = [];
    private string _attackedSig = string.Empty;

    private static string Signature(IReadOnlyDictionary<string, object?> actor)
    {
        if (actor.GetValueOrDefault("staticInfos") is not IReadOnlyDictionary<string, object?> info)
        {
            return string.Empty;
        }

        var ids = new List<long>();
        if (info.GetValueOrDefault("mainCreatureLightInfos") is IReadOnlyDictionary<string, object?> main)
        {
            ids.Add(ToLong(main["genericId"]));
        }

        if (info.GetValueOrDefault("underlings") is List<object?> under)
        {
            ids.AddRange(under.OfType<IReadOnlyDictionary<string, object?>>().Select(u => ToLong(u["genericId"])));
        }

        return string.Join('-', ids.Order());
    }

    private string OutcomesPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "outcomes." + string.Concat(slot.Name.Where(char.IsLetterOrDigit)) + ".json");

    private void LoadOutcomes()
    {
        try
        {
            _outcomes.Clear();
            if (File.Exists(OutcomesPath))
            {
                foreach (var (sig, pair) in JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(OutcomesPath)) ?? [])
                {
                    _outcomes[sig] = (pair[0], pair[1]);
                }
            }

            PublishOutcomes();
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
        }
    }

    /// <summary>Remembers whether the character won or died against the group it attacked, so it stops picking fights it loses.</summary>
    private void RecordOutcome(IReadOnlyDictionary<string, object?> fields)
    {
        if (string.IsNullOrEmpty(_attackedSig) || fields.GetValueOrDefault("results") is not List<object?> results)
        {
            return;
        }

        var mine = results.OfType<IReadOnlyDictionary<string, object?>>().FirstOrDefault(r => r.TryGetValue("id", out var id) && ToLong(id) == _me);
        if (mine is null)
        {
            return;
        }

        var won = ToLong(mine["outcome"]) == 2;
        if (!won && _leftByPlayer)
        {
            // Left because the player asked: says nothing of what the bot can beat.
            return;
        }

        var (wins, losses) = _outcomes.GetValueOrDefault(_attackedSig);
        _outcomes[_attackedSig] = won ? (wins + 1, losses) : (wins, losses + 1);
        log($"FARM group {_attackedSig}: {(won ? "won" : "lost")} (now {_outcomes[_attackedSig].Wins} won, {_outcomes[_attackedSig].Losses} lost)");
        SaveOutcomes();
    }

    private void SaveOutcomes()
    {
        PublishOutcomes();
        try
        {
            File.WriteAllText(OutcomesPath, JsonSerializer.Serialize(_outcomes.ToDictionary(e => e.Key, e => new[] { e.Value.Wins, e.Value.Losses })));
        }
        catch (IOException)
        {
        }
    }

    /// <summary>Whether the groups of this kind have beaten the character more often than not.</summary>
    private bool Dangerous(long group) =>
        _groupSig.TryGetValue(group, out var sig) && _outcomes.TryGetValue(sig, out var o) && o.Losses >= 2 && o.Losses > o.Wins;

    private readonly HashSet<long> _failedGroups = [];

    /// <summary>Gives the interface what the bot knows.</summary>
    private void Publish()
    {
        CountKeysFrom(KeysHeld);
        PublishTable();
        slot.Current = new BotHub.Snapshot
        {
            Connected = true,
            Map = _mapId,
            Level = _level,
            MapName = BotHub.MapName(_mapId),
            DungeonName = BotHub.DungeonName(_dungeonId),
            Cell = _myCell,
            InFight = _inFight,
            Monsters = _monsters.Count,
            Groups = _groups.Count,
            Fights = _fights,
            Runs = _runs,
            Looping = _looping,
            KeyName = KeyName(_keyGid),
            KeysHeld = KeysHeld,
            KeysGained = _keysAtStart < 0 ? 0 : KeysHeld - _keysAtStart,
            Keys = _items.Values.Where(i => IsKey(i.Gid)).GroupBy(i => i.Gid).Select(g => new BotHub.KeyStock(g.Key, KeyName(g.Key), g.Sum(i => i.Quantity))).ToList(),
            Life = _inFight && _hp.TryGetValue(_me, out var life) ? life : _life,
            LifeMax = _lifeMax,
            Ap = _turnTotal.TryGetValue(ApStat, out var ap) && ap > 0 ? ap : _myStats.GetValueOrDefault(ApStat).Total,
            Mp = _turnTotal.TryGetValue(MpStat, out var mp) && mp > 0 ? mp : _myStats.GetValueOrDefault(MpStat).Total,
            Kamas = _kamas,
            XpPercent = _xpNext > _xpFloor ? Math.Clamp(100.0 * (_xp - _xpFloor) / (_xpNext - _xpFloor), 0, 100) : 0,
            XpLeft = Math.Max(0, _xpNext - _xp),
            Pods = _pods,
            PodsMax = _podsMax,
            Wisdom = _myStats.GetValueOrDefault(12).Total,
            Prospecting = _myStats.GetValueOrDefault(48).Total,
        };
        PublishDetails();
        PublishBossSpells();
    }

    private readonly List<(long Element, long Skill, long Instance)> _interactives = [];

    /// <summary>Remembers the map's interactive elements (doors, zaaps…) with the skills they offer.</summary>
    private void ReadInteractives(IReadOnlyDictionary<string, object?> fields)
    {
        _interactives.Clear();
        if (fields.GetValueOrDefault("interactiveElements") is not List<object?> elements)
        {
            return;
        }

        foreach (var element in elements.OfType<IReadOnlyDictionary<string, object?>>())
        {
            if (element["enabledSkills"] is not List<object?> skills)
            {
                continue;
            }

            foreach (var skill in skills.OfType<IReadOnlyDictionary<string, object?>>())
            {
                _interactives.Add((ToLong(element["elementId"]), ToLong(skill["skillId"]), ToLong(skill["skillInstanceUid"])));
            }
        }
    }

    private string DoorsPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "exit-doors.json");

    private Dictionary<string, string> LoadDoors()
    {
        try
        {
            return File.Exists(DoorsPath) ? JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(DoorsPath)) ?? [] : [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return [];
        }
    }

    /// <summary>The player used an interactive element: its request is kept, so the bot can send exactly the same to use it.</summary>
    private void LearnDoor(byte[] body)
    {
        var doors = LoadDoors();
        doors[_mapId.ToString(System.Globalization.CultureInfo.InvariantCulture)] = $"{Convert.ToHexString(body)}@{_myCell}";
        try
        {
            File.WriteAllText(DoorsPath, JsonSerializer.Serialize(doors));
        }
        catch (IOException)
        {
        }

        log($"interactive element used by the player on map {_mapId} from cell {_myCell}: request {Convert.ToHexString(body)} kept");
    }

    private static byte[] VarUint(long value)
    {
        var bytes = new List<byte>();
        var v = (ulong)value;
        while (v >= 0x80)
        {
            bytes.Add((byte)((v & 0x7F) | 0x80));
            v >>= 7;
        }

        bytes.Add((byte)v);
        return bytes.ToArray();
    }

    /// <summary>
    /// Leaves the dungeon by its exit door (the interactive element of skill 184 on the room the boss fight returns to, which the
    /// player's client was seen using), which takes the character back out into the world.
    /// </summary>
    private async Task ExitDungeonAsync()
    {
        await Task.Delay(1500, _token);
        log($"interactive elements here: {string.Join(", ", _interactives.Select(i => $"element {i.Element} skill {i.Skill} instance {i.Instance}"))}");
        byte[] body;
        if (LoadDoors().TryGetValue(_mapId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var learned))
        {
            // Exactly what the player's client sent for this map's exit.
            var parts = learned.Split('@');
            body = Convert.FromHexString(parts[0]);
            var standOn = parts.Length > 1 ? int.Parse(parts[1], System.Globalization.CultureInfo.InvariantCulture) : -1;
            if (standOn >= 0 && _myCell >= 0 && _myCell != standOn)
            {
                // The client walks next to the door first; the server refuses the door from anywhere else.
                log($"walking to the exit door (cell {standOn})");
                Tell("Va à la salle suivante", "Salle finie : marche vers la porte.");
                await RoamAsync(() => [standOn]);
            }

            log("leaving the dungeon with the request the player's client sent");
        }
        else
        {
            var door = _interactives.FirstOrDefault(i => i.Skill == 184);
            if (door == default)
            {
                log($"no exit door found on map {_mapId}: use the exit once by hand, the bot will remember it");
                return;
            }

            log($"leaving the dungeon by its exit door (element {door.Element}): if it fails, use the exit once by hand, the bot will remember it");
            body = VarUint(door.Element).Concat(VarUint(door.Instance)).ToArray();
        }

        await upstream.InjectAsync(schemas.IdOf("InteractiveUseRequestMessage"), body, _me, false, _token);
        if (!await WaitAsync((name, _) => name == "CurrentMapMessage", 8))
        {
            log("the exit door did not take the character out");
        }
    }

    private long NextGroup()
    {
        var open = _groups.Where(g => !_failedGroups.Contains(g.Key) && !Dangerous(g.Key) && !Skips(g.Key)).ToList();
        if (open.Count == 0)
        {
            // Every group here has beaten the character: take the one it lost against the least.
            open = _groups.Where(g => !_failedGroups.Contains(g.Key) && !Skips(g.Key)).OrderBy(g => _outcomes.GetValueOrDefault(_groupSig.GetValueOrDefault(g.Key, string.Empty)).Losses).ToList();
        }

        if (open.Count == 0)
        {
            _failedGroups.Clear();
            open = _groups.Where(g => !Skips(g.Key)).DefaultIfEmpty(_groups.First()).ToList();
        }

        return FirstOfTour(open);
    }

    /// <summary>In auto mode, starts the dungeon loop once enough keys have been dropped.</summary>
    private async Task<bool> MaybeStartDungeonAsync()
    {
        ShowTourment();
        if (_mode is "table" or "route" or "dungeon" or "auto" && !_looping && !_inFight && !BotHub.IsDungeonMap(_mapId))
        {
            await RefreshKeyRingAsync();
        }

        if (_mode == "table")
        {
            return await MaybeStartTableAsync();
        }

        if (_mode == "route")
        {
            return MaybeStartRoute();
        }

        // Out of keys, the player may want them bought at the auction house (dungeon mode: enough for the wanted runs; auto: the wanted keys).
        var lacking = _mode == "dungeon" ? TeamKeys < KeysPerRun : TeamKeys < Math.Max(_keysWanted, KeysPerRun);
        var toBuy = Math.Max(slot.Settings.KeysWanted, KeysPerRun) - TeamKeys;
        if (_mode is "dungeon" or "auto" && lacking && !_looping && !OpensWithoutKey(_dungeonId) && ShopDue(toBuy))
        {
            await BuyKeysAsync(toBuy);
            if (_mode == "dungeon" && TeamKeys < KeysPerRun)
            {
                var reason = $"plus assez de {KeyName(_keyGid)} ({KeysPerRun} par entrée) et aucune achetée{(_shopWhy.Length > 0 ? $" : {_shopWhy}" : string.Empty)} (prix max {slot.Settings.KeyPriceMax} kamas, budget du jour {slot.Settings.KeyBudget})";
                slot.SetPaused(true, reason);
                log($"stopped by itself: {reason}");
                return false;
            }
        }

        // Dungeon mode: one entry's keys are enough. Auto mode: wait for the wanted number of keys. Never from inside a dungeon.
        // With a companion an entry takes two keys, from either bag: with one, the door stayed shut, tried every 5 s (20 Dec).
        var ready = _mode == "dungeon" ? TeamKeys >= KeysPerRun || OpensWithoutKey(_dungeonId)
            : _mode == "auto" && ((TeamKeys >= _keysWanted && TeamKeys >= KeysPerRun) || KeyRing);
        if (!ready || _looping || _dungeonDone || BotHub.IsDungeonMap(_mapId) || _inFight)
        {
            if (_mode == "auto" && TeamKeys >= _keysWanted && TeamKeys < KeysPerRun && _companionKeyTold != _keyGid)
            {
                log($"AUTO {TeamKeys} key(s) of {KeyName(_keyGid)} for two characters: farming on until there are {KeysPerRun}");
                _companionKeyTold = _keyGid;
            }

            return false;
        }

        _companionKeyTold = 0;

        if (TourmentClosed(_dungeonId))
        {
            var reason = $"{BotHub.DungeonName(_dungeonId)} n'est pas ouvert en Tourment";
            log($"TOURMENT stop: {reason}");
            slot.SetPaused(true, reason);
            return false;
        }

        _looping = true;
        _runs = 0;
        _dungeonDone = true;
        _tourmentRefused = 0;
        _lastEntry = schemasEncode();
        log($"{_mode.ToUpperInvariant()} {KeysHeld} keys held{(OpensWithoutKey(_dungeonId) ? ", opens without a bag key" : string.Empty)}: starting the dungeon loop ({BotHub.DungeonName(_dungeonId)}){EntryText(_dungeonId)}");
        return true;
    }

    private int _companionKeyTold;

    /// <summary>
    /// The companion that plays beside this character, when its bag is known and it has no active key ring, else null.
    /// </summary>
    private BotHub.Slot? KeyMate() =>
        IsCompanion || !_duoSeen || _keyGid <= 0 || !BotHub.Slots.TryGetValue(slot.Id + "-duo", out var mate) || mate.KeyRing.StartsWith("Actif", StringComparison.Ordinal)
        || (mate.Current.Keys.Count == 0 && mate.Current.KeysHeld == 0 && mate.Current.Fights == 0) ? null : mate;

    /// <summary>Keys one entry takes: one per character, taken from either bag.</summary>
    private int KeysPerRun => KeyMate() is null ? 1 : 2;

    /// <summary>The dungeon's keys held by this character and its companion together.</summary>
    private long TeamKeys => KeysHeld + (KeyMate()?.Current.Keys.Where(k => k.Gid == _keyGid).Sum(k => k.Quantity) ?? 0);

    /// <summary>The entry into the dungeon followed: the finder's, or a Tourment's at the tier chosen.</summary>
    private byte[] schemasEncode() => EntryFor(_dungeonId).Body;
}
