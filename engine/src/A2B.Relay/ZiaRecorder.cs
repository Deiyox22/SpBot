namespace A2B.Relay;

/// <summary>
/// Keeps, byte for byte, the messages of the last game on a Zia server that the bot uses (recording.log in that server's data folder), to
/// replay them when working on the bot instead of asking the player for a new try. Only with A2B_CAPTURE=1 (the app run from its source
/// code), on this machine only. Messages that may hold a password or a ticket are refused, and the chat is left out.
/// </summary>
internal static class ZiaRecorder
{
    private const long MostBytes = 20 << 20;
    private static readonly bool Enabled = Environment.GetEnvironmentVariable("A2B_CAPTURE") == "1";
    private static readonly Lock Gate = new();
    private static long _written;

    public static string Path { get; set; } = string.Empty;

    /// <summary>A new game: the former recordings move down (recording.1.log to recording.4.log), the oldest is dropped.</summary>
    public static void Begin()
    {
        if (!Enabled || Path.Length == 0)
        {
            return;
        }

        lock (Gate)
        {
            _written = 0;
            try
            {
                for (var i = 3; i >= 0; i--)
                {
                    var from = i == 0 ? Path : System.IO.Path.ChangeExtension(Path, i + ".log");
                    if (File.Exists(from) && new FileInfo(from).Length > 0)
                    {
                        File.Move(from, System.IO.Path.ChangeExtension(Path, (i + 1) + ".log"), true);
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }

            Write(string.Empty, true);
        }
    }

    public static void Note(bool fromClient, int id, string name, ReadOnlySpan<byte> body)
    {
        if (!Enabled || Path.Length == 0 || A2B.Protocol.ZiaProtocol.IsSecret(name) || name.StartsWith("Chat", StringComparison.Ordinal) || _written > MostBytes)
        {
            return;
        }

        var line = $"{DateTime.Now:HH:mm:ss.fff} {(fromClient ? "->" : "<-")} {id} {name} {Convert.ToHexString(body)}{Environment.NewLine}";
        lock (Gate)
        {
            _written += line.Length;
            Write(line, false);
        }
    }

    private static void Write(string text, bool fresh)
    {
        try
        {
            if (fresh)
            {
                File.WriteAllText(Path, text);
            }
            else
            {
                File.AppendAllText(Path, text);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
