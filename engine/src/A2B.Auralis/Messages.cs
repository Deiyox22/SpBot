using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dofus.Game;
using Google.Protobuf;
using Google.Protobuf.Reflection;

namespace A2B.Auralis;

/// <summary>One game message read on the way. Text is its content, or only its size when it is private or unknown.</summary>
internal sealed record Seen(string Kind, string Name, IMessage? Body, string Text);

/// <summary>Dofus 3's messages (build 3.8.4.9): a protobuf envelope whose Any carries the build's own type names.</summary>
internal static partial class Messages
{
    private static readonly Dictionary<string, MessageDescriptor> ByUrl = Load();

    public static int Count => ByUrl.Count;

    /// <summary>What must never be written: tickets, tokens, the client's own announcement of its files and network card, and what players say.</summary>
    [GeneratedRegex("Identif|Ticket|Token|Auth|Haapi|ApiKey|Integrity|Shield|Relogin|Secret|Password|Chat|Mail|Account|Console", RegexOptions.IgnoreCase)]
    private static partial Regex Private();

    public static Seen? Read(ReadOnlySpan<byte> frame)
    {
        if (Loose(frame) is { } other)
        {
            return other;
        }

        try
        {
            var message = GameMessage.Parser.ParseFrom(frame);
            var (kind, any) = message.ContentCase switch
            {
                GameMessage.ContentOneofCase.GameRequest => ("demande", message.GameRequest.Content),
                GameMessage.ContentOneofCase.GameResponse => ("réponse", message.GameResponse.Content),
                GameMessage.ContentOneofCase.GameEvent => ("événement", message.GameEvent.Content),
                _ => (string.Empty, null),
            };
            if (any is null)
            {
                return null;
            }

            if (!ByUrl.TryGetValue(any.TypeUrl, out var type))
            {
                return new Seen(kind, "? " + any.TypeUrl.Split('/')[^1], null, $"({any.Value.Length} octets)");
            }

            if (Private().IsMatch(type.FullName))
            {
                return new Seen(kind, type.Name, null, $"(privé, {any.Value.Length} octets)");
            }

            var body = type.Parser.ParseFrom(any.Value);
            return new Seen(kind, type.Name, body, JsonFormatter.Default.Format(body));
        }
        catch (Exception e) when (e is InvalidProtocolBufferException or InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>The messages of Auralis's own build that may be recorded as they are, by their name on the wire: the game's (fights, maps, bag...),
    /// never the log-in's, the account's, the guild's nor the chat's.</summary>
    private static readonly Dictionary<string, string> Recorded = LoadRecorded();

    private static Dictionary<string, string> LoadRecorded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("recorded.json")!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    /// <summary>
    /// Auralis's client speaks another build than it says (its names are not 3.8.4.9's, and its envelope is numbered otherwise: event 1, request 2,
    /// response 3). Until that build's messages are told apart, they are only recorded. Null for a frame of the known build.
    /// </summary>
    private static Seen? Loose(ReadOnlySpan<byte> frame)
    {
        try
        {
            var outer = new CodedInputStream(frame.ToArray());
            var root = outer.ReadTag();
            if ((root & 7) != 2)
            {
                return null;
            }

            var inner = new CodedInputStream(outer.ReadBytes().ToByteArray());
            Google.Protobuf.WellKnownTypes.Any? any = null;
            long uid = 0;
            while (inner.ReadTag() is var tag and not 0)
            {
                if ((tag & 7) == 0)
                {
                    uid = (long)inner.ReadUInt64();
                }
                else if ((tag & 7) == 2)
                {
                    var bytes = inner.ReadBytes();
                    if (bytes.Length > 18 && bytes[0] == 0x0A && bytes.Span.Slice(2).StartsWith("type.ankama.com/"u8))
                    {
                        any = Google.Protobuf.WellKnownTypes.Any.Parser.ParseFrom(bytes);
                    }
                }
                else
                {
                    return null;
                }
            }

            if (any is null || ByUrl.ContainsKey(any.TypeUrl))
            {
                return null;
            }

            var name = any.TypeUrl.Split('/')[^1];
            var kind = (root >> 3) switch { 1 => "événement", 2 => "demande", 3 => "réponse", var n => "champ" + n };
            return new Seen(kind, "~" + name, null, Recorded.TryGetValue(name, out var group) ? $"{group} uid={uid} {Convert.ToHexString(any.Value.Span)}" : $"({any.Value.Length} octets)");
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    /// <summary>The name of a type on the wire, for tests.</summary>
    internal static string Url(MessageDescriptor type) => ByUrl.First(p => p.Value == type).Key;

    private static Dictionary<string, MessageDescriptor> Load()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("type-urls.json")!;
        using var json = JsonDocument.Parse(stream);
        var prefix = json.RootElement.GetProperty("typeUrlPrefix").GetString()!;
        var types = Assembly.GetExecutingAssembly().GetTypes()
            .Where(t => t.Name.EndsWith("Reflection", StringComparison.Ordinal) && t.Namespace == "Dofus.Game")
            .Select(t => t.GetProperty("Descriptor", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)).OfType<FileDescriptor>()
            .SelectMany(f => f.MessageTypes).SelectMany(Nested).ToDictionary(d => d.FullName);
        var known = new Dictionary<string, MessageDescriptor>();
        foreach (var pair in json.RootElement.GetProperty("obfuscatedToReadable").EnumerateObject())
        {
            if (types.TryGetValue(pair.Value.GetString()![prefix.Length..], out var type))
            {
                known[pair.Name] = type;
            }
        }

        return known;
    }

    private static IEnumerable<MessageDescriptor> Nested(MessageDescriptor type) => type.NestedTypes.Where(t => t.ClrType is not null).SelectMany(Nested).Prepend(type);
}
