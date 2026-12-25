using System.Collections.Concurrent;

namespace A2B.Relay;

/// <summary>
/// The harvest mode's round: the maps that have the chosen resources (data/alea-harvest.json), around the harvest zone, put in the order
/// that crosses the fewest maps (nearest first, then 2-opt), the maps not worth their detour left out. The bot goes round it again and again,
/// skipping a map whose resources it cut too recently to have grown back; the time they take to grow back is learned on the way. A route
/// the player drew on the resource map (/harvest) takes the planned one's place.
/// </summary>
internal sealed partial class FightBot
{
    // How far around the start the round looks for maps (in maps), how many it may hold.
    private const int TourRadius = 14;
    private const int TourMost = 40;

    // When each resource element was cut (by this character, or seen cut: someone else's), for every character of this relay.
    private static readonly ConcurrentDictionary<long, (DateTime At, bool Ours)> CutAt = new();

    private List<long> _tour = [];
    private int _tourAt = -1;
    private string _tourKey = string.Empty;
    private DateTime _tourUntil = DateTime.MinValue;
    private bool _tourCustom;

    /// <summary>The resource an element of this map gives, from the skills the server lists for it.</summary>
    private int ItemOfElement(long element) =>
        _elements.TryGetValue(element, out var e) && e.Enabled.Select(s => s.Skill).Concat(e.Disabled).Select(HarvestBook.Of).FirstOrDefault(h => h is not null) is { } h ? h.Item : 0;

    /// <summary>On arrival on a map: what has grown back and what is still cut, to learn the time it takes.</summary>
    private void NoteRegrowth()
    {
        var now = DateTime.UtcNow;
        foreach (var (element, (_, state)) in _stated)
        {
            var item = ItemOfElement(element);
            if (item == 0)
            {
                continue;
            }

            var known = CutAt.TryGetValue(element, out var cut);
            if (state == 0)
            {
                if (known)
                {
                    if (cut.Ours)
                    {
                        HarvestRegrow.Learn(item, (now - cut.At).TotalSeconds, false, true);
                    }

                    CutAt.TryRemove(element, out _);
                    HarvestRegrow.Forget(element);
                }
            }
            else if (!known)
            {
                // Cut by someone else, when is not known: about half the time to grow back ago.
                CutAt[element] = (now.AddSeconds(-HarvestRegrow.Of(item) / 2), false);
            }
            else
            {
                if (cut.Ours)
                {
                    HarvestRegrow.Learn(item, (now - cut.At).TotalSeconds, false, false);
                }

                HarvestRegrow.StillCut(element, item, cut.At, now);
            }
        }
    }

    /// <summary>An element of this map changed: cut (by anyone) or grown back (an exact time when we cut it).</summary>
    private void NoteElementState(long element, int state)
    {
        var item = ItemOfElement(element);
        if (state == 0)
        {
            HarvestRegrow.Forget(element);
            if (CutAt.TryRemove(element, out var cut) && cut.Ours && item != 0)
            {
                HarvestRegrow.Learn(item, (DateTime.UtcNow - cut.At).TotalSeconds, true, true);
                log($"HARVEST element {element} grew back in {(DateTime.UtcNow - cut.At).TotalSeconds:0} s ({HarvestBook.OfItem(item)?.Name}: now {HarvestRegrow.Of(item):0} s)");
            }
        }
        else if (state == 1)
        {
            CutAt.TryAdd(element, (DateTime.UtcNow, false));
        }
    }

    private void NoteCut(long element)
    {
        HarvestRegrow.Forget(element);
        CutAt[element] = (DateTime.UtcNow, true);
    }

    /// <summary>How many of the chosen resources of a map are ready now, by the map files and what was cut, and when the next one will be.</summary>
    private (double Ready, DateTime Next) ReadyOn(long map)
    {
        var now = DateTime.UtcNow;
        var ready = 0.0;
        var next = DateTime.MaxValue;
        foreach (var spot in HarvestBook.On(map))
        {
            if (spot.Items.Length == 0)
            {
                continue;
            }

            var share = (double)spot.Items.Count(WantedItem) / spot.Items.Length;
            if (share <= 0 || SpotRefused(map, spot.Element, now))
            {
                continue;
            }

            if (CutAt.TryGetValue(spot.Element, out var cut))
            {
                var back = HarvestRegrow.BackAt(spot.Element, spot.Items[0], cut.At);
                if (back > now)
                {
                    next = back < next ? back : next;
                    continue;
                }
            }

            ready += share;
            next = now;
        }

        return (ready, next);
    }

    /// <summary>What the round depends on: when it changes, the round is planned again.</summary>
    private string TourKey() =>
        string.Join(',', slot.Settings.HarvestRoute) + "|" + WantKey() + "|" + string.Join(',', HarvestJobs.OrderBy(j => j).Select(j => $"{j}:{JobLevel(j)}:{FarLimit(j)}")) + "|" + _harvestZone.Sub;

    /// <summary>The round under way, planned again when the jobs, their levels, the zone or the player's route change, and every 30 minutes.</summary>
    private List<long> Tour()
    {
        var custom = slot.Settings.HarvestRoute;
        if (custom.Count == 0)
        {
            // The zone is chosen first (and reached by TravelAsync): the round is planned around it.
            HarvestZones();
        }

        var key = TourKey();
        if (key == _tourKey && DateTime.UtcNow < _tourUntil)
        {
            return _tour;
        }

        if (custom.Count > 0)
        {
            _tour = custom.Where(m => m > 0).Distinct().ToList();
            _tourCustom = true;
            log($"HARVEST route drawn by the player: {_tour.Count} map(s)");
        }
        else
        {
            if (Travel.SubOf(maps, _mapId) != _harvestZone.Sub)
            {
                // Not in the zone yet: TravelAsync takes the character there first.
                return [];
            }

            _tour = PlanTour(_mapId);
            _tourCustom = false;
            log($"HARVEST round planned: {_tour.Count} map(s) with resources, {TourLength(_tour)} map(s) walked for a whole round");
        }

        _tourKey = key;

        // An empty round (nothing known around) is looked for again sooner.
        _tourUntil = DateTime.UtcNow.AddMinutes(_tour.Count > 0 ? 30 : 5);
        _tourAt = _tour.IndexOf(_mapId);
        slot.HarvestTour = [.. _tour];
        return _tour;
    }

    // The ways out of each map of the round's area, kept while the round is planned.
    private int TourLength(List<long> tour)
    {
        if (tour.Count < 2)
        {
            return 0;
        }

        var area = TourArea(tour[0], tour.ToHashSet());
        var total = 0;
        for (var i = 0; i < tour.Count; i++)
        {
            var d = Hops(area, tour[i]).GetValueOrDefault(tour[(i + 1) % tour.Count], -1);
            total += d < 0 ? 0 : d;
        }

        return total;
    }

    /// <summary>The maps around a start (any sub-area), each with its ways out, up to <see cref="TourRadius"/> maps away.</summary>
    private Dictionary<long, List<long>> TourArea(long start, HashSet<long>? mustReach = null, bool safely = false)
    {
        var area = new Dictionary<long, List<long>>();
        var hops = new Dictionary<long, int> { [start] = 0 };
        var queue = new Queue<long>([start]);
        var radius = TourRadius;
        while (queue.Count > 0 && area.Count < 1500)
        {
            var current = queue.Dequeue();
            var next = KeptNeighbours(current).Select(n => n.Map).Distinct().Where(m => !safely || !Risky(m)).ToList();
            area[current] = next;
            if (hops[current] >= radius * (mustReach is null ? 1 : 3))
            {
                continue;
            }

            foreach (var n in next)
            {
                if (hops.TryAdd(n, hops[current] + 1))
                {
                    queue.Enqueue(n);
                }
            }
        }

        return area;
    }

    /// <summary>The maps walked from a map to each map of the area.</summary>
    private static Dictionary<long, int> Hops(Dictionary<long, List<long>> area, long from)
    {
        var hops = new Dictionary<long, int> { [from] = 0 };
        var queue = new Queue<long>([from]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var n in area.GetValueOrDefault(current) ?? [])
            {
                if (hops.TryAdd(n, hops[current] + 1))
                {
                    queue.Enqueue(n);
                }
            }
        }

        return hops;
    }

    /// <summary>
    /// The round from a start: the maps around with the chosen resources (out of sub-areas much above the character's level), the richest
    /// first up to <see cref="TourMost"/>, in the order that walks the fewest maps; a map whose detour costs more than its resources is worth is
    /// left out.
    /// </summary>
    private List<long> PlanTour(long start)
    {
        // Round the sub-areas too high for the character, or across them when the round has nothing otherwise.
        var round = PlanTour(start, TourArea(start, safely: true));
        return round.Count > 0 ? round : PlanTour(start, TourArea(start));
    }

    private List<long> PlanTour(long start, Dictionary<long, List<long>> area)
    {
        var candidates = area.Keys.Select(m => (Map: m, Value: GatherableValue(m))).Where(c => c.Value >= 0.5 && !Risky(c.Map))
            .OrderByDescending(c => c.Value).Take(TourMost).ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        var value = candidates.ToDictionary(c => c.Map, c => c.Value);
        var dist = candidates.Select(c => c.Map).Append(start).Distinct().ToDictionary(m => m, m => Hops(area, m));
        int D(long a, long b) => dist[a].TryGetValue(b, out var d) ? d : 999;

        // Only the maps the start reaches and that lead back to it.
        var nodes = candidates.Select(c => c.Map).Where(m => D(start, m) < 999 && D(m, start) < 999).ToList();

        // Nearest first, from the start.
        var order = new List<long>();
        var left = nodes.ToHashSet();
        var at = start;
        while (left.Count > 0)
        {
            var next = left.MinBy(m => D(at, m));
            order.Add(next);
            left.Remove(next);
            at = next;
        }

        int Cost(List<long> o) => o.Count == 0 ? 0 : o.Select((m, i) => D(m, o[(i + 1) % o.Count])).Sum();

        // 2-opt on the closed round (the ways may differ each direction, so the whole length is measured each time).
        for (var pass = 0; pass < 8; pass++)
        {
            var better = false;
            var best = Cost(order);
            for (var i = 0; i < order.Count - 1; i++)
            {
                for (var j = i + 1; j < order.Count; j++)
                {
                    order.Reverse(i, j - i + 1);
                    var cost = Cost(order);
                    if (cost < best)
                    {
                        best = cost;
                        better = true;
                    }
                    else
                    {
                        order.Reverse(i, j - i + 1);
                    }
                }
            }

            if (!better)
            {
                break;
            }
        }

        // Maps whose detour is long for few resources are left out (the maps on the way are gathered all the same), one at a time, then by
        // groups: two poor maps side by side 12 maps away each looked near, thanks to the other.
        for (var group = 1; group <= 5 && group < order.Count - 1;)
        {
            var dropped = false;
            for (var i = 0; i < order.Count && !dropped; i++)
            {
                var run = Enumerable.Range(0, group).Select(k => order[(i + k) % order.Count]).ToList();
                var (prev, next) = (order[(i + order.Count - 1) % order.Count], order[(i + group) % order.Count]);
                var detour = D(prev, run[0]) + run.Zip(run.Skip(1), D).Sum() + D(run[^1], next) - D(prev, next);
                if (detour > 2 + (1.5 * run.Sum(m => value[m])))
                {
                    order.RemoveAll(run.Contains);
                    dropped = true;
                }
            }

            group = dropped ? 1 : group + 1;
        }

        // Starts with the map nearest to the character.
        var first = order.Count == 0 ? 0 : order.IndexOf(order.MinBy(m => D(start, m)));
        return [.. order.Skip(first), .. order.Take(first)];
    }

    // The map the bot heads for: kept until it is reached (or no longer worth it), so that crossing other maps of the round never turns it
    // back (seen: 63963905 and 63963906 sent it to each other forever, each the "next" of the other).
    private long _tourTarget;

    // Maps of the round that could not be reached from where the bot was: left aside for a while instead of tried again at each map.
    private readonly Dictionary<long, DateTime> _tourSkip = [];

    // Each map's ways out, kept 10 minutes (reading a map's edges is slow, and the round's choice looks at hundreds of maps at each step).
    private readonly Dictionary<long, (long Map, string Side)[]> _waysKept = [];
    private DateTime _waysKeptUntil = DateTime.MinValue;

    // Beyond this many maps on foot to the next map of the round, a zaap near it is worth the trip through the haven bag.
    private const int HarvestZaapFrom = 8;

    private IEnumerable<(long Map, string Side)> KeptNeighbours(long map)
    {
        if (DateTime.UtcNow > _waysKeptUntil)
        {
            _waysKept.Clear();
            _waysKeptUntil = DateTime.UtcNow.AddMinutes(10);
        }

        if (!_waysKept.TryGetValue(map, out var ways))
        {
            _waysKept[map] = ways = [.. AllNeighbours(map)];
        }

        var now = DateTime.UtcNow;
        return ways.Where(w => !(_closedLinks.TryGetValue((map, w.Map), out var until) && until > now));
    }

    /// <summary>The parts of a map where something of the chosen resources is ready, or null when nothing is known of it (any part then).</summary>
    private HashSet<int>? ReadyParts(long map, Dictionary<Place, int> walk)
    {
        var spots = ReadySpots(map).ToList();
        return spots.Count == 0 ? null : spots.SelectMany(s => GatheredFrom(map, s.Cell, HarvestBook.OfItem(s.Items[0])?.Job ?? 0, walk)).ToHashSet();
    }

    /// <summary>The resources of a map to gather that should be ready now.</summary>
    private IEnumerable<HarvestBook.Spot> ReadySpots(long map)
    {
        var now = DateTime.UtcNow;
        return HarvestBook.On(map).Where(s => s.Items.Any(WantedItem) && !SpotRefused(map, s.Element, now)
            && !(CutAt.TryGetValue(s.Element, out var cut) && HarvestRegrow.BackAt(s.Element, s.Items[0], cut.At) > now));
    }

    /// <summary>The nearest place of a map to gather from, with the maps to walk to it (int.MaxValue: none can be reached on foot).</summary>
    private (Place Place, int Hops) NearestPart(long map, Dictionary<Place, int> hops)
    {
        var parts = ReadyParts(map, hops);
        var best = (Place: new Place(map, 0), Hops: int.MaxValue);
        for (var part = 0; part <= (PartsOf(map)?.Max() ?? 0); part++)
        {
            var place = new Place(map, part);
            if ((part == 0 || parts is null || parts.Contains(part)) && hops.TryGetValue(place, out var h) && h < best.Hops)
            {
                best = (place, h);
            }
        }

        return best;
    }

    /// <summary>
    /// Leaves aside for a while the resources of a map that can be walked to but that nothing there is gathered from (fish too far from every
    /// shore). Returns whether the map has nothing else ready.
    /// </summary>
    private bool OutOfHand(long map, Dictionary<Place, int> walk)
    {
        if (_tourCustom && !HarvestBook.On(map).Any() || !Enumerable.Range(0, (PartsOf(map)?.Max() ?? 0) + 1).Any(p => walk.ContainsKey(new Place(map, p))))
        {
            return false;
        }

        foreach (var spot in ReadySpots(map).Where(s => !GatheredFrom(map, s.Cell, HarvestBook.OfItem(s.Items[0])?.Job ?? 0, walk).Any()).ToList())
        {
            _spotRefused[(map, spot.Element)] = DateTime.UtcNow.AddMinutes(30);
        }

        return !TourReady(map);
    }

    private bool TourReady(long map) => ReadyOn(map).Ready >= 0.5 || (_tourCustom && !HarvestBook.On(map).Any());

    /// <summary>
    /// The next map of the round to go to, with the maps to walk (int.MaxValue: not reachable on foot from here). The target kept while it
    /// is ready; else the ready map the cheapest to reach, the round's order counting a little (so the round is gone through in its order
    /// when the walks are alike). When none is ready: the one ready the soonest, or a wait when that is far off.
    /// </summary>
    private (long Map, int Hops, TimeSpan Wait) NextOnTour(List<long> tour, Dictionary<Place, int> walk)
    {
        // The target reached (or none, on a map of the round): the round goes on from here.
        if (_tourTarget == _mapId || (_tourTarget == 0 && tour.Contains(_mapId)))
        {
            _tourAt = tour.IndexOf(_mapId);
            _tourTarget = 0;
        }

        var now = DateTime.UtcNow;
        int HopsTo(long map) => NearestPart(map, walk).Hops;
        if (_tourTarget != 0 && tour.Contains(_tourTarget) && _tourSkip.GetValueOrDefault(_tourTarget) <= now && TourReady(_tourTarget))
        {
            return (_tourTarget, HopsTo(_tourTarget), TimeSpan.Zero);
        }

        var start = _tourAt < 0 ? 0 : _tourAt + 1;
        var best = (Map: 0L, Hops: int.MaxValue, Score: double.MaxValue);
        var soonest = (Map: 0L, At: DateTime.MaxValue);
        for (var k = 0; k < tour.Count; k++)
        {
            var map = tour[(start + k) % tour.Count];
            if (_tourSkip.GetValueOrDefault(map) > now)
            {
                continue;
            }

            if (TourReady(map) && OutOfHand(map, walk))
            {
                continue;
            }

            // This map itself only for its other side, when a way round leads there.
            var hops = HopsTo(map);
            if (map == _mapId && (hops is 0 or int.MaxValue))
            {
                continue;
            }

            if (TourReady(map))
            {
                // A map not reachable on foot comes after every one that is (it takes a zaap or a dungeon entrance).
                var score = (hops == int.MaxValue ? 10_000 : hops) + (0.25 * k);
                if (score < best.Score)
                {
                    best = (map, hops, score);
                }

                continue;
            }

            var next = ReadyOn(map).Next;
            if (next < soonest.At)
            {
                soonest = (map, next);
            }
        }

        if (best.Map != 0)
        {
            return (best.Map, best.Hops, TimeSpan.Zero);
        }

        if (soonest.Map == 0)
        {
            return (0, 0, TimeSpan.FromSeconds(30));
        }

        var wait = soonest.At - now;
        return wait < TimeSpan.FromSeconds(20) ? (soonest.Map, HopsTo(soonest.Map), TimeSpan.Zero) : (0, 0, wait);
    }

    /// <summary>
    /// One step of the round: towards its next ready map, or a wait for the resources to grow back. A map out of reach is set aside at once
    /// and the next one tried, without waiting. Returns false when there is no round.
    /// </summary>
    private async Task<bool> TourStepAsync()
    {
        var tour = Tour();
        if (tour.Count == 0)
        {
            if (slot.Settings.HarvestRoute.Count == 0 && _harvestZone.Sub > 0 && Travel.SubOf(maps, _mapId) == _harvestZone.Sub && _zoneSkip.GetValueOrDefault(_harvestZone.Sub) <= DateTime.UtcNow)
            {
                // In the zone and nothing there can be gathered (fish too far from every shore): another one is looked for.
                log($"HARVEST nothing to gather from anywhere in {slot.HarvestZone}: this zone is set aside for 30 minutes");
                _zoneSkip[_harvestZone.Sub] = DateTime.UtcNow.AddMinutes(30);
                _harvestZone = (-1, DateTime.MinValue);
                if (HarvestZones().Length > 0)
                {
                    _lastSent = DateTime.UtcNow.AddSeconds(-20);
                    return true;
                }
            }

            return false;
        }

        var walk = WalkFrom(90);
        for (var attempt = 0; attempt < 6; attempt++)
        {
            var (target, hops, wait) = NextOnTour(tour, walk.Hops);
            if (target == 0)
            {
                if (LeaveForAnotherZone(tour, walk.Hops, wait))
                {
                    return true;
                }

                var seconds = Math.Clamp(wait.TotalSeconds, 5, 30);
                if (tour.All(m => m == _mapId || _tourSkip.GetValueOrDefault(m) > DateTime.UtcNow))
                {
                    Tell("Aucun chemin", "Aucune map de la tournée n'est accessible d'ici : nouvel essai dans quelques minutes. Déplace le personnage si ça dure.");
                }
                else
                {
                    Tell("Attend la repousse", $"Tout est coupé sur la tournée ({tour.Count} maps) : prochaine ressource dans {wait.TotalSeconds:0} s");
                }

                slot.HarvestTarget = 0;
                await Task.Delay(TimeSpan.FromSeconds(seconds), _token);
                _lastSent = DateTime.UtcNow.AddSeconds(-20);
                return true;
            }

            if (target != _tourTarget)
            {
                log($"HARVEST next map of the round: {BotHub.MapName(target)} ({target}), {(hops == int.MaxValue ? "not reachable on foot" : $"{hops} map(s) away")}");
            }

            _tourTarget = target;
            slot.HarvestTarget = target;
            bool Goal(long map) => map == target;

            // Far: a dungeon entrance or a zaap near the map, when quicker than the walk.
            if (hops > HarvestZaapFrom && await FastTravelAsync([target], Goal, hops))
            {
                return true;
            }

            if (hops == int.MaxValue || !walk.First.TryGetValue(NearestPart(target, walk.Hops).Place, out var step))
            {
                // Out of reach from here: set aside for 30 minutes, and on to the next one at once.
                log($"HARVEST map {target} of the round out of reach from {_mapId} (part {Here().Part}): no way round leads to its resources, set aside for 30 minutes");
                _tourSkip[target] = DateTime.UtcNow.AddMinutes(30);
                _tourTarget = 0;
                continue;
            }

            Tell("Tournée de récolte", $"Map {tour.IndexOf(target) + 1}/{tour.Count} ({BotHub.MapName(target)}) : encore {hops} map(s)");
            var here = _mapId;
            if (!await ChangeMapAsync(step.Map, step.Side, [.. _groups.Keys], step.Part) && !_inFight && _mapId == here)
            {
                // That way is closed for now (ChangeMapAsync set it aside): the next look takes another.
                _lastSent = DateTime.UtcNow.AddSeconds(-20);
                await Task.Delay(800, _token);
            }

            return true;
        }

        _lastSent = DateTime.UtcNow.AddSeconds(-20);
        return true;
    }
}
