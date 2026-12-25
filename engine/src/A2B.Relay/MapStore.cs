using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;

namespace A2B.Relay;

/// <summary>Reads which cells of a map can be walked on, from the client's own map archives.</summary>
/// <summary>What a map file says: each cell's flags and map-change byte, its sub-area and the four maps around it.</summary>
internal sealed record MapInfo(byte[] Flags, byte[] Change, int SubArea, long Top, long Bottom, long Left, long Right)
{
    /// <summary>The height of each cell's floor and its movement zone: the client forbids a step up or down more than 10 on maps with zones.</summary>
    public short[]? Floor { get; init; }

    public byte[]? Zone { get; init; }

    /// <summary>The map-change arrows drawn on a cell: 2 top, 4 bottom, 8 right, 16 left.</summary>
    public byte[]? Arrows { get; init; }

    /// <summary>Zia servers only: how fast each cell is walked, and whether the floor and the zones limit the steps (see <see cref="ZiaPath"/>).</summary>
    public sbyte[]? Speed { get; init; }

    public bool NewMoves { get; init; }
}

internal sealed class MapStore(string? mapsDirectory = null)
{
    /// <summary>The flags of a cell, as the game's client reads them: a wall, closed in fights, closed outside them, blocks the sight.</summary>
    public const int WallBit = 1;
    public const int FightBit = 2;
    public const int MapBit = 4;
    public const int SightBit = 8;

    private const int CellCount = 560;
    private const int GridRecord = 9;
    private const int NoFloor = -1280;

    private readonly Dictionary<string, (string File, long Offset, int Length)> _index = [];
    private readonly object _gate = new();
    private readonly Dictionary<long, MapInfo?> _cache = [];
    private readonly Dictionary<(long, int), bool[]> _derived = [];
    private bool _indexed;
    private DateTime _nextWarning;
    private Dictionary<string, string>? _grids;
    private Dictionary<string, System.Text.Json.JsonElement>? _whole;

    /// <summary>Whether each of the 560 cells can be walked on (in a fight or not), or null when the map is unknown.</summary>
    public bool[]? Walkable(long mapId, bool fight)
    {
        lock (_gate)
        {
            return WalkableLocked(mapId, fight);
        }
    }

    private bool[]? WalkableLocked(long mapId, bool fight)
    {
        if (!_cache.TryGetValue(mapId, out var flags))
        {
            flags = Load(mapId);
            if (_indexed)
            {
                _cache[mapId] = flags;
            }
        }

        if (flags is null)
        {
            return null;
        }

        var key = (mapId, fight ? 1 : 0);
        if (!_derived.TryGetValue(key, out var walkable))
        {
            walkable = flags.Flags.Select(f => (f & (fight ? WallBit | FightBit : WallBit | MapBit)) == 0).ToArray();
            _derived[key] = walkable;
        }

        return walkable;
    }

    /// <summary>What the map file says of a map, or null when it is unknown.</summary>
    public MapInfo? Info(long mapId)
    {
        lock (_gate)
        {
            if (!_cache.TryGetValue(mapId, out var info))
            {
                info = Load(mapId);
                if (_indexed)
                {
                    _cache[mapId] = info;
                }
            }

            return info;
        }
    }

    /// <summary>Whether each cell blocks the line of sight (flag bit 3, 0x08: crates, rocks; measured: 40 casts across such a cell, 40 refused), or null when the map is unknown.</summary>
    public bool[]? SightBlocked(long mapId)
    {
        lock (_gate)
        {
            return SightBlockedLocked(mapId);
        }
    }

    private bool[]? SightBlockedLocked(long mapId)
    {
        if (!_cache.TryGetValue(mapId, out var flags))
        {
            flags = Load(mapId);
            if (_indexed)
            {
                _cache[mapId] = flags;
            }
        }

        if (flags is null)
        {
            return null;
        }

        var key = (mapId, 2);
        if (!_derived.TryGetValue(key, out var sight))
        {
            sight = flags.Flags.Select(f => (f & SightBit) != 0).ToArray();
            _derived[key] = sight;
        }

        return sight;
    }

    private MapInfo? Load(long mapId)
    {
        // A server whose client has no map archives (Retrozia): every map is in its data folder, written by tools/ZiaData/extract.py.
        var all = Path.Combine(BotHub.DataDir, "zia-maps.json");
        if (_whole is not null || File.Exists(all))
        {
            _whole ??= System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, System.Text.Json.JsonElement>>(File.ReadAllText(all)) ?? [];
            _indexed = true;
            return _whole.TryGetValue(mapId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var m)
                ? Unpack(m[5].GetString()!, new MapInfo([], [], m[0].GetInt32(), m[1].GetInt64(), m[2].GetInt64(), m[3].GetInt64(), m[4].GetInt64()) { Speed = new sbyte[CellCount], NewMoves = m.GetArrayLength() > 6 && m[6].GetInt32() != 0 })
                : null;
        }

        if (!_indexed)
        {
            Index();
        }

        if (!_index.TryGetValue($"{mapId % 10}/{mapId}.dlm", out var entry))
        {
            return null;
        }

        var packed = new byte[entry.Length];
        using (var file = File.OpenRead(entry.File))
        {
            file.Seek(entry.Offset, SeekOrigin.Begin);
            file.ReadExactly(packed);
        }

        using var inflater = new ZLibStream(new MemoryStream(packed), CompressionMode.Decompress);
        using var data = new MemoryStream();
        inflater.CopyTo(data);
        return ParseCells(data.ToArray()) is { } info ? WithGrid(mapId, info) : null;
    }

    /// <summary>
    /// Alea changed the cells of most maps, and the server goes by its own: they replace the map file's (data/alea-grids.json, written by
    /// tools/GearData/grids.mjs). Checked on real fights: 4563 monster positions out of 4563 fall on free cells.
    /// </summary>
    private MapInfo WithGrid(long mapId, MapInfo info)
    {
        if (_grids is null)
        {
            var path = Path.Combine(BotHub.DataDir, "alea-grids.json");
            _grids = File.Exists(path) ? System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(path)) ?? [] : [];
        }

        if (!_grids.TryGetValue(mapId.ToString(System.Globalization.CultureInfo.InvariantCulture), out var packed))
        {
            return info;
        }

        return Unpack(packed, info);
    }

    private static MapInfo Unpack(string packed, MapInfo info)
    {
        using var inflater = new ZLibStream(new MemoryStream(Convert.FromBase64String(packed)), CompressionMode.Decompress);
        var grid = new byte[CellCount * GridRecord];
        inflater.ReadExactly(grid);
        var flags = new byte[CellCount];
        var change = new byte[CellCount];
        var floors = new short[CellCount];
        var zones = new byte[CellCount];
        var arrows = new byte[CellCount];
        for (var i = 0; i < CellCount; i++)
        {
            var at = i * GridRecord;
            floors[i] = BinaryPrimitives.ReadInt16LittleEndian(grid.AsSpan(at + 3));
            zones[i] = grid[at + 6];
            flags[i] = BinaryPrimitives.ReadInt16LittleEndian(grid.AsSpan(at + 3)) == NoFloor ? (byte)WallBit : grid[at];
            change[i] = grid[at + 2];
            arrows[i] = grid[at + 1];
            if (info.Speed is { } speed)
            {
                speed[i] = (sbyte)grid[at + 5];
            }
        }

        return info with { Flags = flags, Change = change, Floor = floors, Zone = zones, Arrows = arrows };
    }

    // A DLM file: a header, fixtures, layers of elements, then the 560 cells, read as the game's client does: the floor height (a cell
    // without floor stops there), the flags, the speed, the map-change byte, the zone, and a linked zone on some cells.
    private static MapInfo? ParseCells(byte[] d)
    {
        try
        {
            if (d[0] != 77)
            {
                return null;
            }

            var version = d[1];
            var p = 6;
            if (version >= 7)
            {
                p += 6;
            }

            p += 4 + 1 + 20 + 4;
            p += version >= 9 ? 8 : version >= 3 ? 3 : 0;
            p += version >= 4 ? 6 : 0;
            p += version > 10 ? 4 : 0;
            for (var pass = 0; pass < 2; pass++)
            {
                p += 1 + (d[p] * 18);
            }

            p += 8;
            var layers = d[p++];
            for (var l = 0; l < layers; l++)
            {
                p += 1;
                var cellsInLayer = (d[p] << 8) | d[p + 1];
                p += 2;
                for (var c = 0; c < cellsInLayer; c++)
                {
                    p += 2;
                    var elements = (d[p] << 8) | d[p + 1];
                    p += 2;
                    for (var e = 0; e < elements; e++)
                    {
                        var type = d[p++];
                        if (type == 2)
                        {
                            p += 4 + 6 + (version <= 4 ? 2 : 4) + 1 + 4;
                        }
                        else if (type == 33)
                        {
                            p += 18;
                        }
                        else
                        {
                            return null;
                        }
                    }
                }
            }

            var neighbours = 6 + (version >= 7 ? 6 : 0) + 5;
            var flags = new byte[CellCount];
            var change = new byte[CellCount];
            var floors = new short[CellCount];
            var zones = new byte[CellCount];
            for (var i = 0; i < CellCount; i++)
            {
                floors[i] = (short)((sbyte)d[p] * 10);
                if ((sbyte)d[p++] * 10 == NoFloor)
                {
                    flags[i] = WallBit;
                    continue;
                }

                int raw;
                bool open;
                if (version >= 9)
                {
                    raw = (d[p] << 8) | d[p + 1];
                    p += 2;
                    flags[i] = (byte)raw;
                    open = (raw & WallBit) == 0;
                }
                else
                {
                    // The older files say what is free rather than what is blocked.
                    raw = d[p++];
                    open = (raw & 1) != 0;
                    flags[i] = (byte)((open ? 0 : WallBit) | ((raw & 4) != 0 ? FightBit : 0) | ((raw & 128) != 0 ? MapBit : 0) | ((raw & 2) != 0 ? 0 : SightBit));
                }

                change[i] = d[p + 1];
                zones[i] = version > 5 ? d[p + 2] : (byte)0;
                p += version > 5 ? 3 : 2;
                if ((version > 10 && open && (raw & 128) == 0) || version == 8)
                {
                    p++;
                }
            }

            long Int(int at) => System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(at, 4));
            return d.Length - p is >= 0 and <= 2 ? new MapInfo(flags, change, (int)Int(neighbours), Int(neighbours + 4), Int(neighbours + 8), Int(neighbours + 12), Int(neighbours + 16)) { Floor = floors, Zone = zones } : null;
        }
        catch (IndexOutOfRangeException)
        {
            return null;
        }
    }

    private void Index()
    {
        // No folder given: the Alea client's own, wherever it is installed. Not found yet: no map is known, and it is looked for again later.
        var folder = mapsDirectory ?? (AleaFolder.Content is { } content ? Path.Combine(content, "maps") : null);
        if (folder is null || !Directory.Exists(folder))
        {
            if (DateTime.UtcNow >= _nextWarning)
            {
                _nextWarning = DateTime.UtcNow.AddMinutes(5);
                Console.WriteLine("Alea's maps were not found (Client\\content\\maps): the bot cannot walk until Alea is found.");
            }

            return;
        }

        _indexed = true;
        foreach (var path in Directory.EnumerateFiles(folder, "maps*.d2p"))
        {
            using var file = File.OpenRead(path);
            var trailer = new byte[24];
            file.Seek(-24, SeekOrigin.End);
            file.ReadExactly(trailer);
            var dataOffset = BinaryPrimitives.ReadInt32BigEndian(trailer);
            var indexOffset = BinaryPrimitives.ReadInt32BigEndian(trailer.AsSpan(8));
            var indexCount = BinaryPrimitives.ReadInt32BigEndian(trailer.AsSpan(12));
            file.Seek(indexOffset, SeekOrigin.Begin);
            using var reader = new BinaryReader(file, Encoding.UTF8, leaveOpen: true);
            for (var i = 0; i < indexCount; i++)
            {
                var nameLength = BinaryPrimitives.ReadUInt16BigEndian(reader.ReadBytes(2));
                var name = Encoding.UTF8.GetString(reader.ReadBytes(nameLength));
                var offset = BinaryPrimitives.ReadInt32BigEndian(reader.ReadBytes(4));
                var length = BinaryPrimitives.ReadInt32BigEndian(reader.ReadBytes(4));
                _index[name] = (path, (long)dataOffset + offset, length);
            }
        }
    }
}
