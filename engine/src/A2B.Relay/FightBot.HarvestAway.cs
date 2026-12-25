namespace A2B.Relay;

/// <summary>
/// The harvest mode beyond its zone: going to gather in another one rather than wait for everything to grow back, and walking round the
/// sub-areas much above the character's level. After D3B's harvest (AerafalDev, MIT licence): its ideas, none of its code.
/// </summary>
internal sealed partial class FightBot
{
    // What staying and leaving are compared over, and the time a resource and a map take, in seconds.
    private const double LookAhead = 300;
    private const double SecondsPerCut = 4.5;

    private readonly Dictionary<int, DateTime> _zoneLeft = [];
    private DateTime _awayLook = DateTime.MinValue;

    /// <summary>Whether a sub-area is too much above the character: never harvested in, and walked round when there is another way.</summary>
    private bool Risky(long map) => _level > 0 && Travel.LevelOfSub(Travel.SubOf(maps, map)) > _level + 30;

    /// <summary>Whether the walks go round the risky maps: the harvest mode's only.</summary>
    private bool WalksSafely => _mode == "harvest" && _level > 0;

    /// <summary>
    /// What gathering these maps gives from <paramref name="arrival"/> seconds from now to the end of the look ahead: the resources ready by
    /// then, the higher ones worth more, as many as that time allows.
    /// </summary>
    private double GivenBy(IEnumerable<long> around, double arrival, double readyBy)
    {
        var now = DateTime.UtcNow;
        var by = now.AddSeconds(readyBy);
        var (worth, seconds) = (0.0, 0.0);
        foreach (var map in around)
        {
            var count = 0;
            foreach (var spot in HarvestBook.On(map))
            {
                if (!spot.Items.Any(WantedItem) || SpotRefused(map, spot.Element, now) || (CutAt.TryGetValue(spot.Element, out var cut) && HarvestRegrow.BackAt(spot.Element, spot.Items[0], cut.At) > by))
                {
                    continue;
                }

                count++;
                worth += HarvestBook.OfItem(spot.Items[0])!.Level + 10.0;
            }

            seconds += count == 0 ? 0 : SecondsPerMap + (count * SecondsPerCut);
        }

        return seconds == 0 || arrival >= LookAhead ? 0 : worth * Math.Min(1, (LookAhead - arrival) / seconds);
    }

    /// <summary>
    /// The seconds to a zone, on foot or by a dungeon entrance or a known zaap near it, and the maps of it one can walk to from there (a
    /// mine behind a door is not one).
    /// </summary>
    private (double Seconds, List<long> Maps) TripTo(HarvestBook.SubArea zone, Dictionary<long, int> walk)
    {
        var onFoot = zone.Maps.Where(walk.ContainsKey).ToList();
        var best = (Seconds: onFoot.Count == 0 ? double.MaxValue : onFoot.Min(m => walk[m]) * SecondsPerMap, Maps: onFoot);
        if (best.Seconds <= FastFrom * SecondsPerMap)
        {
            return best;
        }

        var landing = 0L;
        var seconds = best.Seconds;
        void Try(long map, double time)
        {
            if (time < seconds)
            {
                (seconds, landing) = (time, map);
            }
        }

        var near = HopsToGoal(zone.Maps, 12);
        foreach (var (dungeon, map) in Travel.Entrances())
        {
            if (!_entranceRefused.Contains(dungeon) && near.TryGetValue(map, out var h))
            {
                Try(map, EntranceSeconds + (h * SecondsPerMap));
            }
        }

        if (!ZaapPaused)
        {
            var known = KnownZaaps();
            foreach (var (map, h) in near.Where(n => Travel.IsZaap(n.Key) && (known is null || known.Contains(n.Key))))
            {
                Try(map, ZaapSeconds + (known is null ? ZaapUnsureSeconds : 0) + (h * SecondsPerMap));
            }
        }

        if (landing == 0)
        {
            return best;
        }

        var around = TourArea(landing, safely: true);
        return (seconds, zone.Maps.Where(around.ContainsKey).ToList());
    }

    /// <summary>
    /// Everything of the round is cut: chooses another zone when going there gives clearly more in the next five minutes than waiting here.
    /// The trip counts, so the nearest of two alike is taken; a zone left less than ten minutes ago counts for half. A route the player drew
    /// is never left. Returns whether the bot goes.
    /// </summary>
    private bool LeaveForAnotherZone(List<long> tour, Dictionary<Place, int> walk, TimeSpan wait)
    {
        var now = DateTime.UtcNow;
        if (_tourCustom || now < _awayLook || _harvestZone.Sub <= 0)
        {
            return false;
        }

        _awayLook = now.AddSeconds(15);
        var stay = GivenBy(tour.Where(m => _tourSkip.GetValueOrDefault(m) <= now), Math.Min(wait.TotalSeconds, LookAhead), LookAhead);
        var hops = walk.GroupBy(w => w.Key.Map).ToDictionary(g => g.Key, g => g.Min(w => w.Value));
        var here = Travel.PlaceOf(_mapId);
        var ready = new List<(int Sub, double Worth)>();
        foreach (var (sub, zone) in HarvestBook.Subs)
        {
            if (sub == _harvestZone.Sub || zone.Maps.Length == 0 || _zoneSkip.GetValueOrDefault(sub) > now || (_level > 0 && zone.Level > _level + 30))
            {
                continue;
            }

            // A first look with the distance on the world's map, at best half a minute through a zaap.
            var far = here is not { } h ? 0 : zone.Maps.Select(Travel.PlaceOf).OfType<Travel.Place>().Select(p => p.World == h.World ? Math.Abs(p.X - h.X) + Math.Abs(p.Y - h.Y) : 60).DefaultIfEmpty(60).Min();
            var trip = Math.Min(far * SecondsPerMap, ZaapSeconds + (2 * SecondsPerMap));
            if (GivenBy(zone.Maps, trip, trip) is > 0 and var worth)
            {
                ready.Add((sub, worth));
            }
        }

        var best = (Sub: 0, Worth: 0.0, Trip: 0.0);
        foreach (var (sub, _) in ready.OrderByDescending(r => r.Worth).Take(8))
        {
            var (trip, reached) = TripTo(HarvestBook.Subs[sub], hops);
            var worth = trip == double.MaxValue ? 0 : GivenBy(reached, trip, trip) * (_zoneLeft.TryGetValue(sub, out var left) && (now - left).TotalMinutes < 10 ? 0.5 : 1);
            if (worth > best.Worth)
            {
                best = (sub, worth, trip);
            }
        }

        if (best.Sub == 0 || best.Worth < (stay * 1.25) + 20)
        {
            return false;
        }

        log($"HARVEST everything is cut in {slot.HarvestZone} (next in {wait.TotalSeconds:0} s, {stay:0} to gather in 5 min): off to {HarvestBook.Subs[best.Sub].Name}, {best.Trip:0} s away ({best.Worth:0})");
        Tell("Change de zone", $"Tout est coupé ici : va récolter à {HarvestBook.Subs[best.Sub].Name}, à environ {best.Trip:0} s, et reviendra plus tard.");
        _zoneLeft[_harvestZone.Sub] = now;
        _harvestZone = (best.Sub, now.AddMinutes(15));
        _tourTarget = 0;
        slot.HarvestTarget = 0;
        _lastSent = now.AddSeconds(-20);
        return true;
    }

    /// <summary>
    /// As <see cref="WalkFrom"/>, going round the risky maps: the ways that enter the fewest of them, and the shortest among those. None is
    /// closed, so a way through one is taken when there is no other.
    /// </summary>
    private (Dictionary<Place, int> Hops, Dictionary<Place, PartStep> First) WalkSafelyFrom(int limit, int most, Func<long, bool>? until)
    {
        var start = Here();
        var hops = new Dictionary<Place, int>();
        var first = new Dictionary<Place, PartStep>();
        var cost = new Dictionary<Place, int> { [start] = 0 };
        var queue = new PriorityQueue<(Place Place, int Hops, PartStep First), int>();
        queue.Enqueue((start, 0, default), 0);
        while (queue.TryDequeue(out var current, out var paid) && hops.Count < most)
        {
            if (!hops.TryAdd(current.Place, current.Hops))
            {
                continue;
            }

            if (current.Place != start)
            {
                first[current.Place] = current.First;
                if (until?.Invoke(current.Place.Map) == true)
                {
                    break;
                }
            }

            if (current.Hops >= limit)
            {
                continue;
            }

            foreach (var step in StepsFrom(current.Place, KeptNeighbours))
            {
                var place = new Place(step.Map, step.Part);
                var price = paid + 1 + (Risky(step.Map) ? 10_000 : 0);
                if (!hops.ContainsKey(place) && (!cost.TryGetValue(place, out var known) || price < known))
                {
                    cost[place] = price;
                    queue.Enqueue((place, current.Hops + 1, current.Place == start ? step : current.First), price);
                }
            }
        }

        return (hops, first);
    }
}
