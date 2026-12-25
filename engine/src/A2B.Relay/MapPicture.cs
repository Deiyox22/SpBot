using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using SkiaSharp;

namespace A2B.Relay;

/// <summary>
/// The picture of a map, drawn as the game's client draws it, from the Alea client installed here:
/// - the map file (content/maps/maps*.d2p, a DLM) lists background fixtures, then layers of cells, each holding graphical elements
///   (an element id, a colour offset, a pixel offset and a height), then foreground fixtures;
/// - content/maps/elements.ele gives each element its picture (gfx id), its anchor point and whether it is drawn mirrored;
/// - content/gfx/world/gfx*.d2p hold the pictures (png/&lt;id&gt;.png or jpg/&lt;id&gt;.jpg; the few Flash animations are left out).
/// The picture is 1276 x 876, the client's map frame: the centre of cell c (row r = c / 14, column k = c % 14) is at
/// x = 86k + 43 (r odd: + 43), y = 21.5 r + 21.5. Pictures are kept in data/map-pictures, drawn once per map.
/// </summary>
internal static class MapPicture
{
    public const int Width = 1276;
    public const int Height = 876;
    private const int Version = 1;

    private static readonly object Gate = new();
    private static Dictionary<string, (string File, long Offset, int Size)>? _maps;
    private static Dictionary<string, (string File, long Offset, int Size)>? _world;
    private static Dictionary<int, (int Gfx, bool Mirror, short X, short Y)>? _elements;
    private static readonly Dictionary<int, SKBitmap?> Bitmaps = [];
    private static DateTime _retryAt;

    private static string Folder => Path.Combine(BotHub.DataDir, "map-pictures");

    /// <summary>The JPEG of a map (full size), drawn now if it was not yet; null when Alea or the map cannot be found.</summary>
    public static byte[]? Jpeg(long mapId)
    {
        var file = Path.Combine(Folder, $"{mapId}-v{Version}.jpg");
        try
        {
            if (File.Exists(file))
            {
                return File.ReadAllBytes(file);
            }
        }
        catch (IOException)
        {
        }

        lock (Gate)
        {
            if (File.Exists(file))
            {
                return File.ReadAllBytes(file);
            }

            using var picture = Draw(mapId);
            if (picture is null)
            {
                return null;
            }

            using var data = picture.Encode(SKEncodedImageFormat.Jpeg, 82);
            var bytes = data.ToArray();
            try
            {
                Directory.CreateDirectory(Folder);
                File.WriteAllBytes(file, bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            // The decoded pictures are many megabytes: kept only while maps around use the same ones.
            if (Bitmaps.Count > 4000)
            {
                foreach (var bitmap in Bitmaps.Values)
                {
                    bitmap?.Dispose();
                }

                Bitmaps.Clear();
            }

            return bytes;
        }
    }

    /// <summary>A smaller JPEG of the map, for the web site (a phone screen): <paramref name="width"/> pixels wide.</summary>
    public static byte[]? SmallJpeg(long mapId, int width, int quality = 70)
    {
        if (Jpeg(mapId) is not { } full)
        {
            return null;
        }

        using var source = SKBitmap.Decode(full);
        var height = (int)Math.Round((double)Height * width / Width);
        using var small = source.Resize(new SKImageInfo(width, height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        using var image = SKImage.FromBitmap(small);
        using var data = image.Encode(SKEncodedImageFormat.Jpeg, quality);
        return data.ToArray();
    }

    private static SKImage? Draw(long mapId)
    {
        if (!Ready() || !_maps!.TryGetValue($"{mapId % 10}/{mapId}.dlm", out var entry))
        {
            return null;
        }

        byte[] d;
        try
        {
            using var inflater = new ZLibStream(new MemoryStream(Read(entry)), CompressionMode.Decompress);
            using var data = new MemoryStream();
            inflater.CopyTo(data);
            d = data.ToArray();
        }
        catch (Exception e) when (e is IOException or InvalidDataException)
        {
            return null;
        }

        try
        {
            return Render(d);
        }
        catch (Exception e) when (e is IndexOutOfRangeException or ArgumentException)
        {
            Console.WriteLine($"map picture {mapId}: the map file could not be read ({e.Message})");
            return null;
        }
    }

    private sealed record Fixture(bool Front, int Gfx, short X, short Y, short Rotation, short ScaleX, short ScaleY);

    private static SKImage Render(byte[] d)
    {
        if (d[0] != 77)
        {
            throw new ArgumentException("not a map file");
        }

        var version = d[1];
        int I32(int at) => BinaryPrimitives.ReadInt32BigEndian(d.AsSpan(at));
        short I16(int at) => BinaryPrimitives.ReadInt16BigEndian(d.AsSpan(at));
        var p = 6 + (version >= 7 ? 6 : 0) + 4 + 1 + 20 + 4;
        var background = SKColors.Black;
        if (version >= 9)
        {
            var argb = (uint)I32(p);
            background = new SKColor((byte)(argb >> 16), (byte)(argb >> 8), (byte)argb);
            p += 8;
        }
        else if (version >= 3)
        {
            background = new SKColor(d[p], d[p + 1], d[p + 2]);
            p += 3;
        }

        p += version >= 4 ? 6 : 0;
        p += version > 10 ? 4 : 0;
        var fixtures = new List<Fixture>();
        for (var pass = 0; pass < 2; pass++)
        {
            int count = d[p++];
            for (var i = 0; i < count; i++, p += 18)
            {
                fixtures.Add(new Fixture(pass == 1, I32(p), I16(p + 4), I16(p + 6), I16(p + 8), I16(p + 10), I16(p + 12)));
            }
        }

        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        canvas.Clear(background);
        using var paint = new SKPaint();
        var sampling = new SKSamplingOptions(SKFilterMode.Linear);
        foreach (var fixture in fixtures.Where(f => !f.Front))
        {
            DrawFixture(canvas, fixture, sampling);
        }

        p += 8;
        int layers = d[p++];
        for (var l = 0; l < layers; l++)
        {
            p += version >= 9 ? 1 : 4;
            int cells = (ushort)I16(p);
            p += 2;
            for (var c = 0; c < cells; c++)
            {
                int cell = I16(p);
                int elements = I16(p + 2);
                p += 4;
                for (var e = 0; e < elements; e++)
                {
                    var type = d[p++];
                    if (type == 33)
                    {
                        p += 18;
                        continue;
                    }

                    if (type != 2)
                    {
                        throw new ArgumentException($"element type {type}");
                    }

                    var id = I32(p);
                    sbyte red = (sbyte)d[p + 4], green = (sbyte)d[p + 5], blue = (sbyte)d[p + 6];
                    p += 10;
                    double offsetX, offsetY;
                    if (version <= 4)
                    {
                        offsetX = (sbyte)d[p] * 43;
                        offsetY = (sbyte)d[p + 1] * 21.5;
                        p += 2;
                    }
                    else
                    {
                        offsetX = I16(p);
                        offsetY = I16(p + 2);
                        p += 4;
                    }

                    var altitude = (sbyte)d[p];
                    p += 5;
                    if (!_elements!.TryGetValue(id, out var element) || Bitmap(element.Gfx) is not { } bitmap)
                    {
                        continue;
                    }

                    var row = cell / 14;
                    var x = (cell % 14 * 86) + (row % 2 == 1 ? 43 : 0) + 43 + offsetX;
                    var y = (row * 21.5) + 21.5 + offsetY - (altitude * 10);
                    // A colour offset, as the client's ColorTransform: added to each channel.
                    paint.ColorFilter = red == 0 && green == 0 && blue == 0 ? null : SKColorFilter.CreateColorMatrix(
                    [
                        1, 0, 0, 0, red / 255f,
                        0, 1, 0, 0, green / 255f,
                        0, 0, 1, 0, blue / 255f,
                        0, 0, 0, 1, 0,
                    ]);
                    canvas.Save();
                    if (element.Mirror)
                    {
                        canvas.Translate((float)(x + element.X), (float)(y - element.Y));
                        canvas.Scale(-1, 1);
                    }
                    else
                    {
                        canvas.Translate((float)(x - element.X), (float)(y - element.Y));
                    }

                    using (var image = SKImage.FromBitmap(bitmap))
                    {
                        canvas.DrawImage(image, 0, 0, sampling, paint);
                    }

                    canvas.Restore();
                    paint.ColorFilter?.Dispose();
                    paint.ColorFilter = null;
                }
            }
        }

        foreach (var fixture in fixtures.Where(f => f.Front))
        {
            DrawFixture(canvas, fixture, sampling);
        }

        return surface.Snapshot();
    }

    private static void DrawFixture(SKCanvas canvas, Fixture fixture, SKSamplingOptions sampling)
    {
        if (Bitmap(fixture.Gfx) is not { } bitmap)
        {
            return;
        }

        canvas.Save();
        canvas.Translate(fixture.X + (bitmap.Width / 2f), fixture.Y + (bitmap.Height / 2f));
        if (fixture.Rotation != 0)
        {
            canvas.RotateDegrees(fixture.Rotation / 100f);
        }

        canvas.Scale(fixture.ScaleX == 0 ? 1 : fixture.ScaleX / 1000f, fixture.ScaleY == 0 ? 1 : fixture.ScaleY / 1000f);
        using (var image = SKImage.FromBitmap(bitmap))
        {
            canvas.DrawImage(image, -bitmap.Width / 2f, -bitmap.Height / 2f, sampling);
        }

        canvas.Restore();
    }

    private static SKBitmap? Bitmap(int gfx)
    {
        if (Bitmaps.TryGetValue(gfx, out var known))
        {
            return known;
        }

        SKBitmap? bitmap = null;
        foreach (var name in new[] { $"png/{gfx}.png", $"jpg/{gfx}.jpg" })
        {
            if (_world!.TryGetValue(name, out var entry))
            {
                try
                {
                    bitmap = SKBitmap.Decode(Read(entry));
                }
                catch (IOException)
                {
                }

                break;
            }
        }

        Bitmaps[gfx] = bitmap;
        return bitmap;
    }

    private static byte[] Read((string File, long Offset, int Size) entry)
    {
        using var file = File.OpenRead(entry.File);
        file.Position = entry.Offset;
        var bytes = new byte[entry.Size];
        file.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>Reads the indexes once (looked for again a minute later while Alea cannot be found).</summary>
    private static bool Ready()
    {
        if (_elements is not null)
        {
            return true;
        }

        if (DateTime.UtcNow < _retryAt || AleaFolder.Content is not { } content)
        {
            _retryAt = DateTime.UtcNow.AddMinutes(1);
            return false;
        }

        try
        {
            _maps = Index(Directory.GetFiles(Path.Combine(content, "maps"), "maps*.d2p"));
            _world = Index(Directory.GetFiles(Path.Combine(content, "gfx", "world"), "*.d2p").Order());
            _elements = Elements(Path.Combine(content, "maps", "elements.ele"));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            Console.WriteLine($"map pictures: Alea's pictures could not be read ({e.Message})");
            _retryAt = DateTime.UtcNow.AddMinutes(1);
            _elements = null;
            return false;
        }
    }

    // A D2P archive ends with where its data and its index are; the index gives each file's name, place and size.
    private static Dictionary<string, (string, long, int)> Index(IEnumerable<string> paths)
    {
        var all = new Dictionary<string, (string, long, int)>();
        foreach (var path in paths)
        {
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
                int length = BinaryPrimitives.ReadUInt16BigEndian(index.AsSpan(at));
                var name = Encoding.UTF8.GetString(index, at + 2, length);
                at += 2 + length;
                var offset = BinaryPrimitives.ReadUInt32BigEndian(index.AsSpan(at));
                var size = BinaryPrimitives.ReadInt32BigEndian(index.AsSpan(at + 4));
                at += 8;
                all.TryAdd(name, (path, data + offset, size));
            }
        }

        return all;
    }

    // elements.ele (zlib): 'E', a version, a count, then each element (from version 9 with its own length first): an id, a type, and
    // for the picture types (0 normal, 1 bounding box, 2 animated, 5 blended, 6 wind) the gfx id, a height, the mirror flag,
    // the anchor point and the size.
    private static Dictionary<int, (int, bool, short, short)> Elements(string path)
    {
        using var inflater = new ZLibStream(File.OpenRead(path), CompressionMode.Decompress);
        using var data = new MemoryStream();
        inflater.CopyTo(data);
        var e = data.ToArray();
        var version = e[1];
        var count = BinaryPrimitives.ReadInt32BigEndian(e.AsSpan(2));
        var all = new Dictionary<int, (int, bool, short, short)>(count);
        var p = 6;
        for (var i = 0; i < count; i++)
        {
            var length = 0;
            if (version >= 9)
            {
                length = BinaryPrimitives.ReadUInt16BigEndian(e.AsSpan(p));
                p += 2;
            }

            var start = p;
            var id = BinaryPrimitives.ReadInt32BigEndian(e.AsSpan(p));
            var type = e[p + 4];
            if (type is 0 or 1 or 2 or 5 or 6)
            {
                var q = p + 5;
                all[id] = (BinaryPrimitives.ReadInt32BigEndian(e.AsSpan(q)), e[q + 5] != 0, BinaryPrimitives.ReadInt16BigEndian(e.AsSpan(q + 6)), BinaryPrimitives.ReadInt16BigEndian(e.AsSpan(q + 8)));
            }

            if (version < 9)
            {
                throw new InvalidDataException($"elements.ele version {version} is not read");
            }

            p = start + length;
        }

        return all;
    }
}
