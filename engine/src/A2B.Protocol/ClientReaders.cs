using System.Globalization;
using System.Text.Json;
using Jint;
using Jint.Native;

namespace A2B.Protocol;

/// <summary>
/// Reads the messages Alea writes by hand (a list of fields cannot describe them: loops with bounds, early ends, values computed from
/// others) with the client's own reading code, taken from the client by tools/Protocol/protocol.mjs into data/alea-readers.js.
/// </summary>
public sealed class ClientReaders
{
    // What the client's code finds in a browser and not in a bare JavaScript engine.
    internal const string Browser = """
        class TextDecoder {
          decode(b) {
            let s = '', i = 0;
            b = b ?? new Uint8Array(0);
            while (i < b.length) {
              let c = b[i++];
              if (c >= 0xF0) c = ((c & 7) << 18) | ((b[i++] & 63) << 12) | ((b[i++] & 63) << 6) | (b[i++] & 63);
              else if (c >= 0xE0) c = ((c & 15) << 12) | ((b[i++] & 63) << 6) | (b[i++] & 63);
              else if (c >= 0xC0) c = ((c & 31) << 6) | (b[i++] & 63);
              s += String.fromCodePoint(c);
            }
            return s;
          }
        }
        class TextEncoder {
          encode(s) {
            const out = [];
            for (const ch of s ?? '') {
              const c = ch.codePointAt(0);
              if (c < 0x80) out.push(c);
              else if (c < 0x800) out.push(0xC0 | (c >> 6), 0x80 | (c & 63));
              else if (c < 0x10000) out.push(0xE0 | (c >> 12), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
              else out.push(0xF0 | (c >> 18), 0x80 | ((c >> 12) & 63), 0x80 | ((c >> 6) & 63), 0x80 | (c & 63));
            }
            return new Uint8Array(out);
          }
        }
        """;

    private const string Read = """
        (function (id, hex) {
          const bytes = new Uint8Array(hex.length / 2);
          for (let i = 0; i < bytes.length; i++) bytes[i] = parseInt(hex.substr(i * 2, 2), 16);
          const reader = new __reader(bytes);
          const message = new __readers[id]();
          message.deserialize(reader);
          if (reader.remaining !== 0) return null;
          return JSON.stringify(message, (k, v) => typeof v === 'bigint' ? Number(v) : v instanceof Uint8Array ? Array.from(v) : v instanceof Map ? Object.fromEntries(v) : v instanceof Set ? Array.from(v) : v);
        })
        """;

    private readonly Engine _engine;
    private readonly JsValue _read;
    private readonly HashSet<int> _ids;
    private readonly Lock _gate = new();

    private ClientReaders(string script)
    {
        _engine = new Engine(options => options.TimeoutInterval(TimeSpan.FromSeconds(2)).LimitRecursion(200).MaxStatements(5_000_000));
        _engine.Execute(Browser);
        _engine.Execute(script);
        _read = _engine.Evaluate(Read);
        _ids = [.. _engine.Evaluate("Object.keys(__readers)").AsArray().Select(k => int.Parse(k.AsString(), CultureInfo.InvariantCulture))];
    }

    /// <summary>The messages read here.</summary>
    public IReadOnlyCollection<int> Ids => _ids;

    /// <summary>Loads the readers next to the schemas, null when there are none or they do not load.</summary>
    public static ClientReaders? TryLoad(string path)
    {
        try
        {
            return File.Exists(path) ? new ClientReaders(File.ReadAllText(path)) : null;
        }
        catch (Exception e) when (e is not OutOfMemoryException)
        {
            Console.Error.WriteLine($"client readers not loaded: {e.Message}");
            return null;
        }
    }

    /// <summary>Whether message <paramref name="id"/> is read here.</summary>
    public bool Has(int id) => _ids.Contains(id);

    /// <summary>Reads message <paramref name="id"/>; null when the client's code refuses the body or does not read all of it.</summary>
    public Dictionary<string, object?>? TryRead(int id, ReadOnlySpan<byte> body)
    {
        var hex = System.Convert.ToHexString(body);
        string? json;
        lock (_gate)
        {
            try
            {
                var result = _engine.Invoke(_read, id, hex);
                json = result.IsString() ? result.AsString() : null;
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                return null;
            }
        }

        if (json is null)
        {
            return null;
        }

        using var document = JsonDocument.Parse(json);
        return document.RootElement.ValueKind == JsonValueKind.Object ? (Dictionary<string, object?>)ToValue(document.RootElement)! : null;
    }

    private static object? ToValue(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Object => e.EnumerateObject().ToDictionary(p => p.Name, p => ToValue(p.Value)),
        JsonValueKind.Array => e.EnumerateArray().Select(ToValue).ToList(),
        JsonValueKind.Number => e.TryGetInt64(out var l) ? l : e.GetDouble(),

        // Long strings are tickets or tokens: never echo them (as ByteCursor does).
        JsonValueKind.String => e.GetString() is { Length: > 20 } s ? $"<{s.Length} chars>" : e.GetString(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };
}
