using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The fastest way to a goal far away: on foot, through a dungeon entrance near it (the dungeons' window takes the character there), or
/// through a zaap near it (the haven bag's zaap). Each is given a time (about 6 s a map, the trip itself on top) and the quickest is taken.
/// The zaaps each character knows are kept (data/known-zaaps.&lt;name&gt;.json, from the zaap's list each time it opens, by the bot or the
/// player), so a trip is planned without opening the bag first.
/// </summary>
internal sealed partial class FightBot
{
    // Below this many maps on foot, walking is always the quickest.
    private const int FastFrom = 8;

    // The time of the trip itself, besides the walk: the dungeons' window, the haven bag and its zaap.
    private const double EntranceSeconds = 8;
    private const double ZaapSeconds = 18;

    // A zaap the character may not know yet costs more (the bag may be opened for nothing).
    private const double ZaapUnsureSeconds = 12;

    private HashSet<long>? _knownZaaps;
    private (long Goal, DateTime Until) _fastChecked = (0, DateTime.MinValue);

    private HashSet<long>? KnownZaaps()
    {
        if (_knownZaaps is null)
        {
            try
            {
                var path = SidePath("known-zaaps.json");
                if (File.Exists(path))
                {
                    _knownZaaps = [.. JsonSerializer.Deserialize<long[]>(File.ReadAllText(path)) ?? []];
                }
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
            }
        }

        return _knownZaaps;
    }

    /// <summary>Keeps the zaaps a zaap's list offers (the ones this character knows).</summary>
    private void RememberZaaps(IEnumerable<long> zaaps)
    {
        if (Zia)
        {
            // Named by the server: believed even when the client's table does not have them.
            var told = zaaps.Where(z => maps.Info(z) is not null).ToHashSet();
            Travel.AddZaaps(told);
            zaaps = told;
        }

        var seen = zaaps.Where(Travel.IsZaap).ToHashSet();
        if (seen.Count == 0 || (KnownZaaps() is { } known && known.SetEquals(seen)))
        {
            return;
        }

        _knownZaaps = seen;
        log($"TRAVEL this character knows {seen.Count} zaap(s)");
        try
        {
            File.WriteAllText(SidePath("known-zaaps.json"), JsonSerializer.Serialize(seen.Order()));
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The maps walked from each map around to the goal (the ways are taken as going both ways: nearly all do).</summary>
    private Dictionary<long, int> HopsToGoal(IReadOnlyCollection<long> goals, int limit)
    {
        var hops = goals.Distinct().ToDictionary(g => g, _ => 0);
        var queue = new Queue<long>(hops.Keys);
        while (queue.Count > 0 && hops.Count < 8000)
        {
            var current = queue.Dequeue();
            if (hops[current] >= limit)
            {
                continue;
            }

            foreach (var (next, _) in KeptNeighbours(current))
            {
                if (hops.TryAdd(next, hops[current] + 1))
                {
                    queue.Enqueue(next);
                }
            }
        }

        return hops;
    }

    /// <summary>
    /// Takes the quickest way to the goal when it is not on foot: a dungeon entrance or a zaap near it. Returns whether the character was
    /// taken somewhere. Looked at again for the same goal only after 3 minutes (walking was the quickest, or the trip failed).
    /// </summary>
    private async Task<bool> FastTravelAsync(IReadOnlyCollection<long> goals, Func<long, bool> goal, int walkHops)
    {
        // Zia: the haven bag cannot be opened by A2B there (not among the messages it may send), so always on foot.
        if (Zia || walkHops <= FastFrom || goals.Count == 0)
        {
            return false;
        }

        var key = goals.Min() ^ goals.Count;
        if (_fastChecked.Goal == key && DateTime.UtcNow < _fastChecked.Until)
        {
            return false;
        }

        _fastChecked = (key, DateTime.UtcNow.AddMinutes(3));
        var walk = walkHops == int.MaxValue ? double.MaxValue : walkHops * SecondsPerMap;
        var near = HopsToGoal(goals, Math.Min(walkHops == int.MaxValue ? 40 : walkHops - 3, 40));
        int HopsFrom(long map) => near.TryGetValue(map, out var h) ? h : int.MaxValue;

        var options = new List<(string Kind, int Dungeon, long Map, int Hops, double Seconds)>();
        // The dungeons' window is Alea's own: on Zia only the haven bag's zaap.
        foreach (var (dungeon, map) in Zia ? [] : Travel.Entrances())
        {
            if (!_entranceRefused.Contains(dungeon) && map != _mapId && HopsFrom(map) is var h && h != int.MaxValue)
            {
                options.Add(("entrance", dungeon, map, h, EntranceSeconds + (h * SecondsPerMap)));
            }
        }

        if (!ZaapPaused)
        {
            var known = KnownZaaps();
            foreach (var (map, _) in near.Where(n => Travel.IsZaap(n.Key) && n.Key != _mapId))
            {
                if (known is null || known.Contains(map))
                {
                    options.Add(("zaap", 0, map, near[map], ZaapSeconds + (known is null ? ZaapUnsureSeconds : 0) + (near[map] * SecondsPerMap)));
                }
            }
        }

        var worth = options.Where(o => o.Seconds + 10 < walk).OrderBy(o => o.Seconds).Take(3).ToList();
        if (worth.Count == 0)
        {
            log($"TRAVEL {(walk == double.MaxValue ? "no way on foot and" : $"{walkHops} map(s) on foot:")} no quicker way by a dungeon entrance or a zaap");
            return false;
        }

        log($"TRAVEL quickest: {string.Join(", ", worth.Select(o => $"{o.Kind} {BotHub.MapName(o.Map)} then {o.Hops} map(s) (~{o.Seconds:0} s)"))}; on foot {(walk == double.MaxValue ? "no way" : $"~{walk:0} s")}");
        foreach (var option in worth)
        {
            var moved = option.Kind == "entrance"
                ? await EntranceToAsync(option.Dungeon, option.Map, option.Hops)
                : await ZaapAsync(goal, walkHops, HopsFrom, option.Map);
            if (moved)
            {
                return true;
            }
        }

        return false;
    }
}
