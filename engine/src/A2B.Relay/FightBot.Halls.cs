using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace A2B.Relay;

/// <summary>
/// The dungeons whose boss is behind an NPC: a room without monsters, where somebody has to be spoken to (seen on 24 December when the player did it
/// at the Comte Harebourg's and Tengu Givrefoux's). In such a room the bot speaks to the NPC and chooses the reply by its text
/// (alea-npc-replies.json): what leads on, never what leaves or gives things away; a key only when nothing else opens.
/// The rooms known from the client's own files, with who stands there and what to say, are in alea-halls.json; its "quiet" ones are there for quests. What the player answers by hand is kept (npc-halls.json) and comes first.
/// When nothing works, the dungeon joins the list of those to work on, with what the NPC said. The Blops and the Minotot have their own files.
/// </summary>
internal sealed partial class FightBot
{
    private const int HallTries = 3;

    /// <summary>What leaves, refuses or asks for something: never said.</summary>
    [GeneratedRegex(@"^(non\b|ne pas|refuser|renoncer|sortir|quitter|partir|s'en aller|s'enfuir|se sauver|retourner|revenir|reprendre|terminer|prendre|changer d'avis|(le|la|les) (remercier|laisser)|remercier|rester|téléporter|acheter|vendre|payer|donner|remettre|proposer|offrir|échanger|mentir|abandonner)|kamas|échange|sortir|quitter|s'en aller|l'entrée", RegexOptions.IgnoreCase)]
    private static partial Regex HallNever();

    /// <summary>Paying the way in with the bunch of keys or a key, as a player does.</summary>
    [GeneratedRegex(@"^(utiliser|donner|montrer|confirmer|accepter|passer|prouver|entrer)\b.*(trousseau|\bclefs?\b|\bclés?\b)", RegexOptions.IgnoreCase)]
    private static partial Regex HallKey();

    [GeneratedRegex(@"affronter|combat|attaquer|défier|salle|rencontre|hommage|déranger|faire face|gardien|trône|maître des lieux|confirmer", RegexOptions.IgnoreCase)]
    private static partial Regex HallBoss();

    [GeneratedRegex(@"entrer|monter|descendre|accéder|passer|suivre|audience|pénétrer|se rendre|franchir|emprunter|passage|rejoindre|en haut|au fond", RegexOptions.IgnoreCase)]
    private static partial Regex HallOn();

    [GeneratedRegex(@"^(oui|accepter|d'accord|continuer|poursuivre|écouter|hocher)|prêt", RegexOptions.IgnoreCase)]
    private static partial Regex HallYes();

    private static readonly object HallGate = new();
    private static Dictionary<int, string>? _replyTexts;
    private static Dictionary<long, int[]>? _hallsLearnt;
    private static (Dictionary<long, (int[] Npcs, int[] Replies)> Halls, HashSet<int> Quiet)? _hallsKnown;

    /// <summary>The NPCs of this map: their number on it, and which one they are.</summary>
    private readonly Dictionary<long, int> _speakers = [];
    private readonly List<int> _saidByHand = [];
    private long _speakersMap, _saidMap, _hallMap;
    private DateTime _saidAt, _hallAt;
    private int _hallTries;

    /// <summary>Why the dungeon stops here, when it is not a fight lost.</summary>
    private string _hallWhy = string.Empty;

    private string HallsPath => Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "npc-halls.json");

    /// <summary>How much a reply leads on to the boss; 0: nothing known; below 0: never said.</summary>
    internal static int HallScore(string text)
    {
        if (text.Length == 0)
        {
            return 0;
        }

        if (HallKey().IsMatch(text) && !text.Contains("sans utiliser", StringComparison.OrdinalIgnoreCase))
        {
            // Only when nothing leads on for free; the bunch of keys before a key of the bag.
            return text.Contains("trousseau", StringComparison.OrdinalIgnoreCase) ? 12 : 10;
        }

        if (HallNever().IsMatch(text))
        {
            return -1;
        }

        var score = HallBoss().IsMatch(text) ? 60 : HallOn().IsMatch(text) ? 40 : HallYes().IsMatch(text) ? 20 : 0;

        // « Rendre hommage à Tengu », not « Déranger Tengu et Fuji »: the boss alone rather than with another one.
        return score > 0 && text.Contains(" et ", StringComparison.OrdinalIgnoreCase) ? score - 5 : score;
    }

    private static string ReplyText(int reply)
    {
        lock (HallGate)
        {
            if (_replyTexts is null)
            {
                _replyTexts = [];
                try
                {
                    var path = Path.Combine(BotHub.DataDir, "alea-npc-replies.json");
                    if (File.Exists(path))
                    {
                        _replyTexts = (JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? []).ToDictionary(e => int.Parse(e.Key, CultureInfo.InvariantCulture), e => e.Value);
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException)
                {
                }
            }

            return _replyTexts.GetValueOrDefault(reply, string.Empty);
        }
    }

    private static (Dictionary<long, (int[] Npcs, int[] Replies)> Halls, HashSet<int> Quiet) HallsKnown()
    {
        lock (HallGate)
        {
            if (_hallsKnown is null)
            {
                _hallsKnown = ([], []);
                try
                {
                    var path = Path.Combine(BotHub.DataDir, "alea-halls.json");
                    if (File.Exists(path))
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(path));
                        static int[] Ids(JsonElement list) => [.. list.EnumerateArray().Select(i => i.GetInt32())];
                        _hallsKnown = (doc.RootElement.GetProperty("halls").EnumerateObject().ToDictionary(h => long.Parse(h.Name, CultureInfo.InvariantCulture),
                            h => (Ids(h.Value.GetProperty("npcs")), Ids(h.Value.GetProperty("replies")))), [.. Ids(doc.RootElement.GetProperty("quiet"))]);
                    }
                }
                catch (Exception e) when (e is IOException or JsonException or FormatException or KeyNotFoundException)
                {
                }
            }

            return _hallsKnown.Value;
        }
    }

    private Dictionary<long, int[]> HallsLearnt()
    {
        if (_hallsLearnt is null)
        {
            _hallsLearnt = [];
            try
            {
                if (File.Exists(HallsPath))
                {
                    _hallsLearnt = (JsonSerializer.Deserialize<Dictionary<string, int[]>>(File.ReadAllText(HallsPath)) ?? []).ToDictionary(e => long.Parse(e.Key, CultureInfo.InvariantCulture), e => e.Value);
                }
            }
            catch (Exception e) when (e is IOException or JsonException or FormatException)
            {
                log($"HALL npc-halls.json not read ({e.Message})");
            }
        }

        return _hallsLearnt;
    }

    private void NoteSpeaker(IReadOnlyDictionary<string, object?> actor)
    {
        if (Zia || !actor.TryGetValue("npcId", out var id) || id is null || !actor.TryGetValue("contextualId", out var here))
        {
            return;
        }

        if (_speakersMap != _mapId)
        {
            _speakers.Clear();
            _speakersMap = _mapId;
        }

        _speakers[ToLong(here)] = (int)ToLong(id);
    }

    /// <summary>The player answers an NPC in a room without monsters: kept when it leads to another room of the dungeon.</summary>
    private void NoteHallReply(byte[] body)
    {
        if (Zia || _inFight || _groups.Count > 0 || !BotHub.IsDungeonMap(_mapId) || schemas.TryDecode(schemas.IdOf("NpcDialogReplyMessage"), body) is not { } said)
        {
            return;
        }

        if (_saidMap != _mapId || DateTime.UtcNow - _saidAt > TimeSpan.FromSeconds(60))
        {
            _saidByHand.Clear();
        }

        (_saidMap, _saidAt) = (_mapId, DateTime.UtcNow);
        _saidByHand.Add((int)ToLong(said["replyId"]));
    }

    /// <summary>A new map, called before the bot's own is changed.</summary>
    private void NoteHallWay(long map)
    {
        if (map == _mapId)
        {
            return;
        }

        if (_saidByHand.Count > 0 && _saidMap == _mapId && DateTime.UtcNow - _saidAt < TimeSpan.FromSeconds(6)
            && BotHub.DungeonOf(_mapId) is { } dungeon && BotHub.HasRoom(dungeon, map))
        {
            lock (HallGate)
            {
                var known = HallsLearnt();
                known[_mapId] = [.. _saidByHand.Distinct()];
                log($"HALL learnt from the player on map {_mapId}: replies {string.Join(",", known[_mapId])}");
                try
                {
                    File.WriteAllText(HallsPath, JsonSerializer.Serialize(known.ToDictionary(e => e.Key.ToString(CultureInfo.InvariantCulture), e => e.Value)));
                }
                catch (IOException)
                {
                }
            }
        }

        _saidByHand.Clear();
    }

    /// <summary>
    /// In a dungeon room without monsters: the NPC is asked to lead on. <paramref name="same"/>: the replies of the leader, already gone in.
    /// Returns whether the room was handled here.
    /// </summary>
    private async Task<bool> AskTheHallAsync(int[]? same = null)
    {
        if (Zia || IsCompanion || _inFight || Paused || !_mapReady || _groups.Count > 0 || _mode is "harvest" or "dreams" or "arena" || !BotHub.IsDungeonMap(_mapId)
            || _mapId is BlopHall or MinototHall || _speakersMap != _mapId || _speakers.Count == 0 || (same is null && (_dungeonDone || _leavesRoom)))
        {
            return false;
        }

        var (halls, quiet) = HallsKnown();
        var hallKnown = halls.TryGetValue(_mapId, out var told);
        var ask = _speakers.Where(s => hallKnown ? told.Npcs.Contains(s.Value) : !quiet.Contains(s.Value)).ToList();
        if (ask.Count == 0)
        {
            return false;
        }

        if (_bossLost && _bossLostMap == _mapId)
        {
            // Beaten in this very room: the boss comes back by itself.
            return false;
        }

        if (_hallMap != _mapId)
        {
            (_hallMap, _hallTries, _hallAt) = (_mapId, 0, DateTime.MinValue);
        }

        if (_hallTries >= HallTries)
        {
            return false;
        }

        if (DateTime.UtcNow - _hallAt < TimeSpan.FromSeconds(6))
        {
            return true;
        }

        var hall = _mapId;

        // Monsters may still be on their way.
        if (await WaitAsync((name, _) => _groups.Count > 0 || _inFight || name == "CurrentMapMessage", Math.Clamp(2.5 - (DateTime.UtcNow - _arrivedAt).TotalSeconds, 0.05, 2.5)) || _mapId != hall)
        {
            return false;
        }

        await WaitClientQuietAsync();
        if (_inFight || Paused || _mapId != hall || _groups.Count > 0)
        {
            return true;
        }

        _hallAt = DateTime.UtcNow;
        _hallTries++;
        int[] learnt;
        lock (HallGate)
        {
            learnt = same ?? [.. HallsLearnt().GetValueOrDefault(hall, []), .. hallKnown ? told.Replies : []];
        }

        var heard = string.Empty;
        foreach (var (npc, kind) in ask)
        {
            var said = new List<int>();
            int Choose(List<int> offered)
            {
                heard = string.Join(" / ", offered.Select(r => ReplyText(r) is { Length: > 0 } text ? $"« {text} »" : $"réponse {r}"));
                var left = offered.Where(r => !said.Contains(r)).ToList();
                var known = learnt.FirstOrDefault(left.Contains);
                var best = known != 0 ? known : left.Select(r => (Reply: r, Score: HallScore(ReplyText(r)))).Where(r => r.Score > 0).OrderByDescending(r => r.Score).ThenBy(r => left.IndexOf(r.Reply)).FirstOrDefault().Reply;
                if (best == 0 && offered.Count == 1 && left.Count == 1 && HallScore(ReplyText(left[0])) == 0)
                {
                    best = left[0];
                }

                if (best != 0)
                {
                    said.Add(best);
                    slot.Hall = (hall, [.. said]);
                    log($"HALL answers {best} « {ReplyText(best)} » out of {string.Join(",", offered)}");
                }

                return best;
            }

            log($"HALL no monster on map {hall}: speaking to NPC {kind} ({_hallTries}/{HallTries})");
            Tell("Parle au PNJ du donjon", "Pas de monstres dans cette salle : demande à passer");
            if (await SpeakAsync(npc, 3, [], [], false, 6, [], Choose) || _mapId != hall)
            {
                log($"HALL led to map {_mapId}");
                return true;
            }

            if (_inFight || Paused)
            {
                return true;
            }

            await SendAsync("LeaveDialogRequestMessage", new Dictionary<string, object?>());
            await Task.Delay(700 + Random.Shared.Next(500), _token);
        }

        if (_hallTries < HallTries || same is not null)
        {
            return true;
        }

        _hallWhy = heard.Length > 0 ? $"Le PNJ de la salle ne laisse pas passer. Il propose : {heard}" : "Le PNJ de la salle sans monstres ne répond pas";
        log($"HALL left aside: {_hallWhy}");
        Tell("Bloqué dans le donjon", "Le PNJ de la salle ne laisse pas passer : réponds-lui une fois à la main, le bot retiendra.");
        if (_mode is "table" or "route")
        {
            // Goes on like after a boss lost for good: the next dungeon.
            BossOver(false);
            _dungeonFinished = true;
            _leavesRoom = true;
        }
        else if (BotHub.DungeonOf(hall) is { } stuck)
        {
            NoteUnhandled(stuck, _hallWhy);
            _hallWhy = string.Empty;
        }

        return true;
    }
}
