using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using SkiaSharp;

namespace A2B.Relay;

/// <summary>
/// The creatures as the game draws them (Zia client: assets/files/entities-hd), for the live map: the monsters, drawn beforehand there, and
/// the players, put together from their body, clothes and colours. The small icons of the creature mode (80 and 30 pixels) were blurred.
/// Every picture is at two pixels for one of the game's, with the middle of the creature's cell at the middle of its width and
/// <see cref="Below"/> pixels above its bottom edge, so that the page can stand it on its cell at its true size.
/// </summary>
internal static class Sprites
{
    /// <summary>The numbers of these pictures: next to those of the small icons of the monsters (<see cref="WebAssets"/>), the looks after the monsters.</summary>
    public const int MonsterBase = 15_000_000;
    public const int LookBase = 16_000_000;
    private const int LookCount = 3_900_000;

    private const float Scale = 2;
    private const int Below = 80;

    private static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RetroZia", "assets", "files");
    private static readonly string Hd = Path.Combine(Root, "entities-hd");

    private static readonly ConcurrentDictionary<int, byte[]?> Drawn = new();
    private static readonly ConcurrentDictionary<int, bool> Asked = new();

    /// <summary>The looks of the monsters; read once, away from the bot.</summary>
    private static readonly Lazy<Task<Dictionary<long, (string Look, bool Boss)>>> Monsters = new(() => Task.Run(ReadMonsters));
    private static readonly Lazy<JsonDocument?> Ready = new(() => Parse(Path.Combine(Hd, "pre", "manifest.json")));
    private static readonly Lazy<JsonDocument?> Parts = new(() => Parse(Path.Combine(Hd, "manifest.json")));

    /// <summary>The number of a monster's picture, 0 while it is not drawn or cannot be.</summary>
    public static int MonsterPic(long monster)
    {
        if (monster is <= 0 or >= LookBase - MonsterBase || !Monsters.Value.IsCompletedSuccessfully)
        {
            return 0;
        }

        return Monsters.Value.Result.TryGetValue(monster, out var one) ? Pic(MonsterBase + (int)monster, one.Look) : 0;
    }

    /// <summary>Whether the game's data calls it a boss (false while that is not read).</summary>
    public static bool IsBoss(long monster) => Monsters.Value.IsCompletedSuccessfully && Monsters.Value.Result.TryGetValue(monster, out var one) && one.Boss;

    /// <summary>The same for a look as the server tells it (EntityLook).</summary>
    public static int LookPic(string look)
    {
        if (look.Length == 0)
        {
            return 0;
        }

        // The same number on every PC: the pictures are shared by the site.
        var hash = look.Aggregate(2166136261u, (h, c) => (h ^ c) * 16777619u);
        return Pic(LookBase + (int)(hash % LookCount), look);
    }

    public static byte[]? Picture(int pic) => Drawn.GetValueOrDefault(pic);

    private static int Pic(int pic, string look)
    {
        if (Drawn.TryGetValue(pic, out var bytes))
        {
            return bytes is null ? 0 : pic;
        }

        if (Asked.TryAdd(pic, true))
        {
            _ = Task.Run(() =>
            {
                try
                {
                    Drawn[pic] = Draw(look);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or FormatException or IndexOutOfRangeException or ArgumentException)
                {
                    Drawn[pic] = null;
                }
            });
        }

        return 0;
    }

    /// <summary>The look of an EntityLook, written as the game's data does: {bones|skins|colours|scale}. A rider is shown without the mount.</summary>
    public static string Write(IReadOnlyDictionary<string, object?> look)
    {
        var bones = Long(look.GetValueOrDefault("bonesId"));
        if (bones is not (1 or 2) && look.GetValueOrDefault("subentities") is List<object?> others)
        {
            foreach (var other in others.OfType<IReadOnlyDictionary<string, object?>>())
            {
                if (Long(other.GetValueOrDefault("bindingPointCategory")) == 2 && other.GetValueOrDefault("subEntityLook") is IReadOnlyDictionary<string, object?> rider)
                {
                    return Write(rider);
                }
            }
        }

        var colours = Numbers("indexedColors").Select(c => $"{(c >> 24) & 0xFF}=#{c & 0xFFFFFF:x6}");
        return $"{{{(bones == 2 ? 1 : bones)}|{string.Join(',', Numbers("skins"))}|{string.Join(',', colours)}|{Numbers("scales").DefaultIfEmpty(100).First()}}}";

        IEnumerable<long> Numbers(string name) => look.GetValueOrDefault(name) is List<object?> all ? all.Select(Long) : [];
    }

    private static long Long(object? value) => value is null ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);

    /// <summary>Draws a look now, without keeping it.</summary>
    internal static byte[]? Draw(string look)
    {
        var fields = look.Trim('{', '}').Split('|');
        var bones = int.Parse(fields[0], CultureInfo.InvariantCulture);
        var skins = Field(1).Split(',', StringSplitOptions.RemoveEmptyEntries).Select(s => int.Parse(s, CultureInfo.InvariantCulture)).ToList();
        var colours = new Dictionary<int, int>();
        foreach (var colour in Field(2).Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = colour.Split('=');
            if (pair.Length == 2)
            {
                colours[int.Parse(pair[0], CultureInfo.InvariantCulture)] = pair[1].StartsWith('#')
                    ? int.Parse(pair[1].AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture)
                    : int.Parse(pair[1], CultureInfo.InvariantCulture) & 0xFFFFFF;
            }
        }

        var scale = int.TryParse(Field(3).Split(',')[0], CultureInfo.InvariantCulture, out var s) && s > 0 ? s / 100f : 1f;
        var pieces = new List<Piece>();
        var pages = new Dictionary<string, SKImage>();
        try
        {
            if ((bones != 1 && Whole(bones, colours, pieces, pages)) || Body(bones, skins, colours, pieces, pages))
            {
                return Paint(pieces, scale);
            }

            return null;
        }
        finally
        {
            foreach (var page in pages.Values)
            {
                page.Dispose();
            }
        }

        string Field(int i) => i < fields.Length ? fields[i] : string.Empty;
    }

    /// <summary>One picture of a page, with where it goes in the game's pixels around the creature's cell.</summary>
    private sealed record Piece(SKImage Page, SKRect From, SKRect To, SKMatrix Place, float[]? Colour);

    /// <summary>A creature drawn beforehand, standing still.</summary>
    private static bool Whole(int bones, Dictionary<int, int> colours, List<Piece> pieces, Dictionary<string, SKImage> pages)
    {
        if (Ready.Value is not { } ready || !ready.RootElement.GetProperty("bones").TryGetProperty(bones.ToString(CultureInfo.InvariantCulture), out var entry))
        {
            return false;
        }

        var looks = entry.GetProperty("v");
        var key = string.Join(',', entry.GetProperty("ci").EnumerateArray().Select(i => i.GetInt32()).Where(colours.ContainsKey).Select(i => $"{i}={colours[i]:x6}"));
        if (!looks.TryGetProperty(key, out var file) && !looks.TryGetProperty(string.Empty, out file))
        {
            return false;
        }

        var folder = Path.Combine(Hd, "pre");
        using var sprite = Parse(Path.Combine(folder, file.GetString()!));
        if (sprite is null)
        {
            return false;
        }

        var all = sprite.RootElement.GetProperty("an").EnumerateObject().ToList();
        var still = all.Where(a => a.Name == "AnimStatique_1").Concat(all.Where(a => a.Name.StartsWith("AnimStatique", StringComparison.Ordinal))).Concat(all).FirstOrDefault();
        if (still.Value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var f = still.Value.GetProperty("f")[0].EnumerateArray().Select(n => n.GetSingle()).ToArray();
        var zoom = still.Value.TryGetProperty("z", out var own) ? own.GetSingle() : 3;
        if (Page(folder, sprite.RootElement.GetProperty("a")[(int)f[0]], pages) is not { } page)
        {
            return false;
        }

        pieces.Add(new Piece(page, SKRect.Create(f[1], f[2], f[3], f[4]), SKRect.Create(f[5], f[6], f[3] / zoom, f[4] / zoom), SKMatrix.Identity, null));
        return true;
    }

    /// <summary>A player, or a monster made like one: the pose's parts, each taken from the last of the skins that has it. Another creature has all its own parts.</summary>
    private static bool Body(int bones, List<int> skins, Dictionary<int, int> colours, List<Piece> pieces, Dictionary<string, SKImage> pages)
    {
        var dressed = bones == 1;
        if ((dressed && skins.Count == 0) || Parts.Value is not { } parts)
        {
            return false;
        }

        var pose = "AnimStatique";
        var name = bones.ToString(CultureInfo.InvariantCulture);
        if (dressed)
        {
            var index = parts.RootElement.GetProperty("index").GetProperty("1");
            if (!index.TryGetProperty("AnimStatique" + skins[0].ToString(CultureInfo.InvariantCulture), out var where))
            {
                if (!index.TryGetProperty(pose, out where))
                {
                    return false;
                }
            }
            else
            {
                pose += skins[0].ToString(CultureInfo.InvariantCulture);
            }

            name = where[0].GetString()!;
        }

        var opened = new List<Library>();
        try
        {
            if (Library.Open("bones", name) is not { } body)
            {
                return false;
            }

            opened.Add(body);
            var worn = new List<Library>();
            foreach (var skin in dressed ? skins : [])
            {
                if (Library.Open("skins", skin.ToString(CultureInfo.InvariantCulture)) is { } one)
                {
                    opened.Add(one);
                    worn.Add(one);
                }
            }

            if ((dressed && worn.Count == 0) || !body.Classes.TryGetValue(pose + "_1", out var start))
            {
                return false;
            }

            Walk(body, start, SKMatrix.Identity, null, 0);
            return pieces.Count > (dressed ? 4 : 0);

            void Walk(Library from, int id, SKMatrix at, float[]? colour, int depth)
            {
                if (from.Shape(id) is { } shape)
                {
                    if (Page(Hd, from.Page((int)shape[4]), pages) is { } page && shape[7] > 0 && shape[8] > 0)
                    {
                        pieces.Add(new Piece(page, SKRect.Create(shape[5], shape[6], shape[7], shape[8]), SKRect.Create(shape[0], shape[1], shape[2], shape[3]), at, colour));
                    }

                    return;
                }

                if (depth > 30)
                {
                    return;
                }

                if (from == body && depth > 0 && body.Names.TryGetValue(id, out var part))
                {
                    for (var i = worn.Count - 1; i >= 0; i--)
                    {
                        if (worn[i].Classes.TryGetValue(part, out var own))
                        {
                            Walk(worn[i], own, at, colour, depth + 1);
                            return;
                        }
                    }
                }

                foreach (var (child, place) in from.Children(id))
                {
                    var tint = colour;
                    if (from.Names.TryGetValue(child, out var called) && Tint(called) is { } wanted && colours.TryGetValue(wanted.Index, out var rgb))
                    {
                        tint = wanted.Gray
                            ? [((rgb >> 16) & 255) / 128f, 0, 0, 0, 0, 0, ((rgb >> 8) & 255) / 128f, 0, 0, 0, 0, 0, (rgb & 255) / 128f, 0, 0, 0, 0, 0, 1, 0]
                            : [0, 0, 0, 0, ((rgb >> 16) & 255) / 255f, 0, 0, 0, 0, ((rgb >> 8) & 255) / 255f, 0, 0, 0, 0, (rgb & 255) / 255f, 0, 0, 0, 1, 0];
                    }

                    Walk(from, child, at.PreConcat(place), tint, depth + 1);
                }
            }
        }
        finally
        {
            foreach (var one in opened)
            {
                one.Dispose();
            }
        }
    }

    /// <summary>The player's colour a part takes: colorGray_N_... is shaded with it, color_N_... filled with it.</summary>
    private static (int Index, bool Gray)? Tint(string name)
    {
        var words = name.Split('_');
        var gray = words[0].Equals("colorGray", StringComparison.OrdinalIgnoreCase);
        return words.Length > 1 && (gray || words[0].Equals("color", StringComparison.OrdinalIgnoreCase)) && int.TryParse(words[1], CultureInfo.InvariantCulture, out var index) ? (index, gray) : null;
    }

    private static byte[]? Paint(List<Piece> pieces, float scale)
    {
        var size = Scale * scale;
        float left = 0, right = 0, top = 0;
        foreach (var piece in pieces)
        {
            var box = piece.Place.MapRect(piece.To);
            (left, right, top) = (Math.Min(left, box.Left), Math.Max(right, box.Right), Math.Min(top, box.Top));
        }

        var half = (int)Math.Clamp(Math.Ceiling(Math.Max(-left, right) * size) + 2, 8, 320);
        var above = (int)Math.Clamp(Math.Ceiling(-top * size) + 2, 8, 640);
        using var surface = SKSurface.Create(new SKImageInfo(half * 2, above + Below, SKColorType.Rgba8888, SKAlphaType.Premul));
        var canvas = surface.Canvas;
        using var paint = new SKPaint { IsAntialias = true };
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
        foreach (var piece in pieces)
        {
            canvas.ResetMatrix();
            canvas.Translate(half, above);
            canvas.Scale(size);
            canvas.Concat(piece.Place);
            using var filter = piece.Colour is { } matrix ? SKColorFilter.CreateColorMatrix(matrix) : null;
            paint.ColorFilter = filter;
            canvas.DrawImage(piece.Page, piece.From, piece.To, sampling, paint);
            paint.ColorFilter = null;
        }

        using var image = surface.Snapshot();
        foreach (var quality in (int[])[90, 75, 55])
        {
            using var data = image.Encode(SKEncodedImageFormat.Webp, quality);
            if (data.Size < 65000 || quality == 55)
            {
                return data.ToArray();
            }
        }

        return null;
    }

    private static SKImage? Page(string folder, JsonElement atlas, Dictionary<string, SKImage> pages)
    {
        var path = Path.Combine(folder, atlas.GetProperty("f").GetString()!);
        if (!pages.TryGetValue(path, out var page) && File.Exists(path) && SKImage.FromEncodedData(path) is { } read)
        {
            pages[path] = page = read;
        }

        return page;
    }

    private static JsonDocument? Parse(string path)
    {
        try
        {
            return File.Exists(path) ? JsonDocument.Parse(File.ReadAllBytes(path)) : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    private static Dictionary<long, (string Look, bool Boss)> ReadMonsters()
    {
        var all = new Dictionary<long, (string Look, bool Boss)>();
        var folder = Path.Combine(Root, "data", "Monsters");
        if (!Directory.Exists(folder))
        {
            return all;
        }

        // The oldest first: a file kept from before an update of the client does not win over the new one.
        foreach (var path in Directory.GetFiles(folder, "*.json").OrderBy(File.GetLastWriteTimeUtc))
        {
            using var file = Parse(path);
            if (file?.RootElement.ValueKind != JsonValueKind.Object || !file.RootElement.TryGetProperty("classes", out var classes) || !file.RootElement.TryGetProperty("rows", out var rows))
            {
                continue;
            }

            // A row: the class, then the values of its fields.
            var places = classes.EnumerateArray().Select(c => c[1].EnumerateArray().Select(f => f[0].GetString()).ToList()).Select(f => (Id: f.IndexOf("id") + 1, Look: f.IndexOf("look") + 1, Boss: f.IndexOf("isBoss") + 1)).ToList();
            foreach (var row in rows.EnumerateArray())
            {
                var (id, look, boss) = places[row[0].GetInt32()];
                if (id > 0 && look > 0 && row[look].ValueKind == JsonValueKind.String)
                {
                    all[row[id].GetInt64()] = (row[look].GetString()!, boss > 0 && (row[boss].ValueKind == JsonValueKind.True || (row[boss].ValueKind == JsonValueKind.Number && row[boss].GetInt32() != 0)));
                }
            }
        }

        return all;
    }

    /// <summary>A file of parts: what each is made of (other parts, or a piece of a page) and the names of those that can be replaced.</summary>
    private sealed class Library : IDisposable
    {
        private readonly JsonDocument _file;

        private Library(JsonDocument file)
        {
            _file = file;
            foreach (var one in file.RootElement.GetProperty("c").EnumerateObject())
            {
                var id = one.Value[0].GetInt32();
                Classes[one.Name] = id;
                Names[id] = one.Name;
            }
        }

        public Dictionary<string, int> Classes { get; } = [];

        public Dictionary<int, string> Names { get; } = [];

        public static Library? Open(string kind, string name) =>
            Parts.Value is { } parts && parts.RootElement.GetProperty(kind).TryGetProperty(name, out var hash)
                && Parse(Path.Combine(Hd, hash.GetString() is { } at && at.EndsWith(".json", StringComparison.Ordinal) ? at : Path.Combine(kind, $"{name}.{hash.GetString()}.json"))) is { } file ? new Library(file) : null;

        public JsonElement Page(int index) => _file.RootElement.GetProperty("a")[index];

        public float[]? Shape(int id) =>
            _file.RootElement.TryGetProperty("h", out var shapes) && shapes.TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var shape) && shape.GetArrayLength() >= 9
                ? shape.EnumerateArray().Select(n => n.GetSingle()).ToArray() : null;

        /// <summary>What a part shows on its first frame, the lowest first.</summary>
        public IEnumerable<(int Id, SKMatrix Place)> Children(int id)
        {
            if (!_file.RootElement.GetProperty("s").TryGetProperty(id.ToString(CultureInfo.InvariantCulture), out var part))
            {
                yield break;
            }

            foreach (var one in part[1].EnumerateArray())
            {
                if (one[2].GetInt32() == 0)
                {
                    var m = one[4][0].EnumerateArray().Select(n => n.GetSingle()).ToArray();
                    yield return (one[1].GetInt32(), new SKMatrix(m[0], m[2], m[4], m[1], m[3], m[5], 0, 0, 1));
                }
            }
        }

        public void Dispose() => _file.Dispose();
    }
}
