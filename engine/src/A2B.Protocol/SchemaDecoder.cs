using System.Globalization;
using System.Text;
using System.Text.Json;

namespace A2B.Protocol;

/// <summary>
/// Reads messages and the types nested in them, following the schemas derived from the client's deserialization
/// code: primitives, flag bytes, vectors, nested objects and polymorphic objects (a type id then the object).
/// </summary>
public sealed class SchemaDecoder
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly Dictionary<string, ClassSchema> _byName;
    // Messages and types are numbered apart: one number can name a message and a type.
    private readonly Dictionary<int, string> _messages = [];
    private readonly Dictionary<int, string> _types = [];

    private SchemaDecoder(Dictionary<string, ClassSchema> byName)
    {
        _byName = byName;
        foreach (var (name, schema) in byName)
        {
            if (schema.Id is { } id)
            {
                (IsMessage(name) ? _messages : _types)[id] = name;
            }
        }
    }

    /// <summary>The name of message <paramref name="id"/>, null when it is unknown.</summary>
    public string? MessageName(int id) => _messages.GetValueOrDefault(id);

    /// <summary>The name of the type <paramref name="id"/> (an object inside a message), null when it is unknown.</summary>
    public string? TypeName(int id) => _types.GetValueOrDefault(id);

    private bool IsMessage(string name)
    {
        for (var (n, i) = ((string?)name, 0); n is not null && i < 50; n = _byName.GetValueOrDefault(n)?.Parent, i++)
        {
            if (n == "NetworkMessage")
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Loads the schemas file extracted from the client.</summary>
    public static SchemaDecoder Load(string path)
    {
        using var stream = File.OpenRead(path);
        return new SchemaDecoder(JsonSerializer.Deserialize<Dictionary<string, ClassSchema>>(stream, Options) ?? [])
        {
            // Alea's hand-written messages, read with the client's own code (tools/Protocol), next to the schemas.
            Readers = ClientReaders.TryLoad(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "alea-readers.js")),
        };
    }

    /// <summary>The client's own code for the messages a list of fields cannot describe; null when there is none.</summary>
    public ClientReaders? Readers { get; private init; }

    private Dictionary<string, object?>? ReadWithClient(int id, string name, ReadOnlySpan<byte> body)
    {
        if (Readers?.TryRead(id, body) is not { } message)
        {
            return null;
        }

        if (KeepsRaw.Contains(name))
        {
            message["$raw"] = body.ToArray();
        }

        return message;
    }

    /// <summary>Decodes message <paramref name="id"/>; null when it is unknown, uses an unsupported shape or does not fit its body.</summary>
    public IReadOnlyDictionary<string, object?>? TryDecode(int id, ReadOnlySpan<byte> body)
    {
        if (!_messages.TryGetValue(id, out var name) || Secret.Contains(name))
        {
            return null;
        }

        // Read by the client's code when the schema says so (or when there is no description for it at all).
        if (Readers?.Has(id) == true && (_byName[name].Reader || _byName[name].Fields.Count == 0))
        {
            return ReadWithClient(id, name, body);
        }

        var cursor = new ByteCursor(body);
        try
        {
            var message = new Dictionary<string, object?>();
            ReadClass(name, ref cursor, message, 0);
            if (KeepsRaw.Contains(name))
            {
                // With "$at" and "$end" of its objects, a part of it can be sent again as it came (see FightBot's position resync).
                message["$raw"] = body.ToArray();
            }

            return cursor.AtEnd ? message : null;
        }
        catch (Exception e) when (e is ArgumentOutOfRangeException or NotSupportedException or FormatException or KeyNotFoundException or InvalidCastException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>Messages that hold the player's password or secret answer: never decoded, so never shown nor logged.</summary>
    private static readonly HashSet<string> Secret = ["IdentificationMessage", "CharacterDeletionRequestMessage"];

    /// <summary>Messages whose bytes are kept with the decoded fields, under "$raw".</summary>
    private static readonly HashSet<string> KeepsRaw = ["GameRolePlayShowActorMessage", "MapComplementaryInformationsDataMessage"];

    /// <summary>The name of message <paramref name="id"/>, or "?id" when unknown.</summary>
    public string NameOf(int id) => _messages.GetValueOrDefault(id) ?? "?" + id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The id of message <paramref name="name"/>.</summary>
    public int IdOf(string name) => _byName[name].Id ?? throw new KeyNotFoundException(name);

    /// <summary>
    /// Encodes the body of message <paramref name="name"/> from <paramref name="values"/> (missing fields are zero).
    /// Only primitive fields, vectors of them and polymorphic objects (a dictionary whose "$type" names the class) are supported.
    /// </summary>
    public byte[] EncodeBody(string name, IReadOnlyDictionary<string, object?> values)
    {
        using var body = new MemoryStream();
        WriteClass(name, values, body);
        return body.ToArray();
    }

    /// <summary>A short one-line rendering of a decoded value.</summary>
    public static string Format(object? value, int depth = 0, int maxDepth = 3, int maxItems = 3)
    {
        switch (value)
        {
            case null:
                return "null";
            case IReadOnlyDictionary<string, object?> map:
                if (depth >= maxDepth)
                {
                    return "{…}";
                }

                var parts = map.Where(e => e.Key is not ("$at" or "$end" or "$raw")).Select(e => $"{e.Key}={Format(e.Value, depth + 1, maxDepth, maxItems)}");
                return "{" + string.Join(' ', parts) + "}";
            case List<object?> list:
                var shown = depth >= maxDepth - 1 ? string.Empty : string.Join(", ", list.Take(maxItems).Select(v => Format(v, depth + 1, maxDepth, maxItems)));
                return $"[{list.Count}: {shown}{(list.Count > maxItems && depth < maxDepth - 1 ? ", …" : string.Empty)}]";
            default:
                return Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }
    }

    private void WriteClass(string name, IReadOnlyDictionary<string, object?> values, MemoryStream into)
    {
        var schema = _byName[name];
        if (!schema.Has)
        {
            return;
        }

        if (schema.Parent is { } parent)
        {
            WriteClass(parent, values, into);
        }

        foreach (var field in schema.Fields)
        {
            values.TryGetValue(field.N ?? string.Empty, out var value);
            if (field.K == "vec" && field.El is { K: "p" } element)
            {
                var items = (value as IEnumerable<object?>)?.ToList() ?? [];
                ByteWriter.Write(into, field.Count, items.Count);
                foreach (var item in items)
                {
                    ByteWriter.Write(into, element.T, item);
                }

                continue;
            }

            if (field.K == "poly" && value is IReadOnlyDictionary<string, object?> instance && instance.GetValueOrDefault("$type") is string typeName)
            {
                // The object's type id, then the object, as the client writes it.
                ByteWriter.Write(into, "UnsignedShort", IdOf(typeName));
                WriteClass(typeName, instance, into);
                continue;
            }

            if (field.K != "p")
            {
                throw new NotSupportedException($"{name}.{field.N}: only primitive fields and primitive vectors can be written");
            }

            ByteWriter.Write(into, field.T, value);
        }
    }

    private void ReadClass(string name, ref ByteCursor cursor, Dictionary<string, object?> into, int depth)
    {
        if (depth > 40)
        {
            throw new NotSupportedException("too deep");
        }

        var schema = _byName[name];
        if (!schema.Has)
        {
            // Base classes such as NetworkMessage read nothing.
            return;
        }

        if (schema.Parent is { } parent)
        {
            ReadClass(parent, ref cursor, into, depth + 1);
        }

        foreach (var field in schema.Fields)
        {
            if (field.K == "flags")
            {
                var names = field.Names ?? [];
                var bits = 0;
                for (var i = 0; i < names.Count; i++)
                {
                    if (i % 8 == 0)
                    {
                        bits = cursor.ReadByte();
                    }

                    into[names[i]] = (bits & (1 << (i % 8))) != 0;
                }

                continue;
            }

            // Alea's: a field the server may leave out at the end of the message.
            if (field.Opt && cursor.AtEnd)
            {
                continue;
            }

            into[field.N ?? "_"] = ReadValue(field, ref cursor, depth + 1);
        }
    }

    private object? ReadValue(Field field, ref ByteCursor cursor, int depth)
    {
        switch (field.K)
        {
            case "p":
                return cursor.Read(field.T);
            case "obj":
                var obj = new Dictionary<string, object?>();
                ReadClass(field.T ?? throw new NotSupportedException("untyped object"), ref cursor, obj, depth);
                return obj;
            case "poly":
                // Where the object starts (its type id included) and ends in the message body.
                var at = cursor.Position;
                var typeId = Convert.ToInt32(cursor.Read("UnsignedShort"), CultureInfo.InvariantCulture);
                var typeName = _types[typeId];
                var instance = new Dictionary<string, object?> { ["$type"] = typeName };
                ReadClass(typeName, ref cursor, instance, depth);
                instance["$at"] = at;
                instance["$end"] = cursor.Position;
                return instance;
            case "vec":
                var count = field.Fixed ?? Convert.ToInt32(cursor.Read(field.Count), CultureInfo.InvariantCulture);
                if (count is < 0 or > 100_000)
                {
                    throw new FormatException("implausible count");
                }

                var items = new List<object?>(count);
                for (var i = 0; i < count; i++)
                {
                    items.Add(ReadValue(field.El ?? throw new NotSupportedException("vector without element"), ref cursor, depth));
                }

                return items;
            default:
                throw new NotSupportedException(field.K);
        }
    }

    private sealed record Field(string? N, string K, string? T, string? Count, Field? El, string? Base, List<string>? Names, int? Fixed = null, bool Opt = false);

    private sealed record ClassSchema(int? Id, string? Parent, List<Field> Fields, bool Has, bool Reader = false);
}
