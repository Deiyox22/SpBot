using System.Buffers.Binary;
using System.Text;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The Nouvelle Main of the companion or of the main character: at the level chosen, out of fight, the main character's bot stops, control
/// passes to the companion if it is its own (as a click on its portrait does), the bot asks for the Nouvelle Main and confirms it with the
/// choices of the last one and the Dofus the server keeps, then control goes back to the main character. Seen in a Nouvelle Main made by hand: request, configuration "choice", confirm, configuration "dofus",
/// confirm with the Dofus, result.
/// </summary>
internal sealed partial class FightBot
{
    private enum Hand
    {
        Idle,
        Yield,
        Switch,
        Request,
        Choice,
        Dofus,
        Draft,
        Back,
    }

    private static readonly TimeSpan HandWait = TimeSpan.FromSeconds(25);
    private Hand _hand;
    private DateTime _handSince;
    private DateTime _handNext;
    private DateTime _handWhyAt;
    private int _handTicket;
    private int _handRefusals;

    /// <summary>The main character: the one whose bot stops during a Nouvelle Main, its companion's or its own.</summary>
    private BotHub.Slot HandOwner => leader ?? slot;

    /// <summary>Never at level 1: it has just been made.</summary>
    private bool HandDue => !Zia && _hand == Hand.Idle && _level > 1
        && (IsCompanion ? slot.Settings.NewHandLevel : slot.Settings.SelfHandLevel) is > 0 and var at && _level >= at;

    /// <summary>Why a Nouvelle Main that is due cannot begin now (null: it can).</summary>
    private string? HandBlocked()
    {
        var duo = upstream.Duo;
        if (_inFight || Paused || DateTime.UtcNow < _handNext)
        {
            return _inFight ? "in fight" : HandOwner.Yielding ? "the other character makes its own" : Paused ? "paused" : "waiting before trying again";
        }

        if (HandOwner.Yielding)
        {
            return "the other character makes its own";
        }

        if (duo is not null && (!duo.Ready || duo.Context != DuoState.Map))
        {
            return duo.Ready ? "not on the map" : "companion mode not ready";
        }

        if (IsCompanion)
        {
            return duo is null ? "companion mode off" : upstream.MainCharacter == 0 ? "leader unknown" : upstream.MainCharacter == _me ? "this character is the leader" : null;
        }

        // Started again at level 1 in the middle of a run, the main character would lose it.
        return !_mapReady || _myCell < 0 ? "not on the map" : _dream.Active || (_mode == "dreams" && !_dreamKnown) ? "in the Songes"
            : BotHub.IsDungeonMap(_mapId) ? "in a dungeon" : null;
    }

    private async Task NewHandAsync(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (Zia)
        {
            return;
        }

        if (name == "NewHandConfigurationMessage" && fields.TryGetValue("raw", out var config) && config is byte[] configBytes)
        {
            await OnHandConfigurationAsync(configBytes);
            return;
        }

        if (name == "ChuteResultMessage" && fields.TryGetValue("raw", out var result) && result is byte[] resultBytes && _hand is Hand.Choice or Hand.Dofus)
        {
            var before = _level;
            if (resultBytes.Length >= 4)
            {
                _level = BinaryPrimitives.ReadInt16BigEndian(resultBytes.AsSpan(2));
            }

            log($"NEW HAND done: level {before} -> {_level}; now the opening hand");
            _draftAsked = false;
            Step(Hand.Draft, "Nouvelle Main faite : choix des cartes de la main d'ouverture…");
            return;
        }

        if (_hand == Hand.Draft && name == "DraftOfferMessage" && fields.TryGetValue("raw", out var offer) && offer is byte[] offerBytes)
        {
            await PickOpeningHandAsync(offerBytes);
            return;
        }

        if (_hand == Hand.Draft && name == "DraftQueueMessage" && fields.TryGetValue("hasCurrentHand", out var hand) && hand is false
            && DateTime.UtcNow - _handSince > TimeSpan.FromSeconds(3))
        {
            await GiveBackAsync(HandDone);
            return;
        }

        var now = DateTime.UtcNow;
        var duo = upstream.Duo;
        switch (_hand)
        {
            case Hand.Idle:
                if (!HandDue)
                {
                    return;
                }

                var why = HandBlocked();

                // Between two fights the arena uses its next stone at once: it waits for this Nouvelle Main, counted from the end of the fight,
                // while what is in the way only lasts a moment (the map or the companion mode coming back after the fight).
                if (why == "in fight")
                {
                    HandOwner.HandWantedAt = now;
                }
                else if (why is null or "not on the map" or "companion mode not ready" or "leader unknown" && HandOwner.HandWantedAt == default)
                {
                    HandOwner.HandWantedAt = now;
                }

                slot.NewHand = why switch
                {
                    null or "in fight" => string.Empty,
                    "in the Songes" => "Nouvelle Main dès la fin du Songe.",
                    "in a dungeon" => "Nouvelle Main dès la sortie du donjon.",
                    "paused" => "Nouvelle Main en attente : bot arrêté.",
                    "waiting before trying again" => "Nouvelle Main : nouvel essai dans quelques minutes.",
                    "the other character makes its own" => "Nouvelle Main en attente : l'autre personnage fait la sienne.",
                    "not on the map" => "Nouvelle Main en attente de la carte.",
                    "companion mode off" => "Nouvelle Main en attente du mode compagnon.",
                    _ => "Nouvelle Main en attente du compagnon.",
                };
                if (why is not null)
                {
                    if (now - _handWhyAt > TimeSpan.FromSeconds(60) && !_inFight)
                    {
                        _handWhyAt = now;
                        log($"NEW HAND due (level {_level}) but not now: {why} (actor {duo?.Actor}, leader {upstream.MainCharacter})");
                    }

                    return;
                }

                lock (HandOwner)
                {
                    if (HandOwner.Yielding)
                    {
                        return;
                    }

                    HandOwner.Yielding = true;
                }

                log($"NEW HAND at level {_level}: the main character's bot stops{(IsCompanion ? ", then control passes to this character" : string.Empty)}");
                Step(Hand.Yield, IsCompanion ? "Nouvelle Main : le chef s'arrête…" : "Nouvelle Main : le bot s'arrête…");
                return;

            case Hand.Yield:
                if (_inFight)
                {
                    // The leader's last attack was already on its way: try again right after this fight.
                    await AbandonAsync("a fight began", TimeSpan.FromSeconds(5));
                    return;
                }

                // The leader finishes the step under way (a walk) first.
                if (now - _handSince < TimeSpan.FromSeconds(4))
                {
                    return;
                }

                if ((duo is null && !IsCompanion) || (duo is { Ready: true, Context: DuoState.Map } && duo.Actor == _me))
                {
                    await RequestHandAsync();
                }
                else if (await upstream.SwitchToAsync(_me, _token))
                {
                    log("NEW HAND: control asked for this character");
                    Step(Hand.Switch, IsCompanion ? "Nouvelle Main : la main passe au compagnon…" : "Nouvelle Main : la main revient au personnage principal…");
                }
                else if (now - _handSince > HandWait)
                {
                    await AbandonAsync("companion mode was not ready on the map");
                }

                return;

            case Hand.Switch:
                if (duo is { Ready: true, Context: DuoState.Map } && duo.Actor == _me)
                {
                    await RequestHandAsync();
                }
                else if (now - _handSince > HandWait)
                {
                    await AbandonAsync("control did not pass to this character");
                }

                return;

            case Hand.Draft:
                if (!_draftAsked && now - _handSince > TimeSpan.FromSeconds(1.5))
                {
                    // The client asks for the hand by itself when it shows the panel; otherwise the bot does, the same way.
                    _draftAsked = true;
                    await SendDraftAsync(DraftOpen, 0, 0);
                }
                else if (now - _handSince > HandWait)
                {
                    log("NEW HAND: no opening hand offered; pick it by hand");
                    await GiveBackAsync(HandDone);
                }

                return;

            case Hand.Request or Hand.Choice or Hand.Dofus:
                if (now - _handSince > HandWait)
                {
                    await AbandonAsync("the server did not answer");
                }

                return;

            case Hand.Back:
                if (duo is { Ready: true } && duo.Actor == upstream.MainCharacter)
                {
                    log("NEW HAND: control is back with the leader");
                    Release(TimeSpan.FromMinutes(2));
                }
                else if (now - _handSince > HandWait)
                {
                    log("NEW HAND: control did not come back to the leader; click its portrait");
                    Release(TimeSpan.FromMinutes(10));
                }

                return;
        }
    }

    // DraftPickMessage: option, second option, hand ticket. Seen from the client: 0xC9 (with no ticket) asks for the hand, 0xC8 closes it.
    private const byte DraftOpen = 0xC9;
    private const byte DraftClose = 0xC8;
    private bool _draftAsked;

    private async Task SendDraftAsync(byte option, byte second, int ticket)
    {
        var body = new byte[6];
        body[0] = option;
        body[1] = second;
        BinaryPrimitives.WriteInt32BigEndian(body.AsSpan(2), ticket);
        await upstream.InjectAsync(schemas.IdOf("DraftPickMessage"), body, _me, false, _token);
        _lastSent = DateTime.UtcNow;
    }

    /// <summary>
    /// The opening hand (DraftOfferMessage with isSpellDraft): level (short), isSpellDraft, pendingCount, rerollsLeft (var long), banState,
    /// freezeState, freezeUses, pickLimit, handTicket (int), offerMode, slotCount. The bot takes as many cards as allowed, at random.
    /// </summary>
    private async Task PickOpeningHandAsync(byte[] raw)
    {
        if (raw.Length < 5 || raw[2] == 0)
        {
            // A draft of characteristics, not the hand of spells.
            return;
        }

        var at = 4;
        while (at < raw.Length && (raw[at] & 0x80) != 0)
        {
            at++;
        }

        at++;
        if (raw.Length < at + 10)
        {
            return;
        }

        var pickLimit = raw[at + 3];
        var ticket = BinaryPrimitives.ReadInt32BigEndian(raw.AsSpan(at + 4));
        var slots = raw[at + 9];
        if (slots <= 0 || ticket == 0)
        {
            return;
        }

        var picks = Enumerable.Range(1, slots).OrderBy(_ => Random.Shared.Next()).Take(Math.Clamp((int)pickLimit, 1, 2)).ToList();
        log($"NEW HAND: opening hand, cards {string.Join(" and ", picks)} of {slots} taken at random");
        await SendDraftAsync((byte)picks[0], picks.Count > 1 ? (byte)picks[1] : (byte)0, ticket);
        await Task.Delay(1500, _token);
        await SendDraftAsync(DraftClose, 0, 0);
        await GiveBackAsync(HandDone);
    }

    private async Task RequestHandAsync()
    {
        await upstream.InjectAsync(schemas.IdOf("NewHandRequestMessage"), Array.Empty<byte>(), _me, false, _token);
        _lastSent = DateTime.UtcNow;
        log("NEW HAND: asked");
        Step(Hand.Request, "Nouvelle Main : demandée…");
    }

    /// <summary>
    /// The configuration the server sends: a ticket, then the panel in JSON. The bot answers with the choices of the last Nouvelle Main
    /// (the panel shows them first) and, at the Dofus step, the Dofus the server selected.
    /// </summary>
    private async Task OnHandConfigurationAsync(byte[] raw)
    {
        if (_hand is not (Hand.Request or Hand.Choice or Hand.Dofus) || raw.Length < 6)
        {
            // The player opened the panel: it is theirs.
            return;
        }

        // The server sends a second configuration right after the first, with a new ticket, and the first one has expired then: the bot
        // answers the latest only (seen twice: the answer to the first one was refused, "Cette configuration a expiré").
        var latest = raw;
        while (await WaitAsync((name, fields) =>
               {
                   if (name == "NewHandConfigurationMessage" && fields.TryGetValue("raw", out var more) && more is byte[] newer && newer.Length >= 6)
                   {
                       latest = newer;
                       return true;
                   }

                   return false;
               }, 0.8))
        {
        }

        raw = latest;
        if (BinaryPrimitives.ReadInt32BigEndian(raw) == _handTicket)
        {
            return;
        }

        var ticket = BinaryPrimitives.ReadInt32BigEndian(raw);
        var length = BinaryPrimitives.ReadUInt16BigEndian(raw.AsSpan(4));
        if (raw.Length < 6 + length)
        {
            await AbandonAsync("unreadable configuration");
            return;
        }

        using var doc = JsonDocument.Parse(Encoding.UTF8.GetString(raw, 6, length));
        var root = doc.RootElement;
        var refusal = Text(root, "refusal");
        if (refusal.Length > 0)
        {
            if (++_handRefusals <= 3)
            {
                // An answer that came too late: ask again.
                log($"NEW HAND: refused ({refusal}), asking again");
                _handTicket = 0;
                await RequestHandAsync();
                return;
            }

            await AbandonAsync("refused: " + refusal, TimeSpan.FromMinutes(30));
            return;
        }

        var (body, wrong, hours, said) = HandConfirm(root, ticket);
        if (body is null)
        {
            await AbandonAsync(wrong, hours > 0 ? TimeSpan.FromHours(hours) : null);
            return;
        }

        _handTicket = ticket;
        await upstream.InjectAsync(schemas.IdOf("NewHandConfirmMessage"), body, _me, false, _token);
        _lastSent = DateTime.UtcNow;
        log("NEW HAND: " + said);
        if (Text(root, "phase") == "dofus")
        {
            Step(Hand.Dofus, "Nouvelle Main : confirmée avec les Dofus gardés…");
        }
        else
        {
            Step(Hand.Choice, "Nouvelle Main : choix confirmés…");
        }
    }

    /// <summary>
    /// The answer to a configuration, as the client writes it for its own "Nouvelle Main rapide": ticket, the choices of ranks 1 to 4 (a byte
    /// each), two inherited spells (a short each), the Dofus (a count in one byte, then their ids), the class spell (short), the choice of
    /// rank 5 (byte), the third inherited spell (short), then the family of Forge kept by each spell (a byte each, only when one is chosen).
    /// No body when the last Nouvelle Main cannot be repeated exactly: nothing is chosen for the player.
    /// </summary>
    internal static (byte[]? Body, string Wrong, int Hours, string Said) HandConfirm(JsonElement root, int ticket)
    {
        static (byte[]?, string, int, string) No(string why, int hours = 1) => (null, why, hours, string.Empty);

        var phase = Text(root, "phase");
        if (phase is not ("choice" or "dofus"))
        {
            return No("unknown step " + phase, 0);
        }

        if (Text(root, "mode") != "reset" || (root.TryGetProperty("classChange", out var change) && change.ValueKind == JsonValueKind.Object))
        {
            return No("a first incarnation or a change of class: made by hand");
        }

        var final = phase == "dofus";
        var before = Ints(root, final ? "preparedChoices" : "previousChoices");
        var ranks = Items(root, "rows").Select(row => Whole(row, "rank")).Where(rank => rank is >= 1 and <= 5).ToHashSet();
        var choices = Enumerable.Range(1, 5).Select(rank => ranks.Contains(rank) ? before.ElementAtOrDefault(rank - 1) : 0).ToList();
        var spell = Whole(root, "previousClassRootSpellId");
        if (ranks.Count != Math.Min(Whole(root, "rank"), 5) || ranks.Any(rank => choices[rank - 1] is not (1 or 2))
            || !Items(root, "classRoots").Any(root2 => Whole(root2, "spellId") == spell) || spell is <= 0 or > short.MaxValue)
        {
            return No("no earlier choices to repeat: make this Nouvelle Main by hand once");
        }

        var known = Items(root, "inheritance").ToDictionary(x => Whole(x, "spellId"));
        var kept = Ints(root, final ? "preparedInheritedSpellIds" : "previousInheritedSpellIds");
        // Rank 4: two spells are kept (one when the second choice is made), one more from the seventh Table on.
        var most = choices[3] == 0 ? 0 : (choices[3] == 1 ? 2 : 1) + (Whole(root, "rank") >= 7 ? 1 : 0);
        var need = Math.Min(most, known.Values.Count(x => !Truth(x, "inheritedLastIncarnation")));
        if (kept.Count != need || kept.Any(id => id is <= 0 or > short.MaxValue || !known.TryGetValue(id, out var x) || Truth(x, "inheritedLastIncarnation")))
        {
            return No($"the {need} inherited spell(s) of the last time are not all there: make this Nouvelle Main by hand once");
        }

        var forges = new byte[3];
        if (final)
        {
            foreach (var forge in Items(root, "preparedInheritedForges"))
            {
                var (at, family) = (kept.IndexOf(Whole(forge, "spellId")), Whole(forge, "modType"));

                // With the second choice of rank 4, the first spell keeps every Forge: no family to say.
                if (at >= 0 && !(at == 0 && choices[3] == 2) && family is > 0 and <= 255
                    && Items(known[kept[at]], "forgeFamilies").Any(x => Whole(x, "modType") == family))
                {
                    forges[at] = (byte)family;
                }
            }
        }

        var room = Whole(root, "maxDofus") is > 0 and <= 6 and var allowed ? allowed : 6;
        var dofus = final ? Items(root, "dofus").Where(d => Truth(d, "selected")).Take(room).Select(d => Whole(d, "objectUid")).ToList() : [];
        using var stream = new MemoryStream();
        void Number(int value, int bytes)
        {
            for (var shift = 8 * (bytes - 1); shift >= 0; shift -= 8)
            {
                stream.WriteByte((byte)(value >> shift));
            }
        }

        Number(ticket, 4);
        choices.Take(4).ToList().ForEach(choice => Number(choice, 1));
        Number(kept.ElementAtOrDefault(0), 2);
        Number(kept.ElementAtOrDefault(1), 2);
        Number(dofus.Count, 1);
        dofus.ForEach(uid => Number(uid, 4));
        Number(spell, 2);
        Number(choices[4], 1);
        Number(kept.ElementAtOrDefault(2), 2);
        if (forges.Any(family => family != 0))
        {
            stream.Write(forges);
        }

        return (stream.ToArray(), string.Empty, 0, $"{phase}, choices {string.Join(' ', choices)}, class spell {spell}, inherited {string.Join(' ', kept)}, {dofus.Count} Dofus");
    }

    private static int Whole(JsonElement item, string name) =>
        item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : 0;

    private static bool Truth(JsonElement item, string name) => item.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private static IEnumerable<JsonElement> Items(JsonElement root, string name) =>
        root.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];

    private async Task AbandonAsync(string why, TimeSpan? retry = null)
    {
        log("NEW HAND given up: " + why);
        _handNext = DateTime.UtcNow + (retry ?? TimeSpan.FromMinutes(10));
        if (upstream.Duo is { } duo && duo.Actor == _me && upstream.MainCharacter != 0)
        {
            await GiveBackAsync(IsCompanion ? "Nouvelle Main abandonnée, la main revient au chef." : "Nouvelle Main abandonnée.", keepRetry: true);
            return;
        }

        Release(null);
    }

    private async Task GiveBackAsync(string state, bool keepRetry = false)
    {
        if (!keepRetry)
        {
            _handNext = DateTime.UtcNow + TimeSpan.FromMinutes(2);
        }

        if (await upstream.SwitchToAsync(upstream.MainCharacter, _token))
        {
            Step(Hand.Back, state);
            return;
        }

        Release(null);
    }

    private string HandDone => IsCompanion ? "Nouvelle Main faite, la main revient au chef." : "Nouvelle Main faite.";

    private void Release(TimeSpan? retry)
    {
        if (retry is { } wait)
        {
            _handNext = DateTime.UtcNow + wait;
        }

        HandOwner.Yielding = false;
        HandOwner.HandWantedAt = default;

        Step(Hand.Idle, string.Empty);
    }

    private void Step(Hand hand, string state)
    {
        if (hand is Hand.Idle or Hand.Yield)
        {
            _handTicket = 0;
            _handRefusals = 0;
        }

        _hand = hand;
        _handSince = DateTime.UtcNow;
        slot.NewHand = state;
    }

    private static string Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : string.Empty;

    private static List<int> Ints(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
            ? [.. value.EnumerateArray().Select(v => v.TryGetInt32(out var i) ? i : -1)]
            : [];
}
