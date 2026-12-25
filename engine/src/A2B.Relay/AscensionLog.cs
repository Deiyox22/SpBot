namespace A2B.Relay;

/// <summary>
/// Keeps, byte for byte, the messages of Alea's own Ascension and Nouvelle Main (data/ascension.log): the relay cannot read them yet, and the
/// bot needs an example of a real Nouvelle Main before it can make one. Only written, never sent.
/// </summary>
internal static class AscensionLog
{
    private const long MostBytes = 20 << 20;
    private static readonly string[] Kinds = ["Ascension", "NewHand", "Chute", "Draft", "Prestige", "Hardcore", "RunHistory"];
    private static readonly object Gate = new();

    public static string Path { get; set; } = "data/ascension.log";

    private static readonly bool Enabled = Environment.GetEnvironmentVariable("A2B_CAPTURE") == "1";

    public static void Note(string tag, bool fromClient, string name, long? actor, ReadOnlySpan<byte> body)
    {
        // Kept only when asked for (A2B_CAPTURE=1: the app sets it when it runs from the source code).
        if (!Enabled || !Kinds.Any(k => name.StartsWith(k, StringComparison.Ordinal)))
        {
            return;
        }

        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{tag}] {(fromClient ? "->" : "<-")} {(actor is { } a ? $"({a}) " : string.Empty)}{name} {Convert.ToHexString(body)}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                if (File.Exists(Path) && new FileInfo(Path).Length > MostBytes)
                {
                    File.Move(Path, Path + ".old", true);
                }

                File.AppendAllText(Path, line);
            }
            catch (IOException)
            {
            }
        }
    }
}
