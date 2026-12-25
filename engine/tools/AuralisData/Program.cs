using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using D3B.Data;
using D3B.Data.Maps;
using D3B.Data.Monsters;
using D3B.Data.Packs;
using D3B.Data.Spells;
using D3B.Data.Texts;
using D3B.Data.World;

// Usage: AuralisData <data-18.pack> <folder>. Writes the Dofus 3 client's tables with the names and fields of the older clients', for the tools of
// tools/GearData to read (make.py), and the maps in SpBot's own format.
using var pack = GamePack.Open(args[0]);
var tables = new GameTables(pack);
var texts = new GameTexts(pack);
var atlas = pack.Read<WorldAtlas>(WorldAtlas.EntryName);
var maps = new GameMaps(pack);
Directory.CreateDirectory(args[1]);

string Text(int id) => texts.TryGet(TextLanguages.French, id, out var t) ? t : "?";
void Write(string name, object what, int count)
{
    File.WriteAllText(Path.Combine(args[1], name + ".json"), JsonSerializer.Serialize(what));
    Console.WriteLine($"{name,-14} {count}");
}

string Zone(SpellZone z) => z.Shape == SpellZoneShape.None ? string.Empty : (char)z.Shape + z.Size.ToString(CultureInfo.InvariantCulture) + (z.MinSize > 0 ? "," + z.MinSize : string.Empty);

var c = tables.Spells;
var spells = new Dictionary<string, object>();
foreach (var s in c.Spells.Span)
{
    spells[s.Id.ToString(CultureInfo.InvariantCulture)] = new { id = s.Id, nameId = s.NameId, typeId = s.TypeId, iconId = s.IconId, spellLevels = c.LevelIdsOf(s).ToArray() };
}

Write("Spells", spells, spells.Count);
var levels = new Dictionary<string, object>();
foreach (var l in c.Levels.Span)
{
    bool Has(SpellLevelProperties p) => (l.Properties & p) != 0;
    var effects = new List<object>();
    foreach (var e in c.EffectsOf(l))
    {
        effects.Add(new
        {
            effectId = (int)e.EffectId, diceNum = e.DiceNum, diceSide = e.DiceSide, value = e.Value, duration = (int)e.Duration, delay = (int)e.Delay, random = e.Random,
            rawZone = Zone(e.Zone), targetMask = c.TargetMaskOf(e), triggers = c.TriggersOf(e),
            forClientOnly = (e.Properties & SpellEffectProperties.ForClientOnly) != 0, visibleInTooltip = (e.Properties & SpellEffectProperties.VisibleInTooltip) != 0,
        });
    }

    levels[l.Id.ToString(CultureInfo.InvariantCulture)] = new
    {
        id = l.Id, spellId = l.SpellId, grade = (int)l.Grade, apCost = (int)l.ApCost, minRange = (int)l.MinRange, range = (int)l.Range,
        castTestLos = Has(SpellLevelProperties.CastTestLos), castInLine = Has(SpellLevelProperties.CastInLine), castInDiagonal = Has(SpellLevelProperties.CastInDiagonal),
        needFreeCell = Has(SpellLevelProperties.NeedFreeCell), needTakenCell = Has(SpellLevelProperties.NeedTakenCell), rangeCanBeBoosted = Has(SpellLevelProperties.RangeCanBeBoosted),
        maxCastPerTurn = Math.Max(0, (int)l.MaxCastPerTurn), maxCastPerTarget = (int)l.MaxCastPerTarget, minCastInterval = (int)l.MinCastInterval,
        globalCooldown = Math.Max(0, (int)l.GlobalCooldown), initialCooldown = Math.Max(0, (int)l.InitialCooldown), statesCriterion = c.StatesCriterionOf(l) ?? string.Empty, effects,
    };
}

Write("SpellLevels", levels, levels.Count);
var states = new Dictionary<string, object>();
foreach (var s in tables.States.States.Span)
{
    bool Has(SpellStateProperties p) => (s.Properties & p) != 0;
    states[s.Id.ToString(CultureInfo.InvariantCulture)] = new
    {
        id = s.Id, nameId = s.NameId, invulnerable = Has(SpellStateProperties.Invulnerable), invulnerableMelee = Has(SpellStateProperties.InvulnerableMelee),
        invulnerableRange = Has(SpellStateProperties.InvulnerableRange), preventsSpellCast = Has(SpellStateProperties.PreventsSpellCast), preventsFight = Has(SpellStateProperties.PreventsFight),
        cantBeMoved = Has(SpellStateProperties.CantBeMoved), cantDealDamage = Has(SpellStateProperties.CantDealDamage), incurable = Has(SpellStateProperties.Incurable),
    };
}

Write("SpellStates", states, states.Count);
var kinds = new Dictionary<string, object>();
foreach (var e in tables.Effects.Effects.Span)
{
    kinds[e.Id.ToString(CultureInfo.InvariantCulture)] = new { id = e.Id, descriptionId = e.DescriptionId, characteristic = e.Characteristic };
}

Write("Effects", kinds, kinds.Count);
var beasts = new Dictionary<string, object>();
foreach (var m in tables.Monsters.Monsters.Span)
{
    bool Has(MonsterProperties p) => (m.Properties & p) != 0;
    var known = new List<int>();
    foreach (var s in tables.Monsters.SpellsOf(m))
    {
        known.Add(s.SpellId);
    }

    beasts[m.Id.ToString(CultureInfo.InvariantCulture)] = new { id = m.Id, name = Text(m.NameId), isBoss = Has(MonsterProperties.IsBoss), canTackle = Has(MonsterProperties.CanTackle), canSwitchPos = Has(MonsterProperties.CanSwitchPos), canBePushed = Has(MonsterProperties.CanBePushed), spells = known };
}

Write("Monsters", beasts, beasts.Count);

// Level, life, AP, resistances in percent (earth, water, air, fire, neutral), strongest characteristic: what is weighed before attacking a group.
var weights = new Dictionary<string, object>();
var traits = new Dictionary<string, object>();
foreach (var m in tables.Monsters.Monsters.Span)
{
    var grades = tables.Monsters.GradesOf(m).ToArray();
    if (grades.Length == 0)
    {
        continue;
    }

    var id = m.Id.ToString(CultureInfo.InvariantCulture);
    weights[id] = grades.Select(g => new[] { g.Level, g.Characteristics.LifePoints, g.Characteristics.ActionPoints, g.Characteristics.ReductionEarth, g.Characteristics.ReductionWater, g.Characteristics.ReductionAir, g.Characteristics.ReductionFire, g.Characteristics.ReductionNeutral, Math.Max(Math.Max(g.Characteristics.Strength, g.Characteristics.Intelligence), Math.Max(g.Characteristics.Chance, g.Characteristics.Agility)) }).ToArray();
    var last = grades[^1];
    traits[id] = new { name = Text(m.NameId), hp = last.Characteristics.LifePoints, ap = (int)last.Characteristics.ActionPoints, mp = (int)last.Characteristics.MovementPoints, level = (int)grades[0].Level };
}

Write("alea-monster-stats", weights, weights.Count);
Write("monster-traits", traits, traits.Count);
var dungeons = new Dictionary<string, object>();
foreach (var d in tables.Dungeons.Dungeons.Span)
{
    dungeons[d.Id.ToString(CultureInfo.InvariantCulture)] = new { name = Text(d.NameId), level = d.OptimalLevel, maps = tables.Dungeons.RoomsOf(d).ToArray() };
}

var subs = new Dictionary<int, string>();
var zones = new Dictionary<int, (string Name, int Level, List<long> Maps)>();
var living = new Dictionary<int, int[]>();
foreach (var s in atlas.SubAreas.Span)
{
    subs[s.Id] = Text(s.NameId);
    zones[s.Id] = (Text(s.NameId), s.Level, []);
    living[s.Id] = atlas.MonstersOf(s).ToArray();
}

var places = new Dictionary<string, object>();
var grids = new Dictionary<string, object>();
foreach (var p in atlas.Positions.Span)
{
    var id = p.MapId.ToString(CultureInfo.InvariantCulture);
    places[id] = new object[] { subs.GetValueOrDefault(p.SubAreaId, string.Empty), (int)p.X, (int)p.Y };
    if (!maps.TryGet(p.MapId, out var map))
    {
        continue;
    }

    if (zones.TryGetValue(p.SubAreaId, out var zone))
    {
        zone.Maps.Add(p.MapId);
    }

    // The nine bytes of a cell, in the order MapStore.Unpack reads them.
    var grid = new byte[MapData.CellCount * 9];
    var cells = map.Cells.Span;
    var limited = false;
    for (var i = 0; i < cells.Length; i++)
    {
        var cell = cells[i];
        bool Has(MapCellProperties q) => (cell.Properties & q) != 0;
        var at = grid.AsSpan(i * 9);
        at[0] = (byte)((Has(MapCellProperties.Walkable) ? 0 : 1) | (Has(MapCellProperties.NonWalkableDuringFight) ? 2 : 0) | (Has(MapCellProperties.NonWalkableDuringRoleplay) ? 4 : 0) | (Has(MapCellProperties.LineOfSight) ? 0 : 8));
        at[1] = cell.Arrow;
        at[2] = cell.MapChangeData;
        BinaryPrimitives.WriteInt16LittleEndian(at[3..], cell.Floor);
        at[5] = (byte)cell.Speed;
        at[6] = cell.MoveZone;
        at[7] = cell.LinkedZone;
        limited |= cell.MoveZone != cells[0].MoveZone;
    }

    using var packed = new MemoryStream();
    using (var z = new ZLibStream(packed, CompressionLevel.Optimal, true))
    {
        z.Write(grid);
    }

    grids[id] = new object[] { p.SubAreaId, map.TopNeighbourId, map.BottomNeighbourId, map.LeftNeighbourId, map.RightNeighbourId, Convert.ToBase64String(packed.ToArray()), limited ? 1 : 0 };
}


// Dungeons: their door, their key, and what their keepers and exits answer to (the client does not say who a keeper is).
var catalog = tables.Dungeons;
var insides = catalog.Rooms.ToArray().ToHashSet();
var doors = catalog.Dungeons.ToArray().SelectMany(d => new[] { d.EntranceMapId, d.ExitMapId }).ToHashSet();
var subMaps = atlas.Positions.ToArray().GroupBy(p => p.SubAreaId).ToDictionary(g => g.Key, g => g.Select(p => p.MapId).ToArray());
var gates = new Dictionary<string, object>();
var last_ = new HashSet<long>();
foreach (var d in catalog.Dungeons.Span)
{
    gates[d.Id.ToString(CultureInfo.InvariantCulture)] = new { name = Text(d.NameId), entrance = d.EntranceMapId, exit = d.ExitMapId, keys = catalog.ObjectsOf(d).ToArray().Select(o => o.ItemId).ToArray() };
    foreach (var sub in catalog.SubAreasOf(d))
    {
        last_.UnionWith(subMaps.GetValueOrDefault(sub, []).Where(m => !insides.Contains(m) && !doors.Contains(m)));
    }
}

Write("gates", new { dungeons = gates, exitMaps = last_, key = catalog.KeyReplies.ToArray(), keyring = catalog.KeyringReplies.ToArray(), confirm = catalog.Confirmations.ToArray(), leave = catalog.ExitReplies.ToArray() }, gates.Count);
var goods = new Dictionary<string, object>();
foreach (var i in tables.Items.Items.Span)
{
    goods[i.Id.ToString(CultureInfo.InvariantCulture)] = new object[] { Text(i.NameId), (int)i.TypeId, (int)i.Level, (int)i.Weight, i.IconId };
}

Write("items", new { types = tables.Items.Types.ToArray().ToDictionary(t => t.Id.ToString(CultureInfo.InvariantCulture), t => new object[] { Text(t.NameId), t.CategoryId }), items = goods }, goods.Count);

// The world's ways from map to map (WorldTransitionType: 1 and 2 an edge, 8 a cell, 32 a door): [from, zone, to, zone, type, cell, skill, map, element, condition].
var graph = pack.Read<WorldGraph>(WorldGraph.EntryName);
var ways = new List<long[]>();
foreach (var e in graph.Edges.Span)
{
    var (a, b) = (graph.Vertices.Span[e.From], graph.Vertices.Span[e.To]);
    foreach (var t in graph.TransitionsOf(e))
    {
        ways.Add([a.MapId, a.Zone, b.MapId, b.Zone, (int)t.Type, t.CellId, t.SkillId, t.MapId, t.ElementId, graph.CriterionOf(t) is { Length: > 0 } ? 1 : 0]);
    }
}

Write("ways", ways, ways.Count);
Write("waypoints", atlas.Waypoints.ToArray().Where(w => w.Activated).Select(w => w.MapId).ToArray(), atlas.Waypoints.Length);
Write("places", atlas.Positions.ToArray().ToDictionary(p => p.MapId.ToString(CultureInfo.InvariantCulture), p => new[] { (int)p.X, (int)p.Y, (int)p.WorldMap, p.WorldMap > 0 ? 1 : 0, p.SubAreaId }), atlas.Positions.Length);
Write("skills", tables.Jobs.Skills.ToArray().Where(s => s.GatheredItemId > 0).Select(s => new { skill = s.Id, job = s.JobId, level = s.MinLevel, item = s.GatheredItemId, interactive = 0, name = tables.Items.TryGetItem(s.GatheredItemId, out var g) ? Text(g.NameId) : "?" }).ToArray(), tables.Jobs.Skills.Length);
Write("jobs", tables.Jobs.Jobs.ToArray().ToDictionary(j => j.Id.ToString(CultureInfo.InvariantCulture), j => Text(j.NameId)), tables.Jobs.Jobs.Length);
Write("gathered", atlas.SubAreas.ToArray().Where(s => s.HarvestableCount > 0).ToDictionary(s => s.Id.ToString(CultureInfo.InvariantCulture), s => atlas.HarvestablesOf(s).ToArray()), atlas.Harvestables.Length);
Write("alea-names", new { dungeons, maps = places }, places.Count);
Write("zia-maps", grids, grids.Count);
var rooms = dungeons.Values.SelectMany(d => ((dynamic)d).maps as long[] ?? []).ToHashSet();
var open = zones.Select(z => new { sub = z.Key, name = z.Value.Name, level = z.Value.Level, monsters = living[z.Key], maps = z.Value.Maps.Where(m => !rooms.Contains(m)).ToList() }).Where(z => z.maps.Count > 0).ToList();
Write("alea-zones", open, open.Count);

// Only the texts the tools ask for.
var wanted = new HashSet<int>();
foreach (var s in c.Spells.Span) wanted.Add(s.NameId);
foreach (var s in tables.States.States.Span) wanted.Add(s.NameId);
foreach (var e in tables.Effects.Effects.Span) wanted.Add(e.DescriptionId);
Write("texts", wanted.ToDictionary(i => i.ToString(CultureInfo.InvariantCulture), Text), wanted.Count);
