using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// Zia: a dungeon entered through its NPC, the way the player does it (RetroZia, 19 Dec, 19:33, Donjon des Squelettes: on map 82314497
/// a word with NPC -1, its one reply, and the character is in the first room; each fight won sends it to the next room, the last one back
/// outside). The bot learns each entry from the player's own (the map, the NPC, the replies chosen) and plays it again in a loop: it walks
/// (or takes a zaap) to that map, speaks to the NPC, answers as the player did, and fights room after room.
/// Kept in data/&lt;game&gt;/npc-dungeons.json: {dungeon id: {map, npc, action, replies}}.
/// </summary>
internal sealed partial class FightBot
{
    internal sealed record NpcEntry(long Map, int Npc, int Action, int[] Replies, RouteStep[]? Route = null);

    /// <summary>
    /// One map of the way to an NPC that walking alone does not find (Pyramide d'Ombre, 19 Dec: from 88083210 a cell, 344, leads under the
    /// ground, then a maze of cells and edges to the NPC): from <paramref name="From"/>, the cell to step on (-1: the edge towards
    /// <paramref name="To"/>), and the map that leads to.
    /// </summary>
    internal sealed record RouteStep(long From, int Cell, long To, long Arrived)
    {
        /// <summary>The door to use there, from <see cref="Cell"/> (the client's own map of the world, Dofus 3); 0: none.</summary>
        public long Element { get; init; }
    }

    /// <summary>What the client says of a dungeon's NPC (tools/ZiaData/npcdungeons.py): its id, the replies that let in, the maps to look on.</summary>
    internal sealed record NpcGuide(int Npc, int[] Replies, long[] Near)
    {
        /// <summary>Said only after one of <see cref="Replies"/> ("Oui.").</summary>
        public int[] Confirm { get; init; } = [];

        /// <summary>Dofus 3: the client does not say who the keeper is; whoever stands at the door is asked, one after the other.</summary>
        public bool Any { get; init; }

        /// <summary>The doors and cells that lead to the keeper from the last map walking alone finds.</summary>
        public RouteStep[]? Route { get; init; }
    }

    /// <summary>The NPCs of this map spoken to already, without what was looked for.</summary>
    private readonly HashSet<long> _npcAsked = [];

    private static Dictionary<int, NpcGuide>? _npcGuides;
    private static Dictionary<int, long>? _npcMaps;

    /// <summary>The NPCs on this map: their id in the client's data, and the one they have on the map.</summary>
    private readonly Dictionary<int, long> _npcHere = [];

    /// <summary>The maps looked on for the NPC of <see cref="_npcSearchFor"/>, where it was not.</summary>
    private readonly HashSet<long> _npcTried = [];
    private int _npcSearchFor;

    private static readonly object NpcGate = new();
    private Dictionary<int, NpcEntry>? _npcEntries;
    private (long Map, int Npc, int Action, List<int> Replies, DateTime At)? _npcTalk;
    private int _npcFailures;
    private DateTime _npcNextTry = DateTime.MinValue;

    /// <summary>The last maps left, and how (for the way to an NPC), and the edge the player's client last asked for.</summary>
    private readonly List<RouteStep> _trail = [];
    private (long Map, DateTime At) _clientChangeMap;
    private int _routeFailures;
    private DateTime _clientDoorAt;

    /// <summary>The cells of this map that lead on by themselves (MapExitCellsMessage), and those stepped on already, off the way learned.</summary>
    private (long Map, List<int> Cells) _exitCells;
    private readonly HashSet<(long Map, int Cell)> _exitCellsTried = [];

    private string NpcPath => Path.Combine(BotHub.DataDir, "npc-dungeons.json");

    private static string NpcMapsPath => Path.Combine(BotHub.DataDir, "npc-maps.json");

    private static Dictionary<int, NpcGuide> NpcGuides()
    {
        lock (NpcGate)
        {
            if (_npcGuides is null)
            {
                _npcGuides = [];
                try
                {
                    var path = Path.Combine(BotHub.DataDir, "npc-dungeon-guide.json");
                    if (File.Exists(path))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(path));
                        foreach (var d in doc.RootElement.EnumerateObject())
                        {
                            _npcGuides[int.Parse(d.Name, CultureInfo.InvariantCulture)] = new NpcGuide(
                                d.Value.GetProperty("npc").GetInt32(),
                                [.. d.Value.GetProperty("replies").EnumerateArray().Select(r => r.GetInt32())],
                                [.. d.Value.GetProperty("near").EnumerateArray().Select(r => r.GetInt64())])
                            {
                                Confirm = d.Value.TryGetProperty("confirm", out var yes) ? [.. yes.EnumerateArray().Select(r => r.GetInt32())] : [],
                                Any = d.Value.TryGetProperty("any", out var any) && any.GetBoolean(),
                                Route = d.Value.TryGetProperty("route", out var steps) ? [.. steps.EnumerateArray().Select(s => new RouteStep(s.GetProperty("from").GetInt64(), s.GetProperty("cell").GetInt32(), s.GetProperty("to").GetInt64(), s.GetProperty("arrived").GetInt64()) { Element = s.GetProperty("element").GetInt64() })] : null,
                            };
                        }
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException or KeyNotFoundException)
                {
                }
            }

            return _npcGuides;
        }
    }

    /// <summary>Where each NPC was seen (its id in the client's data: the map), kept in npc-maps.json.</summary>
    private static Dictionary<int, long> NpcMaps()
    {
        lock (NpcGate)
        {
            if (_npcMaps is null)
            {
                try
                {
                    _npcMaps = File.Exists(NpcMapsPath)
                        ? (JsonSerializer.Deserialize<Dictionary<string, long>>(File.ReadAllText(NpcMapsPath)) ?? []).ToDictionary(e => int.Parse(e.Key, CultureInfo.InvariantCulture), e => e.Value)
                        : [];
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException)
                {
                    _npcMaps = [];
                }
            }

            return _npcMaps;
        }
    }

    /// <summary>An actor of the map: an NPC is noted, with where it stands, for the dungeons' entries.</summary>
    private void NoteNpcActor(IReadOnlyDictionary<string, object?> actor)
    {
        NoteBibiblop(actor);
        NoteLorkos(actor);
        NoteSpeaker(actor);
        if (!Zia || actor["$type"] is not string type || !type.Contains("Npc", StringComparison.Ordinal) || !actor.TryGetValue("npcId", out var id) || id is null)
        {
            return;
        }

        var npc = (int)ToLong(id);
        _npcHere[npc] = ToLong(actor["contextualId"]);
        var known = NpcMaps();
        lock (NpcGate)
        {
            if (known.TryGetValue(npc, out var map) && map == _mapId || _mapId == 0)
            {
                return;
            }

            known[npc] = _mapId;
            try
            {
                File.WriteAllText(NpcMapsPath, JsonSerializer.Serialize(known.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value)));
            }
            catch (IOException)
            {
            }
        }
    }

    private Dictionary<int, NpcEntry> NpcEntries()
    {
        lock (NpcGate)
        {
            if (_npcEntries is null)
            {
                _npcEntries = [];
                try
                {
                    if (File.Exists(NpcPath))
                    {
                        foreach (var (id, e) in JsonSerializer.Deserialize<Dictionary<string, NpcEntry>>(File.ReadAllText(NpcPath)) ?? [])
                        {
                            _npcEntries[int.Parse(id, CultureInfo.InvariantCulture)] = e;
                        }
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException)
                {
                    log($"DUNGEON npc-dungeons.json not read ({e.Message})");
                }
            }

            return _npcEntries;
        }
    }

    /// <summary>The player speaks to an NPC (NpcGenericActionRequestMessage: npcId int, npcActionId byte, npcMapId double).</summary>
    private void NoteNpcTalk(byte[] body)
    {
        if (!Zia || body.Length < 13)
        {
            return;
        }

        _npcTalk = (_mapId, BinaryPrimitives.ReadInt32BigEndian(body), body[4], [], DateTime.UtcNow);
    }

    /// <summary>The player's answer in the NPC's window (NpcDialogReplyMessage: replyId VarUhInt).</summary>
    private void NoteNpcReply(byte[] body)
    {
        if (_npcTalk is not { } talk || body.Length == 0)
        {
            return;
        }

        long value = 0;
        for (var i = 0; i < Math.Min(5, body.Length); i++)
        {
            value |= (long)(body[i] & 0x7F) << (7 * i);
            if ((body[i] & 0x80) == 0)
            {
                break;
            }
        }

        talk.Replies.Add((int)value);
        _npcTalk = talk with { At = DateTime.UtcNow };
    }

    /// <summary>The player's client asks for the next map by an edge (ChangeMapMessage: mapId double first).</summary>
    private void NoteClientChangeMap(byte[] body)
    {
        if (body.Length >= 8 && BinaryPrimitives.ReadDoubleBigEndian(body) is var map && map > 0 && map < 1e12)
        {
            _clientChangeMap = ((long)map, DateTime.UtcNow);
        }
    }

    /// <summary>A map left: how (an edge asked for, else the cell stood on, which led on), kept for the way to an NPC.</summary>
    private void NoteTrail(long map)
    {
        if (!Zia || map == _mapId || _mapId == 0)
        {
            return;
        }

        var edge = DateTime.UtcNow - _clientChangeMap.At < TimeSpan.FromSeconds(5) ? _clientChangeMap.Map : 0;
        var door = DateTime.UtcNow - _clientDoorAt < TimeSpan.FromSeconds(8);
        _clientChangeMap = default;
        _clientDoorAt = default;
        _trail.Add(new RouteStep(_mapId, door ? -2 : edge != 0 ? -1 : _myCell, edge, map));
        if (_trail.Count > 60)
        {
            _trail.RemoveAt(0);
        }
    }

    /// <summary>
    /// The way the player took to the NPC's map, without its detours (a map seen twice: what was between is dropped), from the last map of
    /// the client's guide (outside); null when it holds no cell (walking alone finds it).
    /// </summary>
    private RouteStep[]? TrailTo(long npcMap, int dungeon)
    {
        var route = new List<RouteStep>();
        foreach (var step in _trail)
        {
            var seen = route.FindIndex(r => r.From == step.From);
            if (seen >= 0)
            {
                route.RemoveRange(seen, route.Count - seen);
            }

            route.Add(step);
        }

        if (route.Count == 0 || route[^1].Arrived != npcMap)
        {
            return null;
        }

        var near = NpcGuides().GetValueOrDefault(dungeon)?.Near ?? [];
        var start = route.FindLastIndex(r => near.Contains(r.From) && r.Cell >= 0);
        if (start < 0)
        {
            start = route.FindIndex(r => r.Cell >= 0);
        }

        return start < 0 ? null : [.. route.Skip(start)];
    }

    /// <summary>A new map right after a word with an NPC: when it is a dungeon's, that is how the dungeon is entered.</summary>
    private void NoteNpcEntry(long map)
    {
        NoteHallWay(map);
        NoteTrail(map);
        if (map != _mapId)
        {
            _npcHere.Clear();
            _npcAsked.Clear();
        }

        if (_npcTalk is not { } talk || DateTime.UtcNow - talk.At > TimeSpan.FromSeconds(4) || map == talk.Map)
        {
            return;
        }

        _npcTalk = null;
        if (BotHub.DungeonOf(map) is not { } dungeon || BotHub.DungeonOf(talk.Map) == dungeon)
        {
            return;
        }

        var route = TrailTo(talk.Map, dungeon) ?? NpcEntries().GetValueOrDefault(dungeon)?.Route;
        if (!SaveNpcEntry(dungeon, new NpcEntry(talk.Map, talk.Npc, talk.Action, [.. talk.Replies], route)))
        {
            return;
        }

        log($"DUNGEON learned how to enter {BotHub.DungeonName(dungeon)}: NPC {talk.Npc} on map {talk.Map}, replies {string.Join(",", talk.Replies)}"
            + (route is null ? "" : $", the way there from map {route[0].From} ({route.Length} maps)"));
        Tell("Entrée du donjon apprise", $"{BotHub.DungeonName(dungeon)} : le mode Donjon (PNJ) peut la refaire");
    }

    /// <summary>Keeps how a dungeon is entered. False when that was already known.</summary>
    private bool SaveNpcEntry(int dungeon, NpcEntry entry)
    {
        lock (NpcGate)
        {
            var known = NpcEntries();
            if (known.TryGetValue(dungeon, out var before) && before.Map == entry.Map && before.Npc == entry.Npc && before.Replies.SequenceEqual(entry.Replies)
                && (before.Route ?? []).SequenceEqual(entry.Route ?? []))
            {
                return false;
            }

            known[dungeon] = entry;
            try
            {
                File.WriteAllText(NpcPath, JsonSerializer.Serialize(known.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value)));
            }
            catch (IOException)
            {
            }

            return true;
        }
    }

    /// <summary>The dungeon the mode plays: the one chosen when its entry is known, else the last one learned.</summary>
    private (int Dungeon, NpcEntry? Entry, NpcGuide? Guide)? NpcDungeon()
    {
        var known = NpcEntries();
        var guides = NpcGuides();
        var chosen = slot.Settings.DungeonId;
        if (known.ContainsKey(chosen) || guides.ContainsKey(chosen))
        {
            return (chosen, known.GetValueOrDefault(chosen), guides.GetValueOrDefault(chosen));
        }

        return known.Count == 0 ? null : known.Select(e => (e.Key, (NpcEntry?)e.Value, guides.GetValueOrDefault(e.Key))).Last();
    }

    /// <summary>The map to speak to the dungeon's NPC on: the one learned, else where it was seen, else the next one the client points to.</summary>
    private long NpcTarget(int dungeon, NpcEntry? entry, NpcGuide? guide)
    {
        if (_npcSearchFor != dungeon)
        {
            _npcSearchFor = dungeon;
            _npcTried.Clear();
        }

        if (entry is not null && !_npcTried.Contains(entry.Map))
        {
            return entry.Map;
        }

        if (guide is null)
        {
            return 0;
        }

        if (NpcMaps().TryGetValue(guide.Npc, out var seen) && !_npcTried.Contains(seen))
        {
            return seen;
        }

        return guide.Near.FirstOrDefault(m => !_npcTried.Contains(m) && BotHub.DungeonOf(m) is null);
    }

    /// <summary>
    /// The Zia dungeon mode, out of the dungeon: to the NPC's map, then a word with it. Returns whether it did something (inside the
    /// dungeon the rooms' groups are fought as usual, and false is returned).
    /// </summary>
    private async Task<bool> ZiaDungeonAsync()
    {
        if (!Zia || _mode != "zdungeon" || _inFight || BotHub.IsDungeonMap(_mapId))
        {
            return false;
        }

        if (OnExitMap && await LeaveByNpcAsync())
        {
            return true;
        }

        if (NpcDungeon() is not var (dungeon, entry, guide))
        {
            slot.SetPaused(true, "Mode Donjon : choisis un donjon (ou entre une fois toi-même dans un donjon en parlant au PNJ, le bot apprendra comment faire).");
            log("DUNGEON no dungeon chosen with a known NPC: stopping");
            return true;
        }

        // A way learned from the player (cells, a maze): followed map after map; out of it, its first map is where to go.
        var target = 0L;
        if ((entry?.Route ?? guide?.Route) is { Length: > 0 } route && _mapId != (entry?.Map ?? guide!.Near[0]))
        {
            var at = Array.FindLastIndex(route, r => r.From == _mapId);
            if (at >= 0)
            {
                await FollowRouteAsync(route[at], dungeon, route.Length - at);
                return true;
            }

            // Off the way (a cell of the maze that leads elsewhere each time: 19 Dec, cell 344 of 88083210 into a cave with a portal): back
            // onto it on foot when it is near; where no walk leads, the portal the player used here, else a cell of the map that leads on.
            var back = RouteTo(m => route.Any(r => r.From == m), WalkLimit);
            if (back is { Hops: <= 4 } near)
            {
                log($"DUNGEON off the way to {BotHub.DungeonName(dungeon)}: back to it, {near.Hops} map(s)");
                await ChangeMapAsync(near.Step.Map, near.Step.Side, [.. _groups.Keys], near.Step.Part);
                return true;
            }

            if (back is null && entry?.Route is not null && await LeaveByPortalOrCellAsync(dungeon))
            {
                return true;
            }

            target = route[0].From;
        }

        if (target == 0)
        {
            target = NpcTarget(dungeon, entry, guide);
        }

        if (target == 0)
        {
            _npcTried.Clear();
            slot.SetPaused(true, $"PNJ de {BotHub.DungeonName(dungeon)} introuvable autour de son entrée. Entre une fois toi-même en lui parlant : le bot retiendra où il est.");
            log($"DUNGEON the NPC of {BotHub.DungeonName(dungeon)} was not found on the maps the client points to: stopping");
            return true;
        }

        if (_mapId != target)
        {
            var walk = RouteTo(m => m == target, WalkLimit);
            var (zapped, toZaap) = await MapZaapAsync([target], walk?.Hops ?? int.MaxValue);
            if (zapped)
            {
                return true;
            }

            if ((toZaap ?? walk) is not { } way)
            {
                if (entry is null || target != entry.Map)
                {
                    log($"DUNGEON no way to map {target} (looking for the NPC of {BotHub.DungeonName(dungeon)}): the next one");
                    _npcTried.Add(target);
                    return true;
                }

                slot.SetPaused(true, $"Pas de chemin jusqu'à l'entrée de {BotHub.DungeonName(dungeon)} ({BotHub.MapName(target)}) : emmène ton personnage plus près, puis relance.");
                log($"DUNGEON no way to the NPC of {BotHub.DungeonName(dungeon)} (map {target}) from map {_mapId}: stopping");
                return true;
            }

            Tell($"Va au donjon : {BotHub.DungeonName(dungeon)}", $"PNJ {BotHub.MapName(target)} : encore {way.Hops} map(s)");
            var here = _mapId;
            if (!await ChangeMapAsync(way.Step.Map, way.Step.Side, [.. _groups.Keys], way.Step.Part) && !_inFight && _mapId == here)
            {
                await Task.Delay(1500, _token);
            }

            return true;
        }

        if (DateTime.UtcNow < _npcNextTry)
        {
            return true;
        }

        await WaitClientQuietAsync();
        if (_inFight || _mapId != target || Paused || !_mapReady)
        {
            return true;
        }

        // Which NPC to speak to: the one the client names, as it is on this map; else the one the player spoke to here.
        long npcHere;
        var keeper = true;
        if (guide is not null && _npcHere.TryGetValue(guide.Npc, out var shown))
        {
            npcHere = shown;
        }
        else if (entry is not null && entry.Map == _mapId && (guide is not { Any: true } || (_npcHere.ContainsValue(entry.Npc) && !_npcAsked.Contains(entry.Npc))))
        {
            npcHere = entry.Npc;
        }
        else if (guide is { Any: true } && _npcHere.Values.FirstOrDefault(n => !_npcAsked.Contains(n)) is var other and not 0)
        {
            (npcHere, keeper) = (other, false);
        }
        else
        {
            log($"DUNGEON the NPC of {BotHub.DungeonName(dungeon)} is not on map {_mapId}: the next map");
            _npcTried.Add(_mapId);
            return true;
        }

        int[] replies = guide is { Any: true } ? guide.Replies : [.. (entry?.Replies ?? []).Concat(guide?.Replies ?? []).Distinct()];
        var action = entry?.Action ?? 3;

        log($"DUNGEON speaking to NPC {npcHere} to enter {BotHub.DungeonName(dungeon)}");
        Tell($"Entre dans {BotHub.DungeonName(dungeon)}", "Parle au PNJ");
        var from = _mapId;
        var used = new List<int>();
        var moved = await SpeakAsync(npcHere, action, replies, guide?.Confirm ?? [], guide is null || (guide.Any && keeper), guide is { Any: true } ? 14 : 6, used);
        if (!moved && _mapId == from && guide is { Any: true } && !used.Any(replies.Contains))
        {
            // Not the keeper: the next one on this map.
            _npcAsked.Add(npcHere);
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            await Task.Delay(900 + Random.Shared.Next(900), _token);
            return true;
        }

        if (moved || _mapId != from)
        {
            _npcFailures = 0;
            if (BotHub.DungeonOf(_mapId) == dungeon && (entry is null || entry.Map != from || entry.Npc != npcHere))
            {
                SaveNpcEntry(dungeon, new NpcEntry(from, (int)npcHere, action, [.. used], entry?.Route));
            }

            // A new dungeon: the one before is over ("Après ce donjon" now waits for this one).
            _dungeonFinished = false;
            log($"DUNGEON in {BotHub.DungeonName(dungeon)} (map {_mapId})");
            return true;
        }

        await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
        _npcFailures++;
        _npcNextTry = DateTime.UtcNow.AddSeconds(20);
        log($"DUNGEON the NPC did not let the character in ({_npcFailures}/3)");
        if (_npcFailures >= 3)
        {
            _npcFailures = 0;
            slot.SetPaused(true, $"Le PNJ de {BotHub.DungeonName(dungeon)} ne fait plus entrer (clé manquante ?). Entre une fois toi-même pour vérifier, puis relance.");
        }

        return true;
    }
}

internal sealed partial class FightBot
{
    private static (HashSet<long> Maps, int[] Replies, int[] Confirm)? _dungeonExits;

    /// <summary>
    /// Dofus 3: after the boss, the server takes the character to a last map of the dungeon that is no room, where an NPC lets out
    /// (dungeon-exits.json: those maps, and the replies that leave). No such file on the older games: nothing changes for them.
    /// </summary>
    private static (HashSet<long> Maps, int[] Replies, int[] Confirm) DungeonExits()
    {
        lock (NpcGate)
        {
            if (_dungeonExits is null)
            {
                _dungeonExits = ([], [], []);
                try
                {
                    var path = Path.Combine(BotHub.DataDir, "dungeon-exits.json");
                    if (File.Exists(path))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(path));
                        int[] Ids(string key) => [.. doc.RootElement.GetProperty(key).EnumerateArray().Select(r => r.GetInt32())];
                        _dungeonExits = ([.. doc.RootElement.GetProperty("maps").EnumerateArray().Select(r => r.GetInt64())], Ids("replies"), Ids("confirm"));
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException or KeyNotFoundException)
                {
                }
            }

            return _dungeonExits.Value;
        }
    }

    private bool OnExitMap => Zia && _mode == "zdungeon" && DungeonExits().Maps.Contains(_mapId);

    /// <summary>Out of the dungeon through the NPC of its last map. False when nobody here lets out.</summary>
    private async Task<bool> LeaveByNpcAsync()
    {
        await WaitClientQuietAsync();
        if (_inFight || Paused || !_mapReady || !OnExitMap)
        {
            return true;
        }

        var (_, replies, confirm) = DungeonExits();
        var from = _mapId;
        foreach (var npc in _npcHere.Values.Where(n => !_npcAsked.Contains(n)).ToList())
        {
            log($"DUNGEON over: speaking to NPC {npc} of map {from} to leave");
            Tell("Sort du donjon", "Parle au PNJ");
            if (await SpeakAsync(npc, 3, replies, confirm, true, 6, []) || _mapId != from)
            {
                log($"DUNGEON out, on map {_mapId}");
                return true;
            }

            if (_inFight || Paused)
            {
                return true;
            }

            _npcAsked.Add(npc);
            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            await Task.Delay(900 + Random.Shared.Next(900), _token);
        }

        return false;
    }

    /// <summary>
    /// A word with an NPC: at each question, the first of <paramref name="replies"/> it offers, then (once one was said) of
    /// <paramref name="confirm"/>; a reply offered alone is said too when <paramref name="single"/>. Returns whether it took the character to another map.
    /// </summary>
    private async Task<bool> SpeakAsync(long npc, int action, int[] replies, int[] confirm, bool single, int steps, List<int> used, Func<List<int>, int>? choose = null)
    {
        var from = _mapId;
        IReadOnlyDictionary<string, object?>? question = null;
        var moved = false;
        bool Watch(string name, IReadOnlyDictionary<string, object?> fields)
        {
            if (name == "NpcDialogQuestionMessage")
            {
                question = fields;
            }

            moved |= name == "CurrentMapMessage" && ToLong(fields["mapId"]) != from;
            return question is not null || moved || name == "LeaveDialogMessage";
        }

        await SendAsync("NpcGenericActionRequestMessage", new Dictionary<string, object?> { ["npcId"] = npc, ["npcActionId"] = (long)action, ["npcMapId"] = (double)_mapId });
        await WaitAsync(Watch, 6);
        for (var step = 0; step < steps && question is not null && !moved; step++)
        {
            var offered = (question.GetValueOrDefault("visibleReplies") as List<object?> ?? []).Select(r => (int)ToLong(r)).ToList();
            var reply = choose?.Invoke(offered) ?? replies.FirstOrDefault(offered.Contains);
            if (reply == 0 && used.Any(replies.Contains))
            {
                reply = confirm.FirstOrDefault(offered.Contains);
            }

            if (reply == 0 && offered.Count == 1 && single)
            {
                reply = offered[0];
            }

            if (reply == 0)
            {
                log($"DUNGEON the NPC offers replies {string.Join(",", offered)}, none of the ones looked for{(replies.Length < 20 ? $" ({string.Join(",", replies)})" : string.Empty)}");
                break;
            }

            used.Add(reply);

            await Task.Delay(500 + Random.Shared.Next(500), _token);
            question = null;
            await SendAsync("NpcDialogReplyMessage", new Dictionary<string, object?> { ["replyId"] = (long)reply });
            await WaitAsync(Watch, 6);
        }

        if (!moved && question is null && used.Count > 0 && _mapId == from)
        {
            // The window closes a moment before the new map is named (28 to 41 ms measured on Dofus 3).
            await WaitAsync((name, fields) => moved |= name == "CurrentMapMessage" && ToLong(fields["mapId"]) != from, 2);
        }

        return moved || _mapId != from;
    }

    /// <summary>One map of a learned way: onto its cell (which takes on), or to the edge the player took.</summary>
    private async Task FollowRouteAsync(RouteStep step, int dungeon, int left)
    {
        await WaitClientQuietAsync();
        if (_inFight || _mapId != step.From || Paused || !_mapReady || _myCell < 0)
        {
            return;
        }

        Tell($"Va au donjon : {BotHub.DungeonName(dungeon)}", $"Chemin appris : encore {left} map(s)");
        var here = _mapId;
        if (step.Element > 0)
        {
            await UseDoorAsync(step, dungeon);
        }
        else if (step.Cell == -2)
        {
            await UseLearnedDoorAsync(dungeon);
        }
        else if (step.Cell >= 0)
        {
            log($"DUNGEON the way to {BotHub.DungeonName(dungeon)}: onto cell {step.Cell} of map {here}");
            if (await RoamAsync(() => [step.Cell]) && _mapId == here)
            {
                await WaitAsync((name, fields) => name == "CurrentMapMessage", 3);
            }

            // Standing there was not enough: the cell is where a portal is clicked from (19 Dec, 121634818: cell 404, a portal of skill
            // 184 beside it). The one the player used here, else the portal nearest to the cell.
            if (_mapId == here && !_inFight && !await UseLearnedDoorAsync(dungeon))
            {
                await UsePortalNearAsync(step.Cell);
            }
        }
        else if (RouteTo(m => m == step.To || m == step.Arrived, 2) is { } way)
        {
            log($"DUNGEON the way to {BotHub.DungeonName(dungeon)}: map {here} by its edge towards {step.To}");
            await ChangeMapAsync(way.Step.Map, way.Step.Side, [.. _groups.Keys], way.Step.Part);
        }

        if (_mapId != here || _inFight)
        {
            _routeFailures = 0;
            return;
        }

        _routeFailures++;
        log($"DUNGEON the way learned did not lead on from map {here} ({_routeFailures}/3)");
        await Task.Delay(1500, _token);
        if (_routeFailures >= 3)
        {
            _routeFailures = 0;
            slot.SetPaused(true, $"Le chemin appris vers {BotHub.DungeonName(dungeon)} ne passe plus ({BotHub.MapName(here)}). Refais-le une fois toi-même jusqu'au PNJ, le bot retiendra le nouveau.");
        }
    }

    /// <summary>A door the client's map of the world gives: to its cell (or beside the door), then its first skill.</summary>
    private async Task UseDoorAsync(RouteStep step, int dungeon)
    {
        var map = _mapId;
        if (!_elements.TryGetValue(step.Element, out var door) || door.Enabled.Count == 0)
        {
            log($"DUNGEON the door {step.Element} of map {map} is not open to the character");
            return;
        }

        log($"DUNGEON the way to {BotHub.DungeonName(dungeon)}: the door of map {map} (element {step.Element}, from cell {step.Cell})");
        var stands = step.Cell >= 0 && await RoamAsync(() => [step.Cell]);
        if (!stands && !_inFight && _mapId == map && _stated.TryGetValue(step.Element, out var at))
        {
            await RoamAsync(() => BesideZaap(at.Cell));
        }

        if (_mapId != map || _inFight || Paused)
        {
            return;
        }

        await Task.Delay(400 + Random.Shared.Next(400), _token);
        _clientDoorAt = DateTime.UtcNow;
        await SendAsync("InteractiveUseRequestMessage", new Dictionary<string, object?> { ["elemId"] = step.Element, ["skillInstanceUid"] = door.Enabled[0].Instance });
        await WaitAsync((name, _) => name is "CurrentMapMessage" or "InteractiveUseErrorMessage", 8);
    }

    /// <summary>The map's interactive element the player used to leave it (exit-doors.json), used again: beside it, then the same request.</summary>
    private async Task<bool> UseLearnedDoorAsync(int dungeon)
    {
        if (!LoadDoors().TryGetValue(_mapId.ToString(CultureInfo.InvariantCulture), out var learned))
        {
            return false;
        }

        var parts = learned.Split('@');
        var body = Convert.FromHexString(parts[0]);
        long element = 0;
        var i = 0;
        for (var shift = 0; i < body.Length; i++, shift += 7)
        {
            element |= (long)(body[i] & 0x7F) << shift;
            if ((body[i] & 0x80) == 0)
            {
                i++;
                break;
            }
        }

        long instance = 0;
        for (var shift = 0; i < body.Length; i++, shift += 7)
        {
            instance |= (long)(body[i] & 0x7F) << shift;
            if ((body[i] & 0x80) == 0)
            {
                break;
            }
        }

        // The element as the server gives it on this map now (its instance may have changed since).
        var here = _interactives.FirstOrDefault(e => e.Element == element);
        if (here != default)
        {
            instance = here.Instance;
        }

        var standOn = parts.Length > 1 ? int.Parse(parts[1], CultureInfo.InvariantCulture) : -1;
        var map = _mapId;
        log($"DUNGEON the way to {BotHub.DungeonName(dungeon)}: the portal of map {map} (element {element}, from cell {standOn})");
        Tell($"Va au donjon : {BotHub.DungeonName(dungeon)}", "Prend le portail");
        if (standOn >= 0 && _myCell != standOn && !await RoamAsync(() => [standOn]))
        {
            return true;
        }

        if (_mapId != map || _inFight)
        {
            return true;
        }

        await Task.Delay(400 + Random.Shared.Next(400), _token);
        _clientDoorAt = DateTime.UtcNow;
        await SendAsync("InteractiveUseRequestMessage", new Dictionary<string, object?> { ["elemId"] = element, ["skillInstanceUid"] = instance });
        await WaitAsync((name, _) => name == "CurrentMapMessage", 8);
        return true;
    }

    /// <summary>The portal (an interactive element of skill 184) nearest to a cell, used.</summary>
    private async Task UsePortalNearAsync(int cell)
    {
        var portal = _interactives.Where(i => i.Skill == 184 && _stated.ContainsKey(i.Element))
            .OrderBy(i => MapParts.Beside(_stated[i.Element].Cell, cell)).FirstOrDefault();
        if (portal == default)
        {
            return;
        }

        var map = _mapId;
        log($"DUNGEON a portal near cell {cell} of map {map} (element {portal.Element})");
        await Task.Delay(400 + Random.Shared.Next(400), _token);
        _clientDoorAt = DateTime.UtcNow;
        await SendAsync("InteractiveUseRequestMessage", new Dictionary<string, object?> { ["elemId"] = portal.Element, ["skillInstanceUid"] = portal.Instance });
        await WaitAsync((name, _) => name == "CurrentMapMessage", 8);
    }

    /// <summary>Off the way learned, with no walk back to it: the portal the player used on this map, else a cell of it that leads on.</summary>
    private async Task<bool> LeaveByPortalOrCellAsync(int dungeon)
    {
        // Not the portal that leads back where the character comes from (19 Dec: the cave's portal and the one of 121634816 lead to each
        // other; the bot went from one to the other without end, the way on was cell 308).
        var cameFrom = _trail.Count > 0 && _trail[^1].Arrived == _mapId ? _trail[^1].From : 0;
        var leadsTo = _trail.LastOrDefault(t => t.From == _mapId && t.Cell == -2)?.Arrived ?? 0;
        var cellsLeft = _exitCells.Map == _mapId && _exitCells.Cells.Any(c => !_exitCellsTried.Contains((_mapId, c)));
        if ((leadsTo == 0 || leadsTo != cameFrom || !cellsLeft) && await UseLearnedDoorAsync(dungeon))
        {
            return true;
        }

        if (_exitCells.Map != _mapId || _exitCells.Cells.FirstOrDefault(c => !_exitCellsTried.Contains((_mapId, c)), -1) is not (>= 0 and var cell))
        {
            return false;
        }

        _exitCellsTried.Add((_mapId, cell));
        if (_exitCellsTried.Count > 40)
        {
            _exitCellsTried.Clear();
        }
        var map = _mapId;
        log($"DUNGEON off the way to {BotHub.DungeonName(dungeon)}: onto cell {cell} of map {map}, which leads on");
        if (await RoamAsync(() => [cell]) && _mapId == map)
        {
            await WaitAsync((name, _) => name == "CurrentMapMessage", 6);
        }

        return true;
    }

    /// <summary>The cells of the map that lead on by themselves (MapExitCellsMessage: mapId, cells).</summary>
    private void NoteExitCells(IReadOnlyDictionary<string, object?> fields) =>
        _exitCells = (ToLong(fields["mapId"]), (fields.GetValueOrDefault("cells") as List<object?> ?? []).Select(c => (int)ToLong(c)).ToList());

    /// <summary>An actor shown on the map: an NPC is noted. Always true (the other handling of the message goes on).</summary>
    private bool NoteNpcShown(IReadOnlyDictionary<string, object?> shown)
    {
        NoteNpcActor(shown);
        return true;
    }
}
