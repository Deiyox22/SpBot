namespace A2B.Relay;

/// <summary>
/// La Table (Alea's Ascension): to take the next rank, the server asks to finish the dungeons of the character's Table at a Tourment tier.
/// Its state comes in message 12166 (the rank aimed at, the tier asked, and each dungeon with its best tier and whether it counts already).
/// The first ranks have no such message: their Table is an achievement (AscensionStatusMessage), whose steps are dungeons to finish, in no tier.
/// In the "table" mode the bot plays them one after the other, launched the way the client launches them (its Tourment panel).
/// </summary>
internal sealed partial class FightBot
{
    private const string TableMessage = "Alea12166";

    private sealed record TableDungeon(int Id, int Mode, int Best, bool Done);

    private sealed record TableState(int Rank, int Tourment, bool Ready, List<TableDungeon> Dungeons)
    {
        /// <summary>How many of the dungeons are enough: 10 in the first ranks, whose achievement lists more (the client's own count).</summary>
        public int Need { get; init; } = Dungeons.Count;

        /// <summary>The dungeons asked are done: only the level may still be missing.</summary>
        public bool Complete { get; init; }

        /// <summary>Why the server does not give the rank yet, in its words.</summary>
        public string Refusal { get; init; } = string.Empty;
    }

    private int _rankTries;

    private TableState? _table;
    private string _tableText = string.Empty;

    /// <summary>The steps of the Table the bot has no dungeon for, those lost for good, and those whose key could not be bought.</summary>
    private readonly List<string> _tableUnknown = [];
    private readonly HashSet<int> _tableLost = [];

    /// <summary>The keys that could not be bought, with why; forgotten when the player starts the bot again.</summary>
    private readonly Dictionary<int, string> _tableNotSold = [];
    private DateTime _tableRunSince = DateTime.MinValue;
    private DateTime _tableAsked = DateTime.MinValue;
    private static (Dictionary<int, int> Achievements, Dictionary<int, int> Objectives)? _ladder;

    /// <summary>The dungeon of an achievement or of a gate's step (data/alea-ladder.json, engine/tools/AleaData/ladder.py), 0 when unknown.</summary>
    private int LadderDungeon(int achievement, int objective)
    {
        if (_ladder is null)
        {
            Dictionary<int, int> achievements = [], objectives = [];
            try
            {
                using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(BotHub.DataDir, "alea-ladder.json")));
                foreach (var (part, into) in new[] { ("achievements", achievements), ("objectives", objectives) })
                {
                    foreach (var one in document.RootElement.GetProperty(part).EnumerateObject())
                    {
                        into[int.Parse(one.Name, System.Globalization.CultureInfo.InvariantCulture)] = one.Value.GetInt32();
                    }
                }
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or KeyNotFoundException or FormatException)
            {
                log($"dungeons of the Table not read: {e.Message}");
            }

            _ladder = (achievements, objectives);
        }

        return _ladder.Value.Objectives.TryGetValue(objective, out var byStep) ? byStep : _ladder.Value.Achievements.GetValueOrDefault(achievement);
    }

    /// <summary>The Table of the first ranks: the steps of the achievement asked for the next rank.</summary>
    private void TrackLadder(IReadOnlyDictionary<string, object?> fields)
    {
        if (fields.GetValueOrDefault("finalMastery") is true)
        {
            _tableUnknown.Clear();
            NoteTable(new TableState((int)ToLong(fields["rank"]), 0, false, []) { Complete = true, Refusal = "toutes les Tables sont accomplies" });
            return;
        }

        if (fields.GetValueOrDefault("entries") is not List<object?> { Count: > 0 } entries)
        {
            return;
        }

        var rank = (int)ToLong(fields["nextRank"]);
        if (_table is { Tourment: > 0 } known && known.Rank == rank)
        {
            // The dungeons and their tier were named by the Table's own message.
            return;
        }

        _tableUnknown.Clear();
        List<TableDungeon> dungeons = [];
        foreach (var step in entries.OfType<IReadOnlyDictionary<string, object?>>())
        {
            var done = step.GetValueOrDefault("done") is true;
            if (LadderDungeon((int)ToLong(step["achievementId"]), (int)ToLong(step["objectiveId"])) is > 0 and var id)
            {
                dungeons.Add(new TableDungeon(id, 0, 0, done));
            }
            else if (!done)
            {
                _tableUnknown.Add(step.GetValueOrDefault("name") as string ?? "?");
            }
        }

        NoteTable(new TableState(rank, 0, fields.GetValueOrDefault("ready") is true, dungeons)
        {
            Need = Math.Min(10, entries.Count),
            Complete = fields.GetValueOrDefault("complete") is true,
            Refusal = fields.GetValueOrDefault("refusal") as string ?? string.Empty,
        });
    }

    /// <summary>The Table's dungeons finished since the server last said so, and those that could not be launched (no key, refused).</summary>
    private readonly HashSet<int> _tableDone = [], _tableSkipped = [];

    /// <summary>The dungeons the bot must not play by itself (monster-rules.json "skipDungeons"), with why.</summary>
    private static Dictionary<int, string>? _skipDungeons;

    private Dictionary<int, string> SkipDungeons()
    {
        if (_skipDungeons is null)
        {
            var all = new Dictionary<int, string>();
            try
            {
                var path = Path.Combine(Path.GetDirectoryName(knowledgePath) ?? ".", "monster-rules.json");
                using var document = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
                if (document.RootElement.TryGetProperty("skipDungeons", out var skip))
                {
                    foreach (var d in skip.EnumerateArray())
                    {
                        all[d.GetProperty("id").GetInt32()] = d.GetProperty("why").GetString() ?? string.Empty;
                    }
                }
            }
            catch (Exception e) when (e is IOException or System.Text.Json.JsonException or KeyNotFoundException or InvalidOperationException)
            {
                log($"dungeons to skip not read: {e.Message}");
            }

            _skipDungeons = all;
        }

        return _skipDungeons;
    }

    /// <summary>The kamas staked at each Tourment tier (TourmentCatalogMessage), for the log.</summary>
    private readonly Dictionary<int, long> _tourmentStake = [];

    private void TrackTable(string name, IReadOnlyDictionary<string, object?> fields)
    {
        if (name == "TourmentCatalogMessage" && fields.GetValueOrDefault("tiers") is List<object?> tiers)
        {
            for (var i = 0; i < tiers.Count; i++)
            {
                if (tiers[i] is IReadOnlyDictionary<string, object?> tier && tier.GetValueOrDefault("stakeKamas") is { } stake)
                {
                    _tourmentStake[i + 1] = ToLong(stake);
                }
            }

            return;
        }

        if (name == "AscensionStatusMessage")
        {
            TrackLadder(fields);
            return;
        }

        if (name != TableMessage || fields.GetValueOrDefault("ladders") is not List<object?> ladders)
        {
            return;
        }

        var dungeons = ladders.OfType<IReadOnlyDictionary<string, object?>>()
            .Select(l => new TableDungeon((int)ToLong(l["dungeonId"]), (int)ToLong(l["mode"]), (int)ToLong(l["bestTourment"]), l["done"] is true))
            .ToList();
        _tableUnknown.Clear();
        NoteTable(new TableState((int)ToLong(fields["targetRank"]), (int)ToLong(fields["requiredTourment"]), fields["ready"] is true, dungeons) { Refusal = fields.GetValueOrDefault("refusal") as string ?? string.Empty });
    }

    private void NoteTable(TableState table)
    {
        if (_table is { } old && old.Rank != table.Rank)
        {
            // Another rank: its dungeons may be the same ones, to play again.
            _tableDone.Clear();
            _blopRuns = 0;
            _tableSkipped.Clear();
            _tableLost.Clear();
            _tableLosses.Clear();
            _tableNotSold.Clear();
        }

        table = table with { Dungeons = InOrder(table.Dungeons) };
        _table = table;
        var dungeons = table.Dungeons;

        // The server's word replaces what the bot assumed.
        _tableDone.RemoveWhere(id => dungeons.Any(d => d.Id == id && d.Done));
        var done = dungeons.Count(d => d.Done || _tableDone.Contains(d.Id));
        var text = _table.Ready
            ? $"Rang {_table.Rank} prêt à prendre ({Math.Min(done, table.Need)}/{table.Need} donjons faits)."
            : $"Rang {_table.Rank} : {Math.Min(done, table.Need)}/{table.Need} donjons faits{(_table.Tourment > 0 ? $" en Tourment {_table.Tourment}" : string.Empty)}."
                + (NextTableDungeon() is { } next ? $" Prochain : {BotHub.DungeonName(next.Id)}." : string.Empty);
        slot.Table = text;
        if (text != _tableText)
        {
            _tableText = text;
            log($"TABLE rank {_table.Rank}, Tourment {_table.Tourment}, ready={_table.Ready}: "
                + string.Join(", ", dungeons.Select(d => $"{BotHub.DungeonName(d.Id)} ({d.Id}) best {d.Best}{(d.Done ? " done" : string.Empty)}")));
        }
    }

    /// <summary>The keys held for <paramref name="dungeon"/>; -1 when the game's data names no key for it.</summary>
    private long KeysFor(int dungeon) => BotHub.KeyOf(dungeon) is > 0 and var gid ? _items.Values.Where(i => i.Gid == gid).Sum(i => i.Quantity) : -1;

    /// <summary>The next dungeon of the Table to play: not done, not given up, with its key (or none known).</summary>
    private TableDungeon? NextTableDungeon() =>
        _table is null or { Ready: true } or { Complete: true } ? null : _table.Dungeons.FirstOrDefault(d => !d.Done && !_tableDone.Contains(d.Id) && !_tableSkipped.Contains(d.Id) && !SkipDungeons().ContainsKey(d.Id) && (OpensWithoutKey(d.Id) || KeysFor(d.Id) != 0));

    /// <summary>In the "table" mode, out of a dungeon: starts the Table's next dungeon when there is one to play.</summary>
    private async Task<bool> MaybeStartTableAsync()
    {
        if (_looping || _dungeonDone || BotHub.IsDungeonMap(_mapId) || _inFight)
        {
            return false;
        }

        if (_table is null or { Tourment: 0 })
        {
            await AskTableAsync();
        }

        await TakeRankAsync();
        if (_table is null)
        {
            if (!_inFight && !slot.Settings.Paused)
            {
                const string unknown = "La Table n'est pas connue : le jeu ne l'a pas envoyée. Ouvre l'Ascension dans le jeu, puis relance le bot.";
                log("TABLE stop: " + unknown);
                slot.SetPaused(true, unknown);
            }

            return false;
        }

        if (NextTableDungeon() is null)
        {
            await BuyTableKeyAsync();
        }

        if (_inFight || slot.Settings.Paused)
        {
            return false;
        }

        if (NextTableDungeon() is null)
        {
            StopTable();
            return false;
        }

        _looping = true;
        _runs = 0;
        _dungeonDone = true;
        return true;
    }

    /// <summary>
    /// The rank is ready: takes it, as the client's "Ascension" button does (one click, no question: the game's guide says that nothing is
    /// reset, the level and the cards stay), then reads the next Table. Refused twice, it is left to the player.
    /// </summary>
    private async Task TakeRankAsync()
    {
        while (_table is { Ready: true } ready && _rankTries < 2 && !_inFight && !slot.Settings.Paused)
        {
            _rankTries++;
            log($"TABLE rank {ready.Rank} is ready: taking it");
            Tell($"Valide le rang {ready.Rank}", "La Table est faite.");
            await Task.Delay(1000, _token);
            long rank = 0;
            await SendAsync("AscensionRequestMessage", new Dictionary<string, object?>());
            await WaitAsync((name, fields) => _inFight || (name == "AscensionResultMessage" && (rank = ToLong(fields["rank"])) > 0) || _table?.Rank > ready.Rank, 8);
            if (rank == 0 && !(_table?.Rank > ready.Rank))
            {
                _tableAsked = DateTime.MinValue;
                await AskTableAsync();
                if (!(_table?.Rank > ready.Rank))
                {
                    log($"TABLE rank {ready.Rank}: no answer to the Ascension (try {_rankTries})");
                    continue;
                }
            }

            log($"TABLE rank {ready.Rank} taken");
            _rankTries = 0;
            if (_table?.Rank <= ready.Rank)
            {
                // What was known is the old rank's: never taken twice, the next Table is asked.
                _table = null;
                _tableAsked = DateTime.MinValue;
                await AskTableAsync();
            }
        }
    }

    /// <summary>Asks where the Ascension stands, as the client does when its panel opens (at most every 20 seconds), and waits a little for it.</summary>
    private async Task AskTableAsync()
    {
        if (DateTime.UtcNow - _tableAsked < TimeSpan.FromSeconds(20) || _inFight)
        {
            return;
        }

        _tableAsked = DateTime.UtcNow;
        await SendAsync("AscensionStatusRequestMessage", new Dictionary<string, object?>());
        await WaitAsync((name, _) => name is "AscensionStatusMessage" or TableMessage, 4);
    }

    /// <summary>The Table's dungeons that only miss their key, which was not looked for yet.</summary>
    private List<TableDungeon> TableKeysToBuy() =>
        !slot.Settings.BuyKeys || _table is { Ready: true } or { Complete: true } ? [] : _table?.Dungeons.Where(d => !d.Done && !_tableDone.Contains(d.Id) && !_tableSkipped.Contains(d.Id) && !_tableNotSold.ContainsKey(d.Id)
            && !SkipDungeons().ContainsKey(d.Id) && !OpensWithoutKey(d.Id) && KeysFor(d.Id) == 0).ToList() ?? [];

    /// <summary>No dungeon of the Table can be opened: buys the key of one, when the player lets the bot buy keys.</summary>
    private async Task BuyTableKeyAsync()
    {
        if (_tableRunSince != slot.RunningSince)
        {
            // Started again: the player may have put kamas on the character or raised the price.
            _tableRunSince = slot.RunningSince;
            _tableNotSold.Clear();
        }

        foreach (var dungeon in TableKeysToBuy())
        {
            slot.Settings.DungeonId = dungeon.Id;
            slot.Settings.KeyGid = BotHub.KeyOf(dungeon.Id);
            _shopNext = DateTime.MinValue;
            var needed = KeysPerRun - TeamKeys;
            if (!ShopDue(needed))
            {
                return;
            }

            if (await BuyKeysAsync(needed) > 0)
            {
                // The bag's news may come just after the purchase.
                await WaitAsync((_, _) => KeysFor(dungeon.Id) > 0, 3);
                return;
            }

            if (_inFight || slot.Settings.Paused)
            {
                return;
            }

            _tableNotSold[dungeon.Id] = _shopWhy.Length > 0 ? _shopWhy : "absente ou trop chère";
        }
    }

    /// <summary>A dungeon of the Table is over: won, it counts; lost, it is left for the player; the next one is played.</summary>
    private void NoteTableBoss(bool won)
    {
        var blopsLeft = _dungeonId == BlopDungeon && !BlopsOver(won);
        if (won && blopsLeft && _mode == "table")
        {
            if (_blopRuns >= BlopRunsMost)
            {
                log("TABLE Clos des Blops: played many times and still not counted, left aside");
                _tableSkipped.Add(_dungeonId);
            }

            // One Blop Royal beaten, and the Table wants the four: the dungeon is played again, for another one.
            return;
        }

        if (_mode == "table" && _table?.Dungeons.Any(d => d.Id == PlayedDungeon) == true)
        {
            if (won)
            {
                _tableLosses.Remove(PlayedDungeon);
            }
            else if (_tableLosses.GetValueOrDefault(PlayedDungeon) is > 0 and < BossTries and var losses)
            {
                // Thrown out by its first defeats: it is entered again for the tries left.
                log($"TABLE {BotHub.DungeonName(PlayedDungeon)} lost {losses} time(s) of {BossTries}: tried again");
                return;
            }

            (won ? _tableDone : _tableSkipped).Add(PlayedDungeon);
            if (!won)
            {
                _tableLost.Add(PlayedDungeon);
            }

            log($"TABLE {BotHub.DungeonName(PlayedDungeon)} {(won ? "finished" : "lost: not handled, left aside")}");
            if (!won)
            {
                Tell($"{BotHub.DungeonName(PlayedDungeon)} : non géré", $"{BossTries} essais ratés : le bot passe au donjon suivant.");
            }
        }
    }

    /// <summary>Launches the Table's next dungeon, from anywhere (the server takes the character in); stops when none is left.</summary>
    private async Task NextTableAsync()
    {
        if (_table is null)
        {
            // Started inside a dungeon: the Table was never asked for.
            await AskTableAsync();
        }

        await TakeRankAsync();

        // Which dungeons open without a bag key: unknown after a restart inside a dungeon, only those with no known key were then tried (24 Dec).
        await RefreshKeyRingAsync();
        if (_inFight)
        {
            return;
        }

        _refusal = string.Empty;
        foreach (var byHand in _table?.Dungeons.Where(d => !d.Done && SkipDungeons().ContainsKey(d.Id)) ?? [])
        {
            NoteUnhandled(byHand.Id, SkipDungeons()[byHand.Id], once: true);
        }

        while (NextTableDungeon() is { } next && _table is { } table)
        {
            // The dungeon followed, for the key count and the interface.
            slot.Settings.DungeonId = next.Id;
            if (BotHub.KeyOf(next.Id) is > 0 and var key)
            {
                slot.Settings.KeyGid = key;
            }

            if (!await SquadMayEnterAsync(next.Id, table.Tourment > 0))
            {
                _dungeonDone = true;
                return;
            }

            _runs++;
            _entryByHand = false;
            _lastEntryName = table.Tourment == 0 ? "DungeonLaunchRequestMessage" : "TourmentLaunchRequestMessage";
            _lastEntry = table.Tourment == 0
                ? schemas.EncodeBody("DungeonLaunchRequestMessage", new Dictionary<string, object?> { ["dungeonId"] = next.Id })
                : TourmentLaunch(next.Id, table.Tourment, next.Mode);
            var id = table.Tourment == 0 ? schemas.IdOf("DungeonLaunchRequestMessage") : schemas.IdOf("TourmentLaunchRequestMessage");
            var stake = _tourmentStake.GetValueOrDefault(table.Tourment);
            var map = _mapId;
            foreach (var wait in (int[])[1000, 2000, 3000])
            {
                await Task.Delay(wait, _token);
                if (_mapId != map || _inFight)
                {
                    return;
                }

                if (StopsBeforeEntry)
                {
                    _dungeonDone = true;
                    _runs--;
                    LookAgain();
                    return;
                }

                log($"TABLE launching {BotHub.DungeonName(next.Id)} in Tourment {table.Tourment}{(stake > 0 ? $" (stake {stake} kamas)" : string.Empty)}, keys held {KeysFor(next.Id)}{(OpensWithoutKey(next.Id) ? ", opens without a bag key" : string.Empty)}");
                await upstream.InjectAsync(id, _lastEntry, _me, false, _token);
                if (await WaitAsync((name, fields) => name == "CurrentMapMessage" || (name == "Alea12152" && NoteRefusal(fields)), 3))
                {
                    return;
                }
            }

            log($"TABLE {BotHub.DungeonName(next.Id)} did not open: the next one is tried{(_refusal.Length > 0 ? $" (the game says: {_refusal})" : string.Empty)}");
            _tableSkipped.Add(next.Id);
            _refusals[next.Id] = _refusal;
            NoteUnhandled(next.Id, _refusal.Length > 0 ? $"Le jeu refuse l'entrée : {_refusal}" : "Le jeu n'a pas ouvert ce donjon");
            _refusal = string.Empty;
        }

        if (TableKeysToBuy().Count > 0 && !slot.Settings.Paused)
        {
            // The auction house opens outside only: there, the bot starts again by buying a key.
            _looping = false;
            if (BotHub.IsDungeonMap(_mapId))
            {
                await ExitDungeonAsync();
            }

            LookAgain();
            return;
        }

        StopTable();
        if (BotHub.IsDungeonMap(_mapId))
        {
            await ExitDungeonAsync();
        }
    }

    /// <summary>What the game wrote when it refused an entry, and for each dungeon refused.</summary>
    private string _refusal = string.Empty;

    private readonly Dictionary<int, string> _refusals = [];

    /// <summary>Keeps the game's own words on a refused entry. Always false: the wait goes on, the map may still come.</summary>
    private bool NoteRefusal(IReadOnlyDictionary<string, object?> fields)
    {
        if (fields.GetValueOrDefault("template") is string text)
        {
            _refusal = System.Text.RegularExpressions.Regex.Replace(text, "<[^>]*>", string.Empty).Trim().TrimEnd('.');
        }

        return false;
    }

    /// <summary>Nothing more to play on the Table: the bot stops and says why.</summary>
    private void StopTable()
    {
        _looping = false;
        if (_table is null || slot.Settings.Paused)
        {
            return;
        }

        var left = _table.Dungeons.Where(d => !d.Done && !_tableDone.Contains(d.Id)).ToList();
        var reason = _table.Ready ? $"La Table est faite, mais le jeu n'a pas validé le rang {_table.Rank} : prends-le dans le jeu."
            : _table.Complete || (left.Count == 0 && _tableUnknown.Count == 0)
            ? $"La Table du rang {_table.Rank} est faite{(_table.Refusal.Length > 0 ? " : " + _table.Refusal.TrimEnd('.') : string.Empty)}."
            : "La Table attend : " + string.Join(", ", left.GroupBy(d => WhyLeft(d.Id)).Select(g => $"{string.Join(", ", g.Select(d => BotHub.DungeonName(d.Id)))}{g.Key}")
                .Concat(_tableUnknown.Select(n => $"{n} (à faire à la main)"))) + ".";
        log("TABLE stop: " + reason);
        _rankTries = 0;
        slot.SetPaused(true, reason);
    }

    private DateTime _tableShownAt = DateTime.MinValue;

    /// <summary>The Table as its screen shows it, once a second at most.</summary>
    private void PublishTable()
    {
        if (_mode != "table" || _table is not { } table)
        {
            slot.TableSheet = null;
            return;
        }

        if (DateTime.UtcNow - _tableShownAt < TimeSpan.FromSeconds(1))
        {
            return;
        }

        _tableShownAt = DateTime.UtcNow;
        var next = NextTableDungeon()?.Id ?? 0;
        var inside = BotHub.IsDungeonMap(_mapId) ? _dungeonId : 0;
        slot.TableSheet = new BotHub.TableSheet(table.Rank, table.Need, table.Tourment, table.Ready,
        [
            .. table.Dungeons.Select(d => Step(d)),
            .. _tableUnknown.Select(n => new BotHub.TableStep(0, n, "manual", "Le bot ne sait pas le lancer : à faire à la main")),
        ]);

        BotHub.TableStep Step(TableDungeon d)
        {
            var (state, why) = d.Done || _tableDone.Contains(d.Id) ? ("done", string.Empty)
                : d.Id == inside ? ("now", string.Empty)
                : SkipDungeons().TryGetValue(d.Id, out var hand) ? ("manual", hand)
                : _tableLost.Contains(d.Id) ? ("lost", $"{BossTries} essais ratés : le bot est passé au suivant")
                : _tableSkipped.Contains(d.Id) ? ("refused", _refusals.GetValueOrDefault(d.Id) is { Length: > 0 } said ? $"Le jeu refuse l'entrée : {said}" : "Le jeu n'a pas ouvert ce donjon")
                : KeysFor(d.Id) == 0 && !OpensWithoutKey(d.Id) ? ("key", _tableNotSold.TryGetValue(d.Id, out var unsold) ? "Pas achetée : " + unsold : string.Empty)
                : (d.Id == next && inside == 0 ? "next" : "todo", WhyLater(d.Id));
            return new BotHub.TableStep(d.Id, BotHub.DungeonName(d.Id), state, why);
        }
    }

    /// <summary>Why a dungeon of the Table was not played, in brackets.</summary>
    private string WhyLeft(int dungeon) =>
        SkipDungeons().TryGetValue(dungeon, out var why) ? $" ({why})"
        : _tableLost.Contains(dungeon) ? " (non géré par le bot)"
        : KeysFor(dungeon) == 0 && !OpensWithoutKey(dungeon) ? _tableNotSold.TryGetValue(dungeon, out var unsold) ? $" (clé pas achetée : {unsold})" : " (pas de clé ni trousseau)"
        : _tableSkipped.Contains(dungeon) ? " (refusé)" : string.Empty;

    /// <summary>The client's Tourment launch (TourmentLaunchRequestMessage): dungeon (var short), tier, push level (only at tier 5), mode.</summary>
    private static byte[] TourmentLaunch(int dungeon, int tourment, int mode, int push = 0)
    {
        var body = new List<byte>();
        VarShort(body, dungeon);
        body.Add((byte)tourment);
        VarShort(body, tourment == 5 ? push : 0);
        body.Add((byte)mode);
        return [.. body];

        static void VarShort(List<byte> to, int value)
        {
            var v = (uint)(ushort)value;
            do
            {
                var b = (byte)(v & 0x7F);
                v >>= 7;
                to.Add(v != 0 ? (byte)(b | 0x80) : b);
            }
            while (v != 0);
        }
    }
}
