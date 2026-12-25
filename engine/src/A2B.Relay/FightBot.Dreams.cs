using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The Songes Infinis (Alea): a run of rooms (salles) linked by wells (puits), from the Puits des Songes. Read in the client
/// (alea-client.exe, 13 Dec):
/// - the banner's "Songes" button sends BreachTeleportRequestMessage, which takes the character to the Puits (map 195559424);
/// - a run starts with the chat command ".sistart &lt;profile&gt;" (reve1-3, paradoxe1-4, cauchemar1-3);
/// - ".silaunch 0" fights the current room (a combat room or the end); ".silaunch &lt;idx&gt;" takes the well idx to the next room;
/// - SongeActionMessage (action, arg) does the rest: 1 buy a Fontaine offer (its key), 2 renew the offers, 3 abandon the run,
///   4 ask for the state, 5 leave (the run stays open), 8 reroll a room;
/// - the server says where the run stands in SongeRunStateMessage, a JSON text: active, canControl, current room, fightMap, fightDone,
///   points, sandglass, salles (id, depth d, kind k: 0 entrance, 1 combat, 2 mystery, 3 Fontaine, 4 end; done), wells (idx, target, kind)
///   and, in a Fontaine, its offers (key, cost, rarity, label, description, bought, available).
/// A defeat costs a sandglass (the room is fought again) or ends the run.
/// </summary>
internal sealed partial class FightBot
{
    private const long DreamWellMap = 195559424;

    /// <summary>The profiles the client offers, from the easiest.</summary>
    internal static readonly string[] DreamProfiles = ["reve1", "reve2", "reve3", "paradoxe1", "paradoxe2", "paradoxe3", "paradoxe4", "cauchemar1", "cauchemar2", "cauchemar3"];

    /// <summary>A room: its depth, kind, whether it is done, and e (a boss / elite room, drawn with horns), p and b (its reward figures) as the state gives them.</summary>
    private sealed record DreamRoom(int Id, int Depth, int Kind, bool Done, string Label, bool Elite = false, int P = 0, int B = 0);

    private sealed record DreamWell(int Idx, int Target, int Kind);

    private sealed record DreamOffer(int Key, int Cost, int Rarity, string Label, bool Bought, bool Available, string Effect = "");

    private sealed record DreamState(bool Active, bool CanControl, string Dreamer, int Current, long FightMap, bool FightDone, int Points, int Sandglass, int Level,
        List<DreamRoom> Rooms, List<DreamWell> Wells, List<DreamOffer>? Offers, bool CanReroll = false, int Storms = 0, int RerollKey = 0)
    {
        public static readonly DreamState None = new(false, false, string.Empty, 0, 0, true, 0, 0, 0, [], [], null);

        /// <summary>Whether the room can be drawn again (the client's own test: an astral storm left and a key for it).</summary>
        public bool Rerollable => Active && CanControl && CanReroll && Storms > 0 && RerollKey > 0;

        public DreamRoom? Room(int id) => Rooms.FirstOrDefault(r => r.Id == id);
    }

    private DreamState _dream = DreamState.None;
    private bool _dreamKnown;
    private DateTime _dreamAskedAt = DateTime.MinValue;
    private int _dreamSeq;

    /// <summary>A run the server said was active just ended (won, lost or abandoned): handled at the next look at the map.</summary>
    private bool _dreamEnded;
    private bool _dreamLostLast;
    private bool _dreamAbandoning;
    private int _dreamRuns;
    private int _dreamFightsWon;
    private int _dreamStartRefused;
    private int _dreamLaunchRefused;
    private string _dreamLastText = string.Empty;
    private DateTime _dreamTeleportAt = DateTime.MinValue;

    /// <summary>The room whose fight the bot left because nothing could be hurt (FightBot.Immune.cs): not fought again as it is.</summary>
    private int _dreamGaveUpRoom = -1;

    /// <summary>Why the bot left that room's fight, for the messages shown while drawing it again.</summary>
    private string _dreamGaveUpWhy = string.Empty;

    /// <summary>The state seen when the last .silaunch went: until a newer one comes (or 15 s pass), that state is out of date.</summary>
    private int _dreamLaunchSeq = -1;
    private DateTime _dreamLaunchAt = DateTime.MinValue;

    /// <summary>The room the last .silaunch left for the map of a fight, until that fight begins or the server names the new room; -1 when none is awaited.</summary>
    private int _dreamFightFrom = -1;

    /// <summary>Since when the server says the room's fight is not over while the bot is out of any fight.</summary>
    private DateTime _dreamWaitSince = DateTime.MinValue;

    private static readonly string[] DreamKinds = ["Seuil", "Combat", "Mystère", "Fontaine", "Fin"];

    private string DreamProfile => DreamProfiles.Contains(slot.Settings.DreamProfile) ? slot.Settings.DreamProfile : "reve1";

    /// <summary>
    /// The last time a bot drove the Songes. Meanwhile the relay keeps the client from opening its Songes window by itself (the server's
    /// state says "open":true): the window stayed open over the fights the bot launched (14 Dec), the client closes it only on its own button.
    /// </summary>
    private static long _dreamsDrivenAt;

    internal static bool DrivesDreams => DateTime.UtcNow.Ticks - Interlocked.Read(ref _dreamsDrivenAt) < TimeSpan.FromMinutes(15).Ticks;

    private static readonly byte[] DreamOpen = "\"open\":true"u8.ToArray();
    private static readonly byte[] DreamOpenSpaced = "\"open\": true"u8.ToArray();

    /// <summary>Turns the server's "open":true into "open":null (same length, so the framing holds): the client then leaves the window shut.</summary>
    internal static void KeepDreamWindowShut(Span<byte> bytes)
    {
        foreach (var pattern in new[] { DreamOpen, DreamOpenSpaced })
        {
            for (var at = bytes.IndexOf(pattern); at >= 0;)
            {
                "null"u8.CopyTo(bytes[(at + pattern.Length - 4)..]);
                var next = bytes[(at + pattern.Length)..].IndexOf(pattern);
                at = next < 0 ? -1 : at + pattern.Length + next;
            }
        }
    }

    private void TrackDreams(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (_mode == "dreams" && !Paused)
        {
            Interlocked.Exchange(ref _dreamsDrivenAt, DateTime.UtcNow.Ticks);
        }

        switch (name)
        {
            case "SongeRunStateMessage" when DreamJson(fields) is { } json:
                var state = ParseDream(json);
                if (_dream.Active && !state.Active)
                {
                    _dreamEnded = true;
                    log($"DREAMS run over ({(_dreamAbandoning ? "abandoned" : _dreamLostLast ? "after a defeat" : "finished")}, {_dreamFightsWon} fight(s) won)");
                }

                if (state.Active && (!_dream.Active || state.Current != _dream.Current))
                {
                    var room = state.Room(state.Current);
                    log($"DREAMS {state.Dreamer}: room {state.Current} ({KindName(room?.Kind ?? -1)}, depth {room?.Depth ?? 0}{(room?.Done == true ? ", done" : string.Empty)}), {state.Points} points, {state.Sandglass} sandglass(es), {state.Wells.Count} well(s)");
                }

                if (state.Active)
                {
                    _dreamStartRefused = 0;
                }

                _dream = state;
                DreamBook.See(state.Offers?.Select(o => new DreamBook.Upgrade(o.Label, o.Cost, o.Effect)));
                _dreamKnown = true;
                _dreamSeq++;
                ShowDreams();
                break;
            case "GameFightEndMessage" when _mode == "dreams":
                _dreamFightFrom = -1;
                _dreamLostLast = !Won(fields);
                if (!_dreamLostLast)
                {
                    _dreamFightsWon++;
                }

                break;
            case "ChatServerMessage" or "ChatAdminServerMessage" when fields.GetValueOrDefault("content") is string text && text.Contains("songe", StringComparison.OrdinalIgnoreCase):
                // The server's answers to .sistart / .silaunch ("Impossible de lancer les Songes maintenant.", "Defaite dans les Songes: la run est terminee."…).
                _dreamLastText = text.Length > 160 ? text[..160] : text;
                log($"DREAMS server says: {_dreamLastText}");
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// The state's JSON text: the message comes whole (Program's RawNames), since the decoder replaces any text over 20 characters
    /// by "&lt;n chars&gt;" (14 Dec: the bot saw "&lt;1717 chars&gt;", took the run started for none and started another).
    /// </summary>
    private string? DreamJson(IReadOnlyDictionary<string, object?> fields)
    {
        if (fields.GetValueOrDefault("raw") is byte[] raw && raw.Length >= 2)
        {
            var length = (raw[0] << 8) | raw[1];
            return System.Text.Encoding.UTF8.GetString(raw, 2, Math.Min(length, raw.Length - 2));
        }

        if (fields.GetValueOrDefault("json") is string json && !json.StartsWith('<'))
        {
            return json;
        }

        log("DREAMS the run's state could not be read");
        return null;
    }

    private static string KindName(int kind) => kind >= 0 && kind < DreamKinds.Length ? DreamKinds[kind] : "salle";

    private static DreamState ParseDream(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var e = doc.RootElement;
            if (e.ValueKind != JsonValueKind.Object || !(e.TryGetProperty("active", out var active) && active.ValueKind == JsonValueKind.True))
            {
                return DreamState.None;
            }

            static int Int(JsonElement o, string key) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? (int)d : 0;
            static long Long(JsonElement o, string key) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? (long)d : 0;
            static bool Bool(JsonElement o, string key, bool fallback = false) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) ? v.ValueKind == JsonValueKind.True || (fallback && v.ValueKind != JsonValueKind.False) : fallback;
            static string Str(JsonElement o, string key) => o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? string.Empty : string.Empty;
            static IEnumerable<JsonElement> Arr(JsonElement o, string key) => o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray() : [];

            var rooms = Arr(e, "salles").Select(s => new DreamRoom(Int(s, "id"), Int(s, "d"), Int(s, "k"), Bool(s, "done"), Str(s, "label"), Bool(s, "e"), Int(s, "p"), Int(s, "b"))).ToList();
            var wells = Arr(e, "wells").Select(w => new DreamWell(Int(w, "idx"), Int(w, "target"), Int(w, "kind"))).ToList();
            var offers = e.TryGetProperty("offers", out var o) && o.ValueKind == JsonValueKind.Array
                ? o.EnumerateArray().Select(f => new DreamOffer(Int(f, "key"), Int(f, "cost"), Int(f, "rarity"), Str(f, "label"), Bool(f, "bought"), Bool(f, "available", true), Str(f, "description"))).ToList()
                : null;
            return new DreamState(true, Bool(e, "canControl"), Str(e, "dreamer"), Int(e, "current"), Long(e, "fightMap"), Bool(e, "fightDone", true), Int(e, "points"), Int(e, "sandglass"), Int(e, "level"), rooms, wells, offers,
                Bool(e, "canRerollRoom"), Int(e, "storms"), Int(e, "roomRerollKey"));
        }
        catch (JsonException)
        {
            return DreamState.None;
        }
    }

    /// <summary>What the interface shows of the Songes: the run under way, or the profile chosen.</summary>
    private void ShowDreams()
    {
        if (_mode != "dreams")
        {
            slot.Dreams = string.Empty;
            return;
        }

        var runs = slot.Settings.DreamRuns > 0 ? $"{_dreamRuns}/{slot.Settings.DreamRuns}" : $"{_dreamRuns}";
        if (!_dream.Active)
        {
            slot.Dreams = $"Pas de Songe en cours. Profil choisi : {DreamProfile}. Songes finis : {runs}.";
            return;
        }

        var room = _dream.Room(_dream.Current);
        slot.Dreams = $"{_dream.Dreamer} : salle {KindName(room?.Kind ?? -1)}, profondeur {room?.Depth ?? 0}"
            + $"{(slot.Settings.DreamDepth > 0 ? $"/{slot.Settings.DreamDepth}" : string.Empty)}, {_dream.Points} points de rêve, {_dream.Sandglass} sablier(s), "
            + $"{_dreamFightsWon} combat(s) gagné(s). Songes finis : {runs}.";
    }

    /// <summary>The "dreams" mode's look at the map: start a run, fight its rooms, buy at the Fontaine, take a well, or stop.</summary>
    private async Task DreamsAsync()
    {
        if (_inFight || Paused)
        {
            return;
        }

        if (_dreamEnded)
        {
            _dreamEnded = false;
            _dreamRuns++;
            // A fight the bot left because nothing could be hurt ends the run too ("Le proprietaire a abandonne le combat"): not a defeat.
            var lost = _dreamLostLast && !_dreamAbandoning && !_leftByPlayer && _dreamGaveUpRoom < 0;
            _dreamAbandoning = false;
            _dreamGaveUpRoom = -1;
            _dreamLostLast = false;
            _dreamFightsWon = 0;
            _dreamLaunchRefused = 0;
            _dreamWaitSince = DateTime.MinValue;
            ShowDreams();
            var reason = lost && slot.Settings.DreamStopOnDefeat ? "défaite dans les Songes, la run est finie"
                : slot.Settings.DreamRuns > 0 && _dreamRuns >= slot.Settings.DreamRuns ? $"{_dreamRuns} Songe(s) faits"
                : string.Empty;
            if (reason.Length > 0)
            {
                DreamStop(reason);
                return;
            }
        }

        if (!_dreamKnown)
        {
            await AskDreamAsync();
        }

        if (_dreamSeq == _dreamLaunchSeq && DateTime.UtcNow - _dreamLaunchAt < TimeSpan.FromSeconds(15))
        {
            // The last .silaunch took the character to the fight's map before the server's new state came (14 Dec, 16:53: the same well
            // asked again on the old state, as the fight began): wait for that state rather than act on the old one.
            Tell("Songes", "Attend la réponse du serveur.");
            return;
        }

        if (_dreamFightFrom >= 0)
        {
            // The server sends the old room's state once more right after the .silaunch, before the fight's map: taken for news, it made the bot
            // ask for the same well again as the fight began (21 Dec, 61 times: refused by companion mode, 5 s lost before each fight).
            var left = TimeSpan.FromSeconds(8) - (DateTime.UtcNow - _dreamLaunchAt);
            if (_dream.Active && _dream.Current == _dreamFightFrom && left > TimeSpan.Zero)
            {
                await WaitAsync((_, _) => _inFight || !_dream.Active || _dream.Current != _dreamFightFrom, left.TotalSeconds);
            }

            _dreamFightFrom = -1;
            if (_inFight || Paused)
            {
                return;
            }
        }

        if (!_dream.Active)
        {
            // The run may have ended while this was waiting for an answer: the companion comes before the next one, never after.
            if (await CompanionAsync())
            {
                return;
            }

            await StartDreamAsync();

            // Entered: the Puits does not change map, so nothing else would bring the bot back to choose the first room (14 Dec, 16:57).
            if (!_dream.Active || _inFight || Paused || !_mapReady)
            {
                return;
            }

            await Task.Delay(800, _token);
        }

        if (!_dream.CanControl)
        {
            Tell("Songes", "Le Songe appartient au chef du groupe : le bot attend.");
            if (DateTime.UtcNow - _dreamAskedAt > TimeSpan.FromSeconds(30))
            {
                // Its end may have been missed.
                await AskDreamAsync();
            }

            return;
        }

        if (_mapId != DreamWellMap && _mapId != _dream.FightMap && DateTime.UtcNow - _dreamTeleportAt > TimeSpan.FromMinutes(2))
        {
            // Out of the Songes (the bot started elsewhere, or the group left): back to the Puits, as the banner's button does.
            await DreamTeleportAsync();
            return;
        }

        var room = _dream.Room(_dream.Current);
        if (room is not null && !room.Done && room.Kind is 1 or 4)
        {
            if (!_dream.FightDone)
            {
                // After a death the server can keep saying the room's fight is not over while nobody fights (14 Dec, 17:32 to 18:14: the bot
                // waited 40 minutes at the Puits): past 5 seconds out of a fight, the room is launched again (45 s until 21 Dec: the state never
                // changed meanwhile, and the launch was taken at once). Refused, DreamLaunchAsync waits longer each time, then gives the run up.
                _dreamWaitSince = _dreamWaitSince == DateTime.MinValue ? DateTime.UtcNow : _dreamWaitSince;
                if (DateTime.UtcNow - _dreamWaitSince < TimeSpan.FromSeconds(5))
                {
                    Tell("Songes", "Attend la fin du combat précédent.");
                    await AskDreamAsync();
                    await Task.Delay(1500, _token);
                    // Nothing else may come before the next look, up to 10 s later.
                    LookAgain();
                    return;
                }

                _dreamWaitSince = DateTime.UtcNow;
                await DreamLaunchAsync(0, $"room {room.Id} still not over for the server after the fight: launching it again");
                return;
            }

            _dreamWaitSince = DateTime.MinValue;

            if (_dreamGaveUpRoom == room.Id)
            {
                await DreamAfterGiveUpAsync(room);
                return;
            }

            Tell(room.Kind == 4 ? "Songes : affronte la fin" : "Songes : lance le combat", $"Profondeur {room.Depth}, {_dream.Sandglass} sablier(s).");
            await DreamLaunchAsync(0, $"fighting room {room.Id} ({KindName(room.Kind)}, depth {room.Depth})");
            return;
        }

        if (_dream.Offers is { Count: > 0 } && slot.Settings.DreamBuy)
        {
            await DreamBuyAsync();
        }

        if (_dream.Wells.Count == 0)
        {
            Tell("Songes", "Aucune salle accessible : le bot redemande l'état du Songe.");
            await Task.Delay(2000, _token);
            await AskDreamAsync();
            return;
        }

        var well = ChooseWell();
        var target = _dream.Room(well.Target);
        var depth = target?.Depth ?? 0;
        if (slot.Settings.DreamDepth > 0 && depth > slot.Settings.DreamDepth)
        {
            // The depth asked for is reached: the run is given up (its fights already paid out) and the next one starts.
            log($"DREAMS depth {slot.Settings.DreamDepth} reached: abandoning the run");
            Tell("Songes : profondeur atteinte", $"Profondeur {slot.Settings.DreamDepth} atteinte : abandonne ce Songe.");
            await DreamAbandonAsync();
            return;
        }

        Tell($"Songes : va en salle {KindName(target?.Kind ?? well.Kind)}", $"Profondeur {depth}, {_dream.Points} points de rêve.");
        var before = _dream.Current;
        await DreamLaunchAsync(well.Idx, $"taking well {well.Idx} to room {well.Target} ({KindName(target?.Kind ?? well.Kind)}, depth {depth})");
        if (!_inFight && _dream.Active && _dream.Current != before)
        {
            // A new room and no fight yet (no map change to bring the bot back): treat it now.
            await Task.Delay(800, _token);
            await DreamsAsync();
        }
    }

    /// <summary>Gives the run up (its fights already paid out); the next look at the map starts another.</summary>
    private async Task DreamAbandonAsync()
    {
        _dreamAbandoning = true;
        await DreamActAsync(3, 0);
        if (!await WaitAsync((name, _) => name == "SongeRunStateMessage" && !_dream.Active, 6))
        {
            _dreamAbandoning = false;
            log("DREAMS the run was not abandoned");
        }
    }

    /// <summary>
    /// The room's fight was left because nothing could be hurt: the room is drawn again when an astral storm allows it, else the run is
    /// given up, rather than fight the same monsters again.
    /// </summary>
    private async Task DreamAfterGiveUpAsync(DreamRoom room)
    {
        if (_dream.Rerollable)
        {
            log($"DREAMS room {room.Id} was left ({_dreamGaveUpWhy}): drawing it again ({_dream.Storms} storm(s) left)");
            Tell("Songes : change de salle", $"{_dreamGaveUpWhy} : la salle est retirée au sort.");
            var seq = _dreamSeq;
            await DreamActAsync(8, _dream.RerollKey);
            if (await WaitAsync((name, _) => name == "SongeRunStateMessage" && _dreamSeq != seq, 6))
            {
                _dreamGaveUpRoom = -1;
                return;
            }

            log("DREAMS the room was not drawn again");
        }

        log($"DREAMS room {room.Id} was left ({_dreamGaveUpWhy}) and cannot be drawn again: abandoning the run");
        Tell("Songes : abandonne le Songe", $"{_dreamGaveUpWhy}, et la salle ne peut pas être retirée au sort.");
        _dreamGaveUpRoom = -1;
        await DreamAbandonAsync();
    }

    /// <summary>
    /// The next room: a Fontaine when there are points to spend (and buying is on), else a combat or the end, else a mystery room;
    /// the shallowest first.
    /// </summary>
    private DreamWell ChooseWell()
    {
        // The rooms offered: the cheapest combat's reward is a plain one; more points (15, 20 against 5 on 14 Dec) mean a boss, flag or not.
        var plain = _dream.Wells.Select(w => _dream.Room(w.Target)).Where(r => r is { Kind: 1, P: > 0 }).Select(r => r!.P).DefaultIfEmpty(0).Min();
        bool Boss(DreamRoom r) => r.Elite || (plain > 0 && r.P > plain);

        int Score(DreamWell w)
        {
            var room = _dream.Room(w.Target);
            var kind = room?.Kind ?? w.Kind;
            var score = kind switch
            {
                3 => slot.Settings.DreamBuy && _dream.Points >= DreamBook.Cheapest(slot.Settings.DreamSkip) ? 40 : 5,
                4 => 35,
                1 => 30,
                2 => slot.Settings.DreamMystery ? 32 : 10,
                _ => 0,
            };

            // A boss room (horned, more points) only when nothing easier is offered.
            return room is not null && kind == 1 && Boss(room) ? score - 25 : score;
        }

        var choices = _dream.Wells.OrderByDescending(Score).ThenBy(w => _dream.Room(w.Target)?.Depth ?? 0).ThenBy(w => w.Target).ToList();
        log("DREAMS wells: " + string.Join(", ", choices.Select(w => _dream.Room(w.Target) is { } r
            ? $"{w.Idx}->{KindName(r.Kind)} d{r.Depth}{(Boss(r) ? " boss" : string.Empty)}{(r.Elite ? " e" : string.Empty)} p{r.P} b{r.B} (score {Score(w)})"
            : $"{w.Idx}->room {w.Target} kind {w.Kind}")));
        return choices[0];
    }

    /// <summary>In a Fontaine: the offers the points pay for, the rarest (then dearest) first, but the ones the player ruled out.</summary>
    private async Task DreamBuyAsync()
    {
        for (var i = 0; i < 10 && !_inFight; i++)
        {
            var offer = _dream.Offers?.Where(o => o.Available && !o.Bought && o.Cost <= _dream.Points && !DreamBook.Skipped(slot.Settings.DreamSkip, o.Label)).OrderByDescending(o => o.Rarity).ThenByDescending(o => o.Cost).FirstOrDefault();
            if (offer is null)
            {
                return;
            }

            log($"DREAMS buying \"{offer.Label}\" for {offer.Cost} points ({_dream.Points} held)");
            Tell("Songes : Fontaine Onirique", $"Achète « {offer.Label} » pour {offer.Cost} points.");
            var seq = _dreamSeq;
            await DreamActAsync(1, offer.Key);
            if (!await WaitAsync((name, _) => name == "SongeRunStateMessage" || _inFight, 5) || _dreamSeq == seq
                || _dream.Offers?.FirstOrDefault(o => o.Key == offer.Key) is { Bought: false })
            {
                log("DREAMS the purchase was not taken: no more buying in this Fontaine");
                return;
            }

            await PaceAsync(1);
        }
    }

    private async Task StartDreamAsync()
    {
        if (slot.Settings.StopAfterDungeon)
        {
            DreamStop("Songe terminé");
            return;
        }

        if (WaitsToRetry)
        {
            return;
        }

        if (BankDue())
        {
            await BankAsync();
            if (_inFight || !_mapReady)
            {
                return;
            }
        }

        if (_mapId != DreamWellMap && DateTime.UtcNow - _dreamTeleportAt > TimeSpan.FromSeconds(30))
        {
            await DreamTeleportAsync();
            if (_mapId != DreamWellMap)
            {
                // Taken elsewhere, or not yet arrived: the next look at the map tries again.
                return;
            }
        }

        if (!await SquadMayEnterAsync(0, false))
        {
            log($"DREAMS not entering now (fight={_inFight}, map ready={_mapReady}, stopped={Paused}): looked at again later");
            return;
        }

        await WaitClientQuietAsync();
        Tell("Songes : entre dans un Songe", $"Profil {DreamProfile}.");
        log($"DREAMS starting a run: .sistart {DreamProfile} (run {_dreamRuns + 1})");
        _dreamLastText = string.Empty;
        await SendAsync("ChatClientMultiMessage", new Dictionary<string, object?> { ["content"] = $".sistart {DreamProfile}", ["channel"] = 0 });
        if (await WaitAsync((name, _) => name == "SongeRunStateMessage" && _dream.Active, 8))
        {
            _dreamFightsWon = 0;
            _dreamLostLast = false;
            return;
        }

        await AskDreamAsync();
        if (_dream.Active)
        {
            return;
        }

        // A fight that closes, a companion still dead, a delay of the server's: these pass, so it is tried again, less and less often.
        RetryLater(++_dreamStartRefused, "Songes : le Songe ne démarre pas", _dreamLastText.Length > 0 ? _dreamLastText : "le serveur n'a pas répondu");
    }

    /// <summary>".silaunch n": fights the current room (0) or takes well n; several refusals in a row stop the bot.</summary>
    private async Task DreamLaunchAsync(int well, string what)
    {
        // A stop asked for the end of the fight counts now: the periodic look came after the launch, and left the next fight to nobody (22 Dec).
        CheckRequests();
        if (slot.Settings.Paused)
        {
            return;
        }

        if (WaitsToRetry)
        {
            return;
        }

        // Every member of the run must be free, or the server refuses the room.
        if (!await SquadMayEnterAsync(0, false))
        {
            return;
        }

        await WaitClientQuietAsync();
        if (!_inFight && !upstream.CanAct(_me, false))
        {
            // Companion mode: between two bindings, or a fight has begun that the bot has not read yet. Its messages are read meanwhile.
            await WaitAsync((_, _) => _inFight || upstream.CanAct(_me, false), 5);
            if (!_inFight && !upstream.CanAct(_me, false))
            {
                log("DREAMS not the moment to launch the room: asked again later");
                return;
            }
        }

        if (_inFight)
        {
            return;
        }

        _dreamLaunchSeq = _dreamSeq;
        _dreamLaunchAt = DateTime.UtcNow;
        log($"DREAMS {what}: .silaunch {well}");
        _dreamLastText = string.Empty;
        var seq = _dreamSeq;
        var (current, map) = (_dream.Current, _mapId);
        await SendAsync("ChatClientMultiMessage", new Dictionary<string, object?> { ["content"] = $".silaunch {well}", ["channel"] = 0 });
        var moved = await WaitAsync((name, _) => _inFight || name == "CurrentMapMessage" || (name == "SongeRunStateMessage" && _dreamSeq != seq && (_dream.Current != current || !_dream.Active)), 10);
        if (moved || _inFight || _mapId != map || _dream.Current != current)
        {
            _dreamLaunchRefused = 0;
            _dreamFightFrom = !_inFight && _mapId != map && _dream.Current == current ? current : -1;
            return;
        }

        await AskDreamAsync();
        if (!_dream.Active)
        {
            // The run was over, and its end had been missed.
            return;
        }

        if (++_dreamLaunchRefused >= 7)
        {
            _dreamLaunchRefused = 0;
            log($"DREAMS the run does not go on after 7 launches{(_dreamLastText.Length > 0 ? $" ({_dreamLastText})" : string.Empty)}: abandoning it for a new one");
            Tell("Songes : abandonne le Songe", $"Il n'avance plus{(_dreamLastText.Length > 0 ? $" ({_dreamLastText})" : string.Empty)}.");
            await DreamAbandonAsync();
            if (_dream.Active)
            {
                // The server says nothing: a new start tells where things stand (its state comes with the answer).
                (_dream, _dreamEnded) = (DreamState.None, true);
            }

            return;
        }

        RetryLater(_dreamLaunchRefused, "Songes : la salle ne s'ouvre pas", _dreamLastText.Length > 0 ? _dreamLastText : "le serveur n'a pas répondu");
    }

    private async Task DreamTeleportAsync()
    {
        _dreamTeleportAt = DateTime.UtcNow;
        await WaitClientQuietAsync();
        if (_inFight || !upstream.CanAct(_me, false))
        {
            // Companion mode: a fight has begun or the other character has the hand, though the bot has not read it yet. Asked again later.
            _dreamTeleportAt = DateTime.MinValue;
            log("DREAMS not the moment to go to the Puits: asked again later");
            return;
        }

        log("DREAMS going to the Puits des Songes");
        Tell("Songes : va au Puits des Songes");
        await SendAsync("BreachTeleportRequestMessage", new Dictionary<string, object?>());
        await WaitAsync((name, _) => name == "CurrentMapMessage" || _inFight, 8);
        if (!_inFight)
        {
            await WaitAsync((name, _) => name == "MapComplementaryInformationsDataMessage" || _inFight, 5);
        }
    }

    private Task DreamActAsync(int action, int arg) =>
        SendAsync("SongeActionMessage", new Dictionary<string, object?> { ["action"] = action, ["arg"] = arg });

    /// <summary>Asks the server where the run stands, and waits a moment for its answer.</summary>
    private async Task AskDreamAsync()
    {
        var seq = _dreamSeq;
        _dreamAskedAt = DateTime.UtcNow;
        await DreamActAsync(4, 0);
        await WaitAsync((name, _) => name == "SongeRunStateMessage" && _dreamSeq != seq, 4);
    }

    private void DreamStop(string reason)
    {
        _looping = false;
        slot.SetPaused(true, reason);
        log($"stopped by itself: {reason}");
        Tell("Arrêté", reason);
    }
}
