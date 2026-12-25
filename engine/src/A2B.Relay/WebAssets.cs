using System.Buffers.Binary;
using System.Text;

namespace A2B.Relay;

/// <summary>The game's own pictures for the web page: item icons (from the client's D2P archives) and the class art, read from the Alea client installed here.</summary>
internal static class WebAssets
{
    private static readonly object Gate = new();
    private static Dictionary<string, (string File, long Offset, int Size)>? _index;
    private static DateTime _indexAt;

    // The pictures of the creature mode (Zia client: icons/monsters/<id>.webp, icons/heads/smallhead_<breed><sex>.webp), numbered next to the
    // item icons so that they travel the same way (a2b_icons): monsters from 10 000 000, class heads from 20 000 000.
    private const int MonsterBase = 10_000_000;
    private const int HeadBase = 20_000_000;

    private static readonly string ZiaIcons = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RetroZia", "assets", "files", "icons");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<long, int> Pics = new();

    // Looked for once a monster: the map is published many times a second.
    public static int MonsterPic(long monster) => Sprites.MonsterPic(monster) is > 0 and var sprite ? sprite : monster <= 0 || monster >= MonsterBase ? 0
        : Pics.GetOrAdd(monster, m => File.Exists(Path.Combine(ZiaIcons, "monsters", m + ".webp")) ? MonsterBase + (int)m : 0);

    private const int SpellBase = 30_000_000;

    // Alea's spell pictures (the client's d3spells/<iconId>.png), numbered after Zia's: the two games number their icons differently.
    private const int AleaSpellBase = 40_000_000;

    private static readonly string AleaSpells = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Alea", "d3spells");

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<int, int> SpellPics = new();

    // A Zia relay's data folder holds the Zia maps; the Alea relay's does not. Looked for once a spell icon: the spells are published every few seconds.
    public static int SpellPic(int icon) => icon <= 0 ? 0 : SpellPics.GetOrAdd(icon, i => File.Exists(Path.Combine(BotHub.DataDir, "zia-maps.json"))
        ? File.Exists(Path.Combine(ZiaIcons, "spells", $"sort_{i}.webp")) ? SpellBase + i : 0
        : File.Exists(Path.Combine(AleaSpells, $"{i}.png")) ? AleaSpellBase + i : 0);

    /// <summary>The type of a picture numbered by this class: Alea's spell pictures are PNG, the other creature-mode pictures WebP.</summary>
    public static string TypeOf(int pic) => pic is >= 10_000_000 and < AleaSpellBase ? "image/webp" : "image/png";

    public static int HeadPic(int breed, bool female) => breed > 0 && File.Exists(Path.Combine(ZiaIcons, "heads", $"smallhead_{breed}{(female ? 1 : 0)}.webp")) ? HeadBase + breed * 10 + (female ? 1 : 0) : 0;

    /// <summary>A creature-mode picture (WebP) by the number <see cref="MonsterPic"/> or <see cref="HeadPic"/> gave, null otherwise.</summary>
    public static byte[]? Creature(int pic)
    {
        if (pic is >= Sprites.MonsterBase and < HeadBase)
        {
            return Sprites.Picture(pic);
        }

        var path = pic >= AleaSpellBase ? Path.Combine(AleaSpells, $"{pic - AleaSpellBase}.png")
            : pic >= SpellBase ? Path.Combine(ZiaIcons, "spells", $"sort_{pic - SpellBase}.webp")
            : pic >= HeadBase ? Path.Combine(ZiaIcons, "heads", $"smallhead_{(pic - HeadBase) / 10}{(pic - HeadBase) % 10}.webp")
            : pic >= MonsterBase ? Path.Combine(ZiaIcons, "monsters", (pic - MonsterBase) + ".webp") : null;
        try
        {
            return path is not null && File.Exists(path) ? File.ReadAllBytes(path) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>The PNG of an item icon, or null when the client or the picture cannot be found.</summary>
    public static byte[]? Icon(int icon)
    {
        Dictionary<string, (string File, long Offset, int Size)> index;
        lock (Gate)
        {
            // Read once; looked for again a minute later while Alea cannot be found.
            if (_index is null || (_index.Count == 0 && DateTime.UtcNow - _indexAt > TimeSpan.FromMinutes(1)))
            {
                _index = ReadIndex();
                _indexAt = DateTime.UtcNow;
            }

            index = _index;
        }

        if (!index.TryGetValue(icon + ".png", out var entry))
        {
            return null;
        }

        try
        {
            using var file = File.OpenRead(entry.File);
            file.Position = entry.Offset;
            var bytes = new byte[entry.Size];
            file.ReadExactly(bytes);
            return bytes;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>A class picture: "banner" (illustration, jpg), "head" (small head, png) or "symbol" (png).</summary>
    public static (byte[] Bytes, string Type)? Art(string kind, int breed, bool female)
    {
        if (breed is <= 0 or > 30 || AleaFolder.Content is not { } content)
        {
            return null;
        }

        var (name, type) = kind switch
        {
            "banner" => (Path.Combine("classes", $"bg_{breed}{(female ? 1 : 0)}.jpg"), "image/jpeg"),
            "head" => (Path.Combine("heads", $"SmallHead_{breed}{(female ? 1 : 0)}.png"), "image/png"),
            "symbol" => (Path.Combine("classes", $"symbol_{breed}.png"), "image/png"),
            _ => (string.Empty, string.Empty),
        };
        var path = Path.Combine(content, "gfx", name);
        try
        {
            return name.Length > 0 && File.Exists(path) ? (File.ReadAllBytes(path), type) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static Dictionary<string, (string, long, int)> ReadIndex()
    {
        var all = new Dictionary<string, (string, long, int)>();
        var folder = Path.Combine(AleaFolder.Content ?? string.Empty, "gfx", "items");
        if (AleaFolder.Content is null || !Directory.Exists(folder))
        {
            return all;
        }

        foreach (var path in Directory.GetFiles(folder, "bitmap*.d2p").Order())
        {
            try
            {
                // A D2P archive ends with where its data and its index are; the index gives each file's name, place and size.
                using var file = File.OpenRead(path);
                var tail = new byte[24];
                file.Seek(-24, SeekOrigin.End);
                file.ReadExactly(tail);
                var data = BinaryPrimitives.ReadUInt32BigEndian(tail);
                var start = BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(8));
                var count = BinaryPrimitives.ReadUInt32BigEndian(tail.AsSpan(12));
                var index = new byte[file.Length - 24 - start];
                file.Position = start;
                file.ReadExactly(index);
                var at = 0;
                for (var i = 0; i < count; i++)
                {
                    var length = BinaryPrimitives.ReadUInt16BigEndian(index.AsSpan(at));
                    var name = Encoding.UTF8.GetString(index, at + 2, length);
                    at += 2 + length;
                    all.TryAdd(name, (path, data + BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(at)), (int)BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(at + 4))));
                    at += 8;
                }
            }
            catch (Exception e) when (e is IOException or ArgumentException or UnauthorizedAccessException)
            {
            }
        }

        return all;
    }
}
