using System.Collections.Concurrent;
using System.Text.Json;

namespace A2B.Relay;

/// <summary>
/// The "harvest" mode: on each map of the zone, the resources of the jobs the player chose, at the character's level in them, are gathered
/// the nearest first, as the client does it (a walk to the closest cell, then the element's skill); then on to the map of the zone where the
/// most of them are expected. The monsters are left alone.
/// </summary>
internal sealed partial class FightBot
{
    // Where each element of the map stands and its state (0: ready, 1: harvested, 2: being harvested).
    private readonly Dictionary<long, (int Cell, int State)> _stated = [];

    // Each element of the map with the skills it offers now (enabled) and later (disabled).
    private readonly Dictionary<long, (List<(long Skill, long Instance)> Enabled, List<long> Disabled)> _elements = [];

    // The level of each job, as the server says it.
    private readonly Dictionary<int, int> _jobLevels = [];

    // Elements the server refused or that could not be reached: left alone until then.
    private readonly Dictionary<long, DateTime> _harvestRefused = [];

    // How many resources of the chosen jobs each map has (ready or not), for the choice of the next map; for every character of this relay.
    private static readonly ConcurrentDictionary<long, int> ResourcesOn = new();

    // Spots of the map files where the server shows nothing, or too far from where one can stand: left alone until then. By map too, as a
    // resource may be drawn on two maps.
    private readonly Dictionary<(long Map, long Element), DateTime> _spotRefused = [];

    private bool SpotRefused(long map, long element, DateTime now) =>
        _harvestRefused.GetValueOrDefault(element) > now || _spotRefused.GetValueOrDefault((map, element)) > now;

    // Sub-areas no way leads to from where the character is: not chosen again until then.
    private readonly Dictionary<int, DateTime> _zoneSkip = [];

    private int _harvested;

    private IReadOnlyCollection<int> HarvestJobs => slot.Settings.HarvestJobs;

    /// <summary>When set, only this resource is gathered (overrides the jobs); 0 means every resource of the chosen jobs.</summary>
    private int HarvestItem => slot.Settings.HarvestItem;

    /// <summary>The resources chosen one by one (with the older single choice); empty: every resource of the chosen jobs.</summary>
    private List<int> ChosenItems => slot.Settings.HarvestItem != 0 && !slot.Settings.HarvestItems.Contains(slot.Settings.HarvestItem)
        ? [.. slot.Settings.HarvestItems, slot.Settings.HarvestItem]
        : slot.Settings.HarvestItems;

    /// <summary>What is gathered, for knowing when the zone and the round are to be planned again.</summary>
    private string WantKey() => string.Join(',', ChosenItems.Order()) + "|" + string.Join(',', HarvestJobs.Order());

    private int JobLevel(int job) => _jobLevels.GetValueOrDefault(job, 1);

    /// <summary>Whether a skill gathers for one of the chosen jobs at the character's level.</summary>
    private bool Wanted(long skill) => HarvestBook.Of(skill) is { } h && WantedItem(h.Item);

    private void TrackHarvest(string name, IReadOnlyDictionary<string, object?> fields)
    {
        switch (name)
        {
            case "MapComplementaryInformationsDataMessage":
                _stated.Clear();
                _elements.Clear();
                if (fields.GetValueOrDefault("statedElements") is List<object?> stated)
                {
                    foreach (var element in stated.OfType<IReadOnlyDictionary<string, object?>>())
                    {
                        Stated(element);
                    }
                }

                if (fields.GetValueOrDefault("interactiveElements") is List<object?> elements)
                {
                    foreach (var element in elements.OfType<IReadOnlyDictionary<string, object?>>())
                    {
                        Element(element);
                    }
                }

                NoteRegrowth();

                // What each resource of the map really is, kept for every character (the map files only give its look).
                var added = HarvestBook.Learn(_elements.SelectMany(e => e.Value.Enabled.Select(s => s.Skill).Concat(e.Value.Disabled)
                    .Select(HarvestBook.Of).OfType<HarvestBook.Harvest>().Take(1).Select(h => (e.Key, h.Item))));
                if (added > 0)
                {
                    log($"HARVEST {added} resource(s) of this map noted");
                }

                if (fields.GetValueOrDefault("mapId") is { } map && _mode == "harvest")
                {
                    ResourcesOn[ToLong(map)] = _elements.Values.Count(e => e.Enabled.Any(s => Wanted(s.Skill)) || e.Disabled.Any(Wanted));
                }

                break;
            case "StatedElementUpdatedMessage" when fields["statedElement"] is IReadOnlyDictionary<string, object?> element:
                Stated(element);
                if (element.GetValueOrDefault("onCurrentMap") is not false)
                {
                    NoteElementState(ToLong(element["elementId"]), (int)ToLong(element["elementState"]));
                }

                break;
            case "InteractiveElementUpdatedMessage" when fields["interactiveElement"] is IReadOnlyDictionary<string, object?> element:
                Element(element);
                break;
            case "JobExperienceMultiUpdateMessage" when fields["experiencesUpdate"] is List<object?> jobs:
                foreach (var job in jobs.OfType<IReadOnlyDictionary<string, object?>>())
                {
                    _jobLevels[(int)ToLong(job["jobId"])] = (int)ToLong(job["jobLevel"]);
                }

                PublishJobs();
                break;
            case "KnownZaapListMessage" when fields.GetValueOrDefault("destinations") is List<object?> maps:
                // Zia says at the connection which zaaps the character has found.
                // None found yet: no zaap trip is tried (the bag would be opened for nothing).
                if (maps.Count == 0)
                {
                    _knownZaaps = [];
                }

                RememberZaaps(maps.Select(ToLong));
                break;
            case "ZaapDestinationsMessage" when fields.GetValueOrDefault("destinations") is List<object?> zaaps:
                // The zaaps this character knows, each time a zaap's list opens (the bot's or the player's).
                RememberZaaps(zaaps.OfType<IReadOnlyDictionary<string, object?>>().Select(d => ToLong(d["mapId"])));
                break;
            case "TeleportDestinationsMessage" when Zia && ToLong(fields.GetValueOrDefault("type") ?? 0L) == 0 && fields.GetValueOrDefault("destinations") is List<object?> others:
                // Zia's zaap (type 0; 1 is the zaapi of a town): what it offers is known, and so is the zaap it was opened from.
                RememberZaaps(others.OfType<IReadOnlyDictionary<string, object?>>().Select(d => ToLong(d["mapId"]))
                    .Concat(KnownZaaps() ?? []).Concat(_interactives.Any(i => i.Skill == ZaapSkill) ? [_mapId] : []).ToList());
                break;
            case "JobExperienceUpdateMessage" when fields["experiencesUpdate"] is IReadOnlyDictionary<string, object?> job:
                _jobLevels[(int)ToLong(job["jobId"])] = (int)ToLong(job["jobLevel"]);
                PublishJobs();
                break;
        }
    }

    private void Stated(IReadOnlyDictionary<string, object?> element)
    {
        if (element.GetValueOrDefault("onCurrentMap") is false)
        {
            return;
        }

        _stated[ToLong(element["elementId"])] = ((int)ToLong(element["elementCellId"]), (int)ToLong(element["elementState"]));
    }

    private void Element(IReadOnlyDictionary<string, object?> element)
    {
        if (element.GetValueOrDefault("onCurrentMap") is false)
        {
            return;
        }

        var enabled = (element.GetValueOrDefault("enabledSkills") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>()
            .Select(s => (ToLong(s["skillId"]), ToLong(s.GetValueOrDefault("skillInstanceUid") ?? 0L))).ToList();
        var disabled = (element.GetValueOrDefault("disabledSkills") as List<object?> ?? []).OfType<IReadOnlyDictionary<string, object?>>()
            .Select(s => ToLong(s["skillId"])).ToList();
        _elements[ToLong(element["elementId"])] = (enabled, disabled);
    }

    /// <summary>The job levels, for the window: "Paysan 12 · Pêcheur 3".</summary>
    private void PublishJobs()
    {
        slot.JobLevels = new Dictionary<int, int>(_jobLevels);
        slot.Jobs = string.Join(" · ", _jobLevels.Where(j => HarvestBook.Jobs.ContainsKey(j.Key)).OrderBy(j => j.Key).Select(j => $"{HarvestBook.JobName(j.Key)} {j.Value}"));
    }

    /// <summary>The resources the character can gather on this map now, with their cell.</summary>
    private List<(long Element, long Skill, long Instance, int Cell)> Harvestable()
    {
        var now = DateTime.UtcNow;
        var list = new List<(long, long, long, int)>();
        foreach (var (element, (enabled, _)) in _elements)
        {
            // Only a ready one (state 0): one just cut keeps its skill listed a moment, and a second try is refused.
            if (!_stated.TryGetValue(element, out var where) || where.State != 0 || _harvestRefused.GetValueOrDefault(element) > now)
            {
                continue;
            }

            foreach (var (skill, instance) in enabled.Where(s => Wanted(s.Skill)))
            {
                list.Add((element, skill, instance, where.Cell));
                break;
            }
        }

        return list;
    }

    /// <summary>Gathers what can be gathered on this map, then goes on to the next one of the zone.</summary>
    private async Task HarvestAsync()
    {
        var map = _mapId;
        if (HarvestJobs.Count == 0 && ChosenItems.Count == 0)
        {
            slot.SetPaused(true, "Mode Récolte : choisis au moins un métier ou une ressource.");
            return;
        }

        // Out of the zone chosen for the jobs: on the way there, nothing is gathered. A round under way (or the player's route) leads instead.
        var onTour = slot.Settings.HarvestRoute.Count > 0 || (_tour.Count > 0 && _tourKey == TourKey());
        if (!onTour && await TravelAsync())
        {
            return;
        }

        // What the map files put here and the server does not show: not waited for, nor come back for.
        foreach (var spot in HarvestBook.On(map).Where(s => !_elements.ContainsKey(s.Element) && s.Items.Any(WantedItem)))
        {
            _spotRefused[(map, spot.Element)] = DateTime.UtcNow.AddMinutes(30);
        }

        Dictionary<Place, int>? round = null;
        while (!_inFight && _mapId == map && !Paused && _mode == "harvest" && _myCell >= 0)
        {
            if (_podsMax > 0 && _pods >= _podsMax)
            {
                slot.SetPaused(true, "Sac plein : la récolte s'arrête (règle la banque automatique pour qu'il vide le sac).");
                return;
            }

            var targets = Harvestable();
            if (targets.Count == 0)
            {
                break;
            }

            // As the client does it: from a cell beside the resource, or from the nearest shore for a fish out in the water. One that is
            // nearer from the other side of the map is left for when the round comes by that side.
            var (reach, previous) = Pathfinder.Reach(RoamCosts(), _myCell, ClientPath.StepRule(maps.Info(map)));
            bool RoundTo(int part) => (round ??= WalkFrom(30).Hops).ContainsKey(new Place(map, part));
            var stands = targets.Select(t => (Target: t, Stand: StandFor(t.Cell, HarvestBook.Of(t.Skill)!.Job, reach, previous, RoundTo))).ToList();
            var choices = stands.Where(s => s.Stand.Path is not null).OrderBy(s => s.Stand.Path!.Count).ToList();
            if (choices.Count == 0)
            {
                var across = stands.Count(s => s.Stand.Across);
                foreach (var t in stands.Where(s => !s.Stand.Across).Select(s => s.Target))
                {
                    // Nowhere to gather it from: the round leaves it aside for a while.
                    _harvestRefused[t.Element] = DateTime.UtcNow.AddMinutes(30);
                }

                log($"HARVEST map {map}: {targets.Count - across} resource(s) out of reach from cell {_myCell} (part {Here().Part}), left for 30 minutes{(across > 0 ? $"; {across} on the other side of the map, a way round leads there" : string.Empty)}");
                if (across > 0 && _tourTarget == map)
                {
                    // It was aimed at and the bot still landed on the wrong side: not tried again at once.
                    _tourSkip[map] = DateTime.UtcNow.AddMinutes(10);
                }

                break;
            }

            var (target, path, distance) = (choices[0].Target, choices[0].Stand.Path!, choices[0].Stand.Distance);
            var what = HarvestBook.Of(target.Skill)!;
            Tell($"Récolte : {what.Name}", $"{HarvestBook.JobName(what.Job)} niveau {JobLevel(what.Job)}, {targets.Count} ressource(s) ici");
            var ring = Enumerable.Range(0, 560).Where(c => reach[c] < int.MaxValue && Math.Max(1, MapParts.Beside(c, target.Cell)) == distance && (c == _myCell || !_groups.ContainsValue(c))).ToList();
            if (path.Count > 0 && !await RoamAsync(() => ring))
            {
                if (!_inFight && _mapId == map)
                {
                    round = null;
                    log($"HARVEST no walk to element {target.Element} (cell {target.Cell}) from cell {_myCell}: left for 5 minutes");
                    _harvestRefused[target.Element] = DateTime.UtcNow.AddMinutes(5);
                    continue;
                }

                return;
            }

            await WaitClientQuietAsync();
            if (_inFight || _mapId != map || Paused)
            {
                return;
            }

            if (Math.Max(1, MapParts.Beside(_myCell, target.Cell)) > distance)
            {
                log($"HARVEST the walk to element {target.Element} stopped at cell {_myCell}");
                _harvestRefused[target.Element] = DateTime.UtcNow.AddMinutes(2);
                continue;
            }

            log($"HARVEST {what.Name} (element {target.Element}, skill {target.Skill}) from cell {_myCell}, {distance} cell(s) away");
            long tenths = 0;
            var refused = false;
            await SendAsync("InteractiveUseRequestMessage", new Dictionary<string, object?> { ["elemId"] = target.Element, ["skillInstanceUid"] = target.Instance });
            await WaitAsync((name, fields) =>
            {
                if (name == "InteractiveUsedMessage" && ToLong(fields["entityId"]) == _me && ToLong(fields["elemId"]) == target.Element)
                {
                    tenths = Math.Max(1, ToLong(fields["duration"]));
                }

                refused |= name == "InteractiveUseErrorMessage";
                return tenths > 0 || refused || _inFight || name == "CurrentMapMessage";
            }, 5);
            if (tenths == 0)
            {
                log($"HARVEST element {target.Element} refused{(refused ? " by the server" : ": no answer")}");
                _harvestRefused[target.Element] = DateTime.UtcNow.AddMinutes(refused ? 10 : 3);
                if (refused)
                {
                    NoteUse(what.Job, distance, false);
                }

                continue;
            }

            NoteUse(what.Job, distance, true);
            var ended = await WaitAsync((name, fields) => (name == "InteractiveUseEndedMessage" && ToLong(fields["elemId"]) == target.Element) || _inFight || name == "CurrentMapMessage", (tenths / 10.0) + 6);
            if (ended && !_inFight && _mapId == map)
            {
                _harvested++;
                slot.Harvested = _harvested;
                _stated[target.Element] = (target.Cell, 1);
                NoteCut(target.Element);

                // A player takes a moment before the next one.
                await Task.Delay(slot.Settings.HumanPace ? 300 + Random.Shared.Next(Math.Max(1, slot.Settings.PaceMs)) : 150, _token);
            }
        }

        if (_inFight || _mapId != map || Paused || _mode != "harvest")
        {
            return;
        }

        // Nothing left here: on to the next map of the zone.
        ResourcesOn[map] = _elements.Values.Count(e => e.Enabled.Any(s => Wanted(s.Skill)) || e.Disabled.Any(Wanted));
        await WaitClientQuietAsync();
        if (await TourStepAsync())
        {
            return;
        }

        // No round (no resource known around): the old way, the map of the zone where it expects the most.
        Tell("Va à la map suivante", $"Plus rien à récolter ici : va vers la map de {slot.HarvestZone} où il en attend le plus ({_harvested} récoltée(s) depuis le début).");
        await ExploreAsync();
    }

    /// <summary>Whether a resource is one the character gathers: of a chosen job, at its level.</summary>
    private bool WantedItem(int item)
    {
        var chosen = ChosenItems;
        return HarvestBook.OfItem(item) is { } h && (chosen.Count > 0 ? chosen.Contains(item) : HarvestJobs.Contains(h.Job)) && h.Level <= JobLevel(h.Job);
    }

    /// <summary>How many of the chosen resources a map has, from the map files and what the server said (a shared look counts in part).</summary>
    private double MapValue(long map) => HarvestBook.On(map).Sum(s => s.Items.Length == 0 ? 0 : (double)s.Items.Count(WantedItem) / s.Items.Length);

    /// <summary>In the harvest mode, how worth going a map is: the more of the chosen resources it has and the longer ago it was left, the more.</summary>
    private double HarvestChance(long map)
    {
        var known = HarvestBook.On(map).Any();
        var count = known ? MapValue(map) : ResourcesOn.TryGetValue(map, out var seen) ? seen : -1;
        var away = LeftAt.TryGetValue(map, out var left) ? (DateTime.UtcNow - left).TotalSeconds : 3600;
        if (count < 0)
        {
            return 0.3;
        }

        if (count == 0)
        {
            return 0.02 + Math.Min(0.05, away / 36000);
        }

        // What was cut grows back in a few minutes.
        return Math.Max(0.03, Math.Min(1, 0.15 + (count * 0.12)) * Math.Min(1, away / 240));
    }

    private (int Sub, DateTime Until) _harvestZone = (-1, DateTime.MinValue);
    private string _harvestZoneKey = string.Empty;

    /// <summary>
    /// How good a sub-area is for what is gathered: the chosen resources its maps really have (the map files, and what the server said), the
    /// higher ones worth more, packed in few maps; a zone far from the character counts less (the trip there is time lost).
    /// </summary>
    private double ZoneScore(HarvestBook.SubArea zone)
    {
        var worth = 0.0;
        foreach (var map in zone.Maps)
        {
            foreach (var spot in HarvestBook.On(map))
            {
                // What is still cut counts for a quarter: the zone just gathered is not the best one right away.
                var share = CutAt.TryGetValue(spot.Element, out var cut) && HarvestRegrow.BackAt(spot.Element, spot.Items[0], cut.At) > DateTime.UtcNow ? 0.25 : 1;
                foreach (var item in spot.Items)
                {
                    if (WantedItem(item))
                    {
                        worth += share * (HarvestBook.OfItem(item)!.Level + 10.0) / spot.Items.Length;
                    }
                }
            }
        }

        if (worth == 0)
        {
            return 0;
        }

        var here = Travel.PlaceOf(_mapId);
        var far = here is not { } h ? 0 : zone.Maps.Select(Travel.PlaceOf).OfType<Travel.Place>().Select(p => p.World == h.World ? Math.Abs(p.X - h.X) + Math.Abs(p.Y - h.Y) : 60).DefaultIfEmpty(60).Min();
        return worth / Math.Sqrt(Math.Max(1, zone.Maps.Length)) / (1 + (far / 30.0));
    }

    /// <summary>
    /// The sub-area to harvest in: the best one for the chosen jobs at the character's level, from the client's counts, among those not
    /// much above the character's level; the one it is in when that one is nearly as good. Chosen again every 15 minutes.
    /// </summary>
    private Travel.Zone[] HarvestZones()
    {
        var subs = HarvestBook.Subs;
        var here = Travel.SubOf(maps, _mapId);
        if (_harvestZone.Until < DateTime.UtcNow || !subs.ContainsKey(_harvestZone.Sub) || _harvestZoneKey != WantKey())
        {
            _harvestZoneKey = WantKey();
            var fit = subs.Where(s => _zoneSkip.GetValueOrDefault(s.Key) <= DateTime.UtcNow && s.Value.Maps.Length > 0 && (_level <= 0 || s.Value.Level <= _level + 30)).Select(s => (s.Key, Score: ZoneScore(s.Value))).Where(s => s.Score > 0).ToList();
            if (fit.Count == 0)
            {
                return [];
            }

            var best = fit.MaxBy(s => s.Score);
            var current = fit.FirstOrDefault(s => s.Key == here);

            // When the best zone could not be reached, what there is here beats another long trip.
            var stay = current.Score > 0 && _zoneSkip.Values.Any(u => u > DateTime.UtcNow);
            var chosen = stay || current.Score >= best.Score * 0.6 ? here : best.Key;
            if (chosen != _harvestZone.Sub)
            {
                log($"HARVEST zone: {subs[chosen].Name} (sub-area {chosen}, score {ZoneScore(subs[chosen]):0})");
            }

            _harvestZone = (chosen, DateTime.UtcNow.AddMinutes(15));
        }

        var zone = subs[_harvestZone.Sub];
        slot.HarvestZone = zone.Name;
        slot.HarvestKnown = zone.Maps.Sum(m => HarvestBook.On(m).Count(s => s.Items.Any(WantedItem)));
        return [new Travel.Zone(_harvestZone.Sub, zone.Name, zone.Level, 0, 1, zone.Maps)];
    }
}
