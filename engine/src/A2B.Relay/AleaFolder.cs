using System.Diagnostics;
using Microsoft.Win32;

namespace A2B;

/// <summary>
/// Finds the Alea client's content folder (Client\content: maps, pictures), wherever Alea is installed: its installer lets the player choose
/// the folder, so %LOCALAPPDATA%\Alea is only the usual place (a friend's install was elsewhere, 11 Dec 2026). Shared by the relay and the app.
/// </summary>
internal static class AleaFolder
{
    private static readonly object Gate = new();
    private static string? _content;
    private static DateTime _nextTry;

    /// <summary>The Client\content folder, or null when Alea cannot be found (looked for again 30 seconds later).</summary>
    public static string? Content
    {
        get
        {
            lock (Gate)
            {
                if (_content is not null || DateTime.UtcNow < _nextTry)
                {
                    return _content;
                }

                _nextTry = DateTime.UtcNow.AddSeconds(30);
                _content = Bases().Select(FindContent).FirstOrDefault(c => c is not null);
                return _content;
            }
        }
    }

    /// <summary>Where to look, in order: Alea running now, Alea's uninstall entries, the usual folders.</summary>
    private static IEnumerable<string> Bases()
    {
        foreach (var process in Process.GetProcessesByName("alea-client").Concat(Process.GetProcessesByName("Dofus")))
        {
            string? file = null;
            try
            {
                file = process.MainModule?.FileName;
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
            }

            if (Path.GetDirectoryName(file) is { } dir)
            {
                yield return dir;
                if (Path.GetDirectoryName(dir) is { } parent)
                {
                    yield return parent;
                }
            }
        }

        foreach (var location in Installed())
        {
            yield return location;
        }

        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(local, "Alea");
        yield return Path.Combine(local, "Programs", "Alea");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Alea");
        yield return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Alea");
    }

    private static List<string> Installed()
    {
        var found = new List<string>();
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            foreach (var path in new[] { @"Software\Microsoft\Windows\CurrentVersion\Uninstall", @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall" })
            {
                try
                {
                    using var uninstall = root.OpenSubKey(path);
                    foreach (var name in uninstall?.GetSubKeyNames() ?? [])
                    {
                        using var app = uninstall!.OpenSubKey(name);
                        if (app?.GetValue("DisplayName") is not string display || !display.Equals("Alea", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        if (app.GetValue("InstallLocation") is string location && location.Trim('"').Length > 0)
                        {
                            found.Add(location.Trim('"'));
                        }

                        if (app.GetValue("DisplayIcon") is string icon && Path.GetDirectoryName(icon.Trim('"').Split(',')[0]) is { Length: > 0 } dir)
                        {
                            found.Add(dir);
                        }
                    }
                }
                catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
                {
                }
            }
        }

        return found;
    }

    /// <summary>The content folder under an install folder: the one whose maps folder holds the maps*.d2p files.</summary>
    private static string? FindContent(string root)
    {
        try
        {
            if (!Directory.Exists(root))
            {
                return null;
            }

            foreach (var candidate in new[] { Path.Combine(root, "Client", "content"), Path.Combine(root, "content") })
            {
                if (HasMaps(candidate))
                {
                    return candidate;
                }
            }

            // Another layout: look a few levels down.
            var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 4, IgnoreInaccessible = true };
            return Directory.EnumerateDirectories(root, "maps", options).Select(Path.GetDirectoryName).FirstOrDefault(c => c is not null && HasMaps(c));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool HasMaps(string content)
    {
        var maps = Path.Combine(content, "maps");
        return Directory.Exists(maps) && Directory.EnumerateFiles(maps, "maps*.d2p").Any();
    }
}
