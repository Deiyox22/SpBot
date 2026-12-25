using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using Microsoft.Win32;

// Installer-SpBot.exe: puts SpBot in %LOCALAPPDATA%\SpBot (no administrator needed), adds the shortcuts and the entry of "Installed apps".
// The same file is also published as Installer-A2B.exe: an old A2B that updates itself runs it, and gets SpBot. A2B's folder is left as it
// is (a backup); SpBot takes its characters, settings and history at its first start (Relays.TakeA2BData), and A2B's shortcuts go.
// Arguments, for tests: /dir <folder> installs there, /quiet asks nothing, /noshortcuts adds no shortcut and no "Installed apps" entry.
// The app's own update (Updater.cs) adds /wait <process id> (waits for that app to close) and /relaunch (starts SpBot, shows errors).
internal static class Program
{
    private const string Title = "SpBot";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\SpBot";

    /// <summary>Files the bot keeps learning: an update keeps the user's copy.</summary>
    private static readonly HashSet<string> Learned = new(StringComparer.OrdinalIgnoreCase) { "learned.json", "map-links.json", "ground.json", "calibration.json", "harvest-learned.json", "exit-doors.json", "monster-hits.json", "npc-maps.json", "npc-dungeons.json" };

    [STAThread]
    private static int Main(string[] args)
    {
        var quiet = args.Contains("/quiet", StringComparer.OrdinalIgnoreCase);
        var shortcuts = !args.Contains("/noshortcuts", StringComparer.OrdinalIgnoreCase);
        var relaunch = args.Contains("/relaunch", StringComparer.OrdinalIgnoreCase);
        var at = Array.FindIndex(args, a => a.Equals("/dir", StringComparison.OrdinalIgnoreCase));
        var dir = at >= 0 && at + 1 < args.Length
            ? Path.GetFullPath(args[at + 1])
            : Home;
        // The app's folder comes with a "\" at its end (AppContext.BaseDirectory): kept, no file of the package was seen as inside the
        // folder, so nothing was replaced and the update was offered again and again.
        dir = Path.TrimEndingDirectorySeparator(dir);

        // SpBot's own update gives its engine folder; an old A2B gives its own folder: SpBot goes beside it, never into it.
        if (Path.GetFileName(dir).Equals("engine", StringComparison.OrdinalIgnoreCase) && File.Exists(Path.Combine(Path.GetDirectoryName(dir)!, "SpBot.App.exe")))
        {
            dir = Path.GetDirectoryName(dir)!;
        }
        else if (File.Exists(Path.Combine(dir, "A2B.App.exe")))
        {
            dir = Path.Combine(Path.GetDirectoryName(dir)!, "SpBot");
        }

        _log = Path.Combine(dir, "engine", "logs", "update.log");
        Log($"installer started ({string.Join(' ', args)})");

        var waitAt = Array.FindIndex(args, a => a.Equals("/wait", StringComparison.OrdinalIgnoreCase));
        if (waitAt >= 0 && waitAt + 1 < args.Length && int.TryParse(args[waitAt + 1], out var pid))
        {
            // The app closes by itself (it stops its relay and gives Alea its server back): give it the time.
            try
            {
                using var app = Process.GetProcessById(pid);
                Log(app.WaitForExit(30_000) ? "the app closed" : "the app still open after 30 s: it is closed by force");
            }
            catch (ArgumentException)
            {
            }
        }

        try
        {
            using var payload = typeof(Program).Assembly.GetManifestResourceStream("payload.zip");
            if (payload is null)
            {
                Log("failed: this installer holds no package");
                return Fail(quiet && !relaunch, "Cet installateur est vide (le paquet n'a pas été inclus).");
            }

            var update = File.Exists(Path.Combine(dir, "SpBot.App.exe"));
            if (!quiet && !Ask(
                    (update ? "Mettre à jour SpBot dans :\n" : "Installer SpBot dans :\n") + dir + "\n\n"
                    + "Attention : utiliser un bot est contraire aux règles des serveurs, ton compte peut être banni.\n\nContinuer ?"))
            {
                return 1;
            }

            if (!CloseRunning(quiet, dir))
            {
                return 1;
            }

            var count = Extract(payload, dir);
            var version = Path.Combine(dir, "engine", "version.txt");
            Log($"{count} files installed, version {(File.Exists(version) ? File.ReadAllText(version).Trim() : "unknown")}");
            WriteUninstaller(dir);
            if (shortcuts)
            {
                // SpBot is installed: a shortcut Windows refuses (protected Desktop folder...) must not keep it from starting again.
                try
                {
                    Register(dir);
                    MakeShortcuts(dir);
                }
                catch (Exception e)
                {
                    Log($"shortcuts not made: {e.GetType().Name} {e.Message}");
                }
            }

            // RetroZia and MultiZia need a certificate on this PC (limited to their server); Windows asks for its own confirmation. SpBot's menu can do it later too.
            if (!quiet && !A2B.App.ZiaCertificate.Installed()
                && Ask("Joues-tu à RetroZia ou MultiZia ?\n\nSi oui, SpBot ajoute un petit certificat sur ce PC, valable seulement pour auth.ziagames.net. Windows te demandera de confirmer : réponds Oui.\n\nTu pourras aussi le faire plus tard dans SpBot."))
            {
                var why = A2B.App.ZiaCertificate.Install();
                Log("certificate: " + (why ?? "installed"));
                if (why is not null)
                {
                    Fail(false, "Le certificat n'a pas été ajouté : " + why + "\n\nTu peux réessayer dans SpBot. Le reste est bien installé.");
                }
            }

            if (relaunch || !quiet && Ask("SpBot est installé.\n\nRaccourcis : Bureau et menu Démarrer.\nLance SpBot AVANT le jeu.\n\nLancer SpBot maintenant ?"))
            {
                Process.Start(new ProcessStartInfo(Path.Combine(dir, "SpBot.App.exe")) { WorkingDirectory = dir, UseShellExecute = true });
                Log("SpBot started");
            }

            return 0;
        }
        catch (Exception ex)
        {
            // Whatever the reason: without a message SpBot would just close and never come back.
            Log($"failed: {ex.GetType().Name} {ex.Message}");
            return Fail(quiet && !relaunch, "L'installation de SpBot a échoué :\n" + ex.Message + "\n\nDossier : " + dir
                + "\n\nFerme SpBot (et A2B), vérifie que ton antivirus n'a rien bloqué, puis relance l'installateur. Il se télécharge ici :\nhttps://github.com/Deiyox22/A2B/releases/latest/download/Installer-SpBot.exe"
                + "\n\nSi cela recommence, envoie le fichier " + _log + ".");
        }
    }

    private static string? _log;

    private static string Home => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpBot");

    /// <summary>The programs that hold the bot's files or ports: SpBot, and an old A2B (its relays use the same ports).</summary>
    private static IEnumerable<Process> Ours() =>
        new[] { "SpBot.App", "A2B.App", "A2B.Relay", "A2B.Auralis" }.SelectMany(Process.GetProcessesByName);

    /// <summary>Notes each step in the install's engine\logs\update.log (the app notes its own there), so a failed update can be understood.</summary>
    private static void Log(string line)
    {
        try
        {
            if (_log is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_log)!);
                File.AppendAllText(_log, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} setup: {line}{Environment.NewLine}");
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>SpBot and an installed A2B must be closed: their files are in use, their relays hold the ports, and they put the hosts file back when they close.</summary>
    private static bool CloseRunning(bool quiet, string dir)
    {
        // The copies installed here and the A2B installed beside (another copy, run from elsewhere, is left alone).
        var running = Ours().Where(p => InFolder(p, dir) || InFolder(p, OldA2B(dir))).ToList();
        if (running.Count == 0)
        {
            return true;
        }

        if (!quiet && !Ask("SpBot ou A2B est ouvert. Le fermer pour continuer ?"))
        {
            return false;
        }

        Log($"closed by force: {string.Join(", ", running.Select(p => p.ProcessName))}");
        KillRunning(dir);
        return true;
    }

    /// <summary>The A2B installed beside SpBot (%LOCALAPPDATA%\A2B), whose data SpBot takes at its first start.</summary>
    private static string OldA2B(string dir) => Path.Combine(Path.GetDirectoryName(dir)!, "A2B");

    /// <summary>Closes by force what still runs from the install folder or the old A2B (left open, its relays).</summary>
    private static void KillRunning(string dir)
    {
        // The relays are started again when they stop, as long as these are there.
        var logs = Path.Combine(dir, "engine", "logs");
        foreach (var mark in Directory.Exists(logs) ? Directory.GetFiles(logs, "relais-*.on") : [])
        {
            File.Delete(mark);
        }

        foreach (var process in Ours().Where(p => InFolder(p, dir) || InFolder(p, OldA2B(dir))))
        {
            try
            {
                process.Kill(true);
                process.WaitForExit(5000);
            }
            catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
            }
        }
    }

    private static bool InFolder(Process process, string dir)
    {
        try
        {
            return process.MainModule?.FileName is { } file && file.StartsWith(dir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    /// <summary>Puts the package's files in the install folder; gives how many.</summary>
    private static int Extract(Stream payload, string dir)
    {
        var count = 0;
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read);
        foreach (var entry in zip.Entries)
        {
            // The package holds one folder, SpBot\: its content goes into the install folder.
            var name = entry.FullName.Replace('\\', '/');
            var slash = name.IndexOf('/');
            var relative = slash >= 0 ? name[(slash + 1)..] : name;
            if (relative.Length == 0)
            {
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(dir, relative));
            if (!target.StartsWith(Path.GetFullPath(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Fichier du paquet hors du dossier de SpBot : " + relative);
            }

            if (relative.EndsWith('/'))
            {
                Directory.CreateDirectory(target);
                continue;
            }

            if (relative.StartsWith("engine/data/", StringComparison.OrdinalIgnoreCase) && Learned.Contains(Path.GetFileName(relative)) && File.Exists(target))
            {
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);

            // A file may stay locked a few seconds after SpBot closed (its relay, an antivirus scan): tried again for 20 seconds.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    entry.ExtractToFile(target, true);
                    count++;
                    break;
                }
                catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && attempt < 20)
                {
                    if (attempt == 1)
                    {
                        Log($"{relative} in use, waiting: {e.Message}");
                        KillRunning(dir);
                    }

                    Thread.Sleep(1000);
                }
            }
        }

        Directory.CreateDirectory(Path.Combine(dir, "engine", "logs"));
        return count;
    }

    /// <summary>Desinstaller.ps1: run by "Installed apps". It gives the games their real servers back, then removes SpBot.</summary>
    private static void WriteUninstaller(string dir)
    {
        var script = """
            Add-Type -AssemblyName PresentationFramework
            $dir = $PSScriptRoot
            $answer = [System.Windows.MessageBox]::Show("Désinstaller SpBot ?`n`nTes réglages et ton historique seront aussi supprimés.", 'SpBot', 'YesNo', 'Question')
            if ($answer -ne 'Yes') { exit 1 }
            # The relays are started again when they stop, as long as these are there; SpBot no longer starts with Windows.
            Remove-Item "$dir\engine\logs\relais-*.on" -ErrorAction SilentlyContinue
            Remove-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name SpBot -ErrorAction SilentlyContinue
            Get-Process SpBot.App, A2B.Relay -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dir\*" } | Stop-Process -Force
            # The games talk to their real servers again.
            $hosts = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
            try {
                $lines = Get-Content $hosts -ErrorAction Stop
                $kept = $lines | Where-Object { $_ -notmatch '^\s*#?\s*127\.0\.0\.1\s+(game\.aleaonline\.com|auth\.ziagames\.net|jeu\.play-auralis\.com)' }
                if ($kept.Count -ne $lines.Count) { Set-Content $hosts $kept -Encoding ASCII; ipconfig /flushdns | Out-Null }
            } catch { }
            foreach ($link in @([Environment]::GetFolderPath('Desktop'), [Environment]::GetFolderPath('Programs'))) {
                Remove-Item (Join-Path $link 'SpBot.lnk') -ErrorAction SilentlyContinue
            }
            # The certificate made for auth.ziagames.net, and its key (Windows asks to confirm).
            Get-ChildItem Cert:\CurrentUser\Root, Cert:\CurrentUser\My | Where-Object { $_.Subject -in 'CN=A2B pour auth.ziagames.net, O=A2B', 'CN=auth.ziagames.net, O=A2B' } | Remove-Item -ErrorAction SilentlyContinue
            certutil -user -csp 'Microsoft Software Key Storage Provider' -delkey 'A2B RetroZia' 2>$null | Out-Null
            Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\SpBot' -Recurse -ErrorAction SilentlyContinue
            Set-Location $env:TEMP
            # The folder is removed once this script has ended.
            Start-Process cmd.exe -ArgumentList "/c timeout /t 5 >nul & rmdir /s /q `"$dir`"" -WindowStyle Hidden
            [System.Windows.MessageBox]::Show('SpBot est désinstallé.', 'SpBot') | Out-Null
            """;
        File.WriteAllText(Path.Combine(dir, "Desinstaller.ps1"), script, new System.Text.UTF8Encoding(true));
    }

    private static void Register(string dir)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        var exe = Path.Combine(dir, "SpBot.App.exe");
        key.SetValue("DisplayName", "SpBot");
        key.SetValue("DisplayIcon", exe);
        key.SetValue("Publisher", "SpBot");
        key.SetValue("DisplayVersion", File.GetLastWriteTime(exe).ToString("yyyy.MM.dd"));
        key.SetValue("InstallLocation", dir);
        key.SetValue("UninstallString", $"powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{Path.Combine(dir, "Desinstaller.ps1")}\"");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) / 1024), RegistryValueKind.DWord);
    }

    private static void MakeShortcuts(string dir)
    {
        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return;
        }

        dynamic shell = Activator.CreateInstance(shellType)!;
        foreach (var folder in new[] { Environment.SpecialFolder.Desktop, Environment.SpecialFolder.Programs })
        {
            dynamic link = shell.CreateShortcut(Path.Combine(Environment.GetFolderPath(folder), "SpBot.lnk"));
            link.TargetPath = Path.Combine(dir, "SpBot.App.exe");
            link.WorkingDirectory = dir;
            link.IconLocation = Path.Combine(dir, "SpBot.App.exe") + ",0";
            link.Description = "SpBot, bot pour serveurs privés";
            link.Save();

            // A2B's shortcut would start the old app (its relays take SpBot's ports): it goes. Its folder stays, as a backup.
            var old = Path.Combine(Environment.GetFolderPath(folder), "A2B.lnk");
            if (File.Exists(old) && ((string)shell.CreateShortcut(old).TargetPath).StartsWith(OldA2B(dir) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(old);
            }
        }
    }

    private static int Fail(bool quiet, string message)
    {
        if (quiet)
        {
            Console.Error.WriteLine(message);
        }
        else
        {
            MessageBoxW(IntPtr.Zero, message, Title, 0x10 | 0x10000 | 0x40000); // in front of the other windows
        }

        return 2;
    }

    private static bool Ask(string question) => MessageBoxW(IntPtr.Zero, question, Title, 0x04 | 0x20) == 6;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);
}
