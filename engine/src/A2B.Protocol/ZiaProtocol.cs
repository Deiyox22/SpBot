using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jint;
using Jint.Native;

namespace A2B.Protocol;

/// <summary>
/// Reads RetroZia's messages with its own client's reading code, taken at start from the client installed here (its protocol script is one
/// file that depends on no other), so a game update is followed without doing anything. The framing is Alea's (<see cref="FrameReader"/>).
/// </summary>
public sealed partial class ZiaProtocol
{
    /// <summary>Messages that hold a password, a ticket or a key: never decoded, so never shown nor logged.</summary>
    private static readonly string[] Secret = ["Identification", "Ticket", "Password", "Haapi", "Token", "ClientKey", "CharacterDeletion", "SelectedServerData", "RawData"];

    private readonly Engine _engine;
    private readonly JsValue _read;
    private readonly Dictionary<int, string> _names = [];
    private readonly Lock _gate = new();

    private ZiaProtocol(string script)
    {
        var table = TableName().Match(script);
        var reader = ReaderName().Match(script);
        if (!table.Success || !reader.Success)
        {
            throw new FormatException("the protocol script has changed");
        }

        var exports = script.LastIndexOf("export{", StringComparison.Ordinal);
        _engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(20)).LimitRecursion(400));
        _engine.Execute(ClientReaders.Browser);
        _engine.Execute(string.Concat(exports < 0 ? script : script.AsSpan(0, exports), $";globalThis.__table={table.Groups[1].Value};globalThis.__reader={reader.Groups[1].Value};"));
        foreach (var line in _engine.Evaluate("Array.from(__table.values()).map(m => m.id + ' ' + m.name).join('\\n')").AsString().Split('\n'))
        {
            var cut = line.IndexOf(' ');
            _names[int.Parse(line.AsSpan(0, cut), CultureInfo.InvariantCulture)] = line[(cut + 1)..];
        }

        _read = _engine.Evaluate("""
            (function (id, bytes) {
              const reader = new __reader(new Uint8Array(bytes));
              const message = __table.get(id).read(reader);
              if (reader.remaining > 0) return null;
              return JSON.stringify(message, (k, v) => typeof v === 'bigint' ? Number(v) : v instanceof Uint8Array ? Array.from(v) : v instanceof Map ? Object.fromEntries(v) : v instanceof Set ? Array.from(v) : v);
            })
            """);
    }

    /// <summary>How many messages the client knows.</summary>
    public int Count => _names.Count;

    /// <summary>The names of all known messages.</summary>
    public IEnumerable<string> Names => _names.Values;

    /// <summary>The name of message <paramref name="id"/>, "?id" when the client does not know it.</summary>
    public string NameOf(int id) => _names.GetValueOrDefault(id) ?? "?" + id.ToString(CultureInfo.InvariantCulture);

    /// <summary>Whether the message may hold a password, a ticket or a key.</summary>
    public static bool IsSecret(string name) => Secret.Any(s => name.Contains(s, StringComparison.Ordinal));

    /// <summary>The message as JSON; null when it is unknown, secret or does not fit its body.</summary>
    public string? TryRead(int id, ReadOnlySpan<byte> body)
    {
        if (!_names.TryGetValue(id, out var name) || IsSecret(name))
        {
            return null;
        }

        var bytes = body.ToArray();
        lock (_gate)
        {
            try
            {
                var buffer = _engine.Intrinsics.ArrayBuffer.Construct(bytes);
                var read = _engine.Invoke(_read, id, buffer);
                return read.IsString() ? read.AsString() : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// The message as the bot takes Alea's (<see cref="SchemaDecoder.TryDecode"/>): the same field names, whole numbers as long, the type of an
    /// object by its name under "$type". The two games number their types alike (checked by tools/ZiaTest fields).
    /// </summary>
    public static Dictionary<string, object?>? Fields(string json, SchemaDecoder types)
    {
        using var document = JsonDocument.Parse(json);
        return Convert(document.RootElement) as Dictionary<string, object?>;

        object? Convert(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var map = new Dictionary<string, object?>();
                    foreach (var p in e.EnumerateObject())
                    {
                        if (p.Name == "$type" && p.Value.TryGetInt32(out var id))
                        {
                            map["$type"] = types.TypeName(id) ?? "?" + id.ToString(CultureInfo.InvariantCulture);
                        }
                        else if (p.Name != "$id")
                        {
                            map[p.Name] = Convert(p.Value);
                        }
                    }

                    // Alea's "id" is "objectId" there ("id" is their message's own number): both names are given.
                    if (map.TryGetValue("objectId", out var own))
                    {
                        map.TryAdd("id", own);
                    }

                    if (map.TryGetValue("newprestige", out var prestige))
                    {
                        map.TryAdd("newPrestige", prestige);
                    }

                    return map;
                case JsonValueKind.Array:
                    return e.EnumerateArray().Select(Convert).ToList();
                case JsonValueKind.String:
                    return e.GetString();
                case JsonValueKind.Number:
                    // As Alea's decoder: a whole number is a long, whatever its size on the wire.
                    return e.TryGetInt64(out var whole) ? whole : e.GetDouble() is var d && Math.Abs(d) < 9e15 && d == Math.Floor(d) ? (long)d : d;
                case JsonValueKind.True:
                    return true;
                case JsonValueKind.False:
                    return false;
                default:
                    return null;
            }
        }
    }

    /// <summary>Loads the protocol of the newest RetroZia client installed here; null (and why) when it cannot be read.</summary>
    public static ZiaProtocol? TryLoad(out string problem, string? folder = null)
    {
        folder ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "RetroZia", "client");
        try
        {
            foreach (var version in new DirectoryInfo(folder).GetDirectories().OrderByDescending(d => d.Name, StringComparer.Ordinal))
            {
                var assets = new DirectoryInfo(Path.Combine(version.FullName, "assets"));
                foreach (var file in (assets.Exists ? assets.GetFiles("*.js") : []).Where(f => f.Length > 200_000).OrderByDescending(f => f.Length))
                {
                    var script = File.ReadAllText(file.FullName);
                    if (TableName().IsMatch(script) && ReaderName().IsMatch(script) && script.Contains("`GameMapMovementRequestMessage`", StringComparison.Ordinal))
                    {
                        problem = string.Empty;
                        return new ZiaProtocol(script);
                    }
                }
            }

            problem = "le client RetroZia n'a pas été trouvé ; installe le jeu depuis le launcher Zia Games";
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            problem = "le protocole de RetroZia n'a pas pu être lu : " + e.Message;
        }

        return null;
    }

    [GeneratedRegex(@"\{return ([\w$]+)\.get\(\w+\)\?\.name\}")]
    private static partial Regex TableName();

    [GeneratedRegex(@"=new ([\w$]+)\(\w+\),\w+;try\{\w+=\w+\.read\(\w+\)\}")]
    private static partial Regex ReaderName();
}
