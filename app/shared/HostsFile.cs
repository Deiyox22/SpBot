using System.Diagnostics;

namespace A2B.App;

/// <summary>
/// Sends the chosen game (Alea, or RetroZia's auth.ziagames.net) through the relay only while the app runs: the line "127.0.0.1 game.aleaonline.com" of the Windows hosts file is put in
/// when the app opens and commented out when it closes, so Alea plays directly without the bot. Writing the file needs the right to
/// change it, given once (the app asks Windows for it the first time).
/// </summary>
internal static class HostsFile
{
    public const string Alea = "game.aleaonline.com";
    public const string Zia = "auth.ziagames.net";
    public const string Auralis = "jeu.play-auralis.com";
    private static readonly string Path = Environment.GetEnvironmentVariable("SPBOT_HOSTS") ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "etc", "hosts");

    /// <summary>Whether the game of <paramref name="host"/> goes through the relay now.</summary>
    public static bool Redirected(string host)
    {
        try
        {
            return File.ReadAllLines(Path).Any(l => IsActive(l, host));
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Sends the game of <paramref name="chosen"/> here and the other one to its own server; null: both play without the bot. False when the file cannot be written.</summary>
    public static bool Use(string? chosen) => Set(Alea, chosen == Alea) & Set(Zia, chosen == Zia) & Set(Auralis, false);

    /// <summary>The games through SpBot, each on its own relay; Auralis only while its relay runs, else nobody could sign in there.</summary>
    public static bool UseAll(bool auralis) => Set(Alea, true) & Set(Zia, true) & Set(Auralis, auralis);

    /// <summary>Puts the line in (or takes it out). False when the file cannot be written.</summary>
    private static bool Set(string host, bool redirect)
    {
        var line = "127.0.0.1 " + host;
        try
        {
            var lines = File.ReadAllLines(Path).ToList();
            var changed = false;
            var found = false;
            for (var i = 0; i < lines.Count; i++)
            {
                if (IsActive(lines[i], host))
                {
                    found = true;
                    if (!redirect)
                    {
                        lines[i] = "# " + line + $"    (A2B ferme : {(host == Alea ? "Alea" : host == Zia ? "RetroZia" : "Auralis")} joue sans le bot)";
                        changed = true;
                    }
                }
                else if (IsComment(lines[i], host))
                {
                    if (redirect && !found)
                    {
                        lines[i] = line;
                        changed = found = true;
                    }
                }
            }

            if (redirect && !found)
            {
                lines.Add(line);
                changed = true;
            }

            if (changed)
            {
                File.WriteAllLines(Path, lines);
                Flush();
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Asks Windows once (an administrator prompt) to let this Windows account change the hosts file. False when refused.</summary>
    public static bool AllowOnce()
    {
        try
        {
            var start = new ProcessStartInfo("icacls.exe", $"\"{Path}\" /grant \"{Environment.UserDomainName}\\{Environment.UserName}\":M")
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var process = Process.Start(start);
            process?.WaitForExit(15000);
            return process is { HasExited: true, ExitCode: 0 };
        }
        catch (System.ComponentModel.Win32Exception)
        {
            // The prompt was refused.
            return false;
        }
    }

    private static bool IsActive(string line, string host) => Words(line) is [ "127.0.0.1", var name, .. ] && name == host;

    private static bool IsComment(string line, string host) => line.TrimStart().StartsWith('#') && Words(line.TrimStart().TrimStart('#')) is [ "127.0.0.1", var name, .. ] && name == host;

    private static string[] Words(string line) => line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Windows reads the hosts file again by itself; emptying its cache makes it immediate (it may need rights it lacks: no matter).</summary>
    private static void Flush()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo("ipconfig.exe", "/flushdns") { CreateNoWindow = true, UseShellExecute = false });
            process?.WaitForExit(5000);
        }
        catch (System.ComponentModel.Win32Exception)
        {
        }
    }
}
