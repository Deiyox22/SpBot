namespace A2B.Relay;

/// <summary>
/// What the player chose to farm: a zone, some monsters, or both. The bot walks to the zone (or to those where the monsters live), stays
/// there, and leaves alone the groups without any of the monsters chosen. Nothing chosen: it farms where it stands, as before.
/// </summary>
internal sealed partial class FightBot
{
    private (int Zone, List<int>? Monsters) _farmRead = (-1, null);
    private Travel.Zone[] _farmZones = [];
    private HashSet<int> _farmSubs = [];

    private Travel.Zone[] FarmZones()
    {
        var (zone, monsters) = (slot.Settings.FarmZone, slot.Settings.FarmMonsters);
        if (_farmRead != (zone, monsters))
        {
            _farmRead = (zone, monsters);
            _farmZones = ZoneBook.Zones.Values.Where(z => zone > 0 ? z.Sub == zone : z.Monsters.Any(monsters.Contains))
                .Select(z => new Travel.Zone(z.Sub, z.Name, z.Level, 0, 1, z.Maps)).ToArray();
            _farmSubs = _farmZones.Select(z => z.Sub).ToHashSet();
        }

        return _farmZones;
    }

    private HashSet<int> FarmSubs()
    {
        FarmZones();
        return _farmSubs;
    }

    /// <summary>Whether a group holds one of the monsters chosen (always, when none is, or in another mode).</summary>
    private bool HasChosen(long group)
    {
        var chosen = slot.Settings.FarmMonsters;
        return _mode != "farm" || chosen.Count == 0 || BotHub.IsDungeonMap(_mapId) || KindsIn(_groupSig.GetValueOrDefault(group, string.Empty)).Any(k => chosen.Contains((int)k));
    }

    /// <summary>A group the bot does not attack: not one the player chose, or too strong for now.</summary>
    private bool Skips(long group) => TooStrong(group) || !HasChosen(group);

    /// <summary>Only groups to leave alone on this map: looks on the next ones. Returns whether that is the case.</summary>
    private async Task<bool> NothingHereAsync()
    {
        if (_groups.Count == 0 || !_groups.Keys.All(Skips))
        {
            return false;
        }

        var strong = _groups.Keys.Any(g => HasChosen(g));
        log(strong
            ? $"FARM every group to attack here is too strong for level {_level} and {Heroes} companion(s): {string.Join(", ", _groups.Keys.Select(g => _groupLevel.GetValueOrDefault(g).Sum))} levels"
            : "FARM none of the monsters chosen on this map: looking on the next one");
        Tell(strong ? "Cherche d'autres monstres" : "Cherche tes monstres", strong ? "Les groupes de cette carte sont trop forts pour l'instant." : "Aucun des monstres choisis sur cette carte.");
        await ExploreAsync();
        return true;
    }
}
