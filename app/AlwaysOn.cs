using A2B.App;
using Microsoft.Win32;

namespace SpBot.App;

/// <summary>
/// The relays kept running without the window, so that the games stay connected and need no restart. One entry of Windows' own start list
/// runs "SpBot.App.exe --fond" at sign-in: it starts the relays when the player wants that, else it gives the games their own servers back
/// (the relays kept after the window closed went with Windows) and takes the entry away.
/// </summary>
internal static class AlwaysOn
{
    public const string Argument = "--fond";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Entry = "SpBot";

    private static string Choice => Path.Combine(
        Environment.GetEnvironmentVariable("SPBOT_STATE") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpBot"), "demarrage-windows.txt");

    /// <summary>Whether the relays start with Windows: the player's choice; until then, only on the PC SpBot is written on.</summary>
    public static bool WithWindows(Relays relays)
    {
        try
        {
            return File.Exists(Choice) ? File.ReadAllText(Choice).Trim() == "1" : Updater.FromSource(relays.Root);
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>Keeps the player's choice. Null when done, else why not.</summary>
    public static string? Choose(bool with, Relays relays)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Choice)!);
            File.WriteAllText(Choice, with ? "1" : "0");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return e.Message;
        }

        // Off while the relays run: the entry stays until the next sign-in, which puts the games back.
        return SetEntry(with || relays.Owns);
    }

    /// <summary>Puts the entry in Windows' start list, or takes it out. Null when done, else why not.</summary>
    public static string? SetEntry(bool present)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (present)
            {
                key.SetValue(Entry, $"\"{Environment.ProcessPath}\" {Argument}");
            }
            else
            {
                key.DeleteValue(Entry, false);
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            return e.Message;
        }
    }

    /// <summary>At sign-in, without any window.</summary>
    public static async Task RunAsync()
    {
        var relays = new Relays(Relays.Find(Relays.Home()));
        if (!WithWindows(relays))
        {
            if (!relays.Owns)
            {
                HostsFile.Use(null);
                SetEntry(false);
            }

            return;
        }

        // Nobody is there to answer Windows' question: without the right to change the hosts file, the window asks for it when it opens.
        if (!await relays.EnsureAsync(_ => { }) || !HostsFile.UseAll(await relays.PlaysAuralisAsync()))
        {
            Updater.Log(relays.Root, "relays not started with Windows");
        }
    }
}
