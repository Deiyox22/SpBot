using System.Text.Json;

namespace A2B.Protocol;

/// <summary>One message or type of the Alea protocol, as read from the client's SWF.</summary>
public sealed record MessageInfo(string Name, string Parent, string Ns, IReadOnlyList<IReadOnlyList<string>> Fields);

/// <summary>The Alea protocol's ids and names.</summary>
public sealed class ProtocolTable
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    private readonly Dictionary<int, MessageInfo> _byId;

    private ProtocolTable(Dictionary<int, MessageInfo> byId) => _byId = byId;

    /// <summary>How many ids are known.</summary>
    public int Count => _byId.Count;

    /// <summary>The names of all known messages.</summary>
    public IEnumerable<string> Names => _byId.Values.Select(v => v.Name);

    /// <summary>Loads the table from the JSON file extracted from the client.</summary>
    public static ProtocolTable Load(string path)
    {
        using var stream = File.OpenRead(path);
        var raw = JsonSerializer.Deserialize<Dictionary<string, Entry>>(stream, Options) ?? [];
        return new ProtocolTable(raw.ToDictionary(
            e => int.Parse(e.Key, System.Globalization.CultureInfo.InvariantCulture),
            e => new MessageInfo(e.Value.Name, e.Value.Parent, e.Value.Ns, e.Value.Fields)));
    }

    /// <summary>The name of message <paramref name="id"/>, or "?id" when unknown.</summary>
    public string NameOf(int id) => _byId.TryGetValue(id, out var info) ? info.Name : "?" + id;

    /// <summary>The message <paramref name="id"/>, when known.</summary>
    public MessageInfo? Find(int id) => _byId.GetValueOrDefault(id);

    private sealed record Entry(string Name, string Parent, string Ns, List<List<string>> Fields);
}
