using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;

namespace A2B.App;

/// <summary>
/// Updates an installed SpBot from the GitHub releases (github.com/Deiyox22/A2B): the package holds its release name in engine\version.txt
/// (Creer-paquet.ps1 writes it), and a newer release's Installer-SpBot.exe installs over it, then starts SpBot again. The same
/// releases hold Installer-A2B.exe, the same installer under its old name, so an old A2B updates into SpBot.
/// A copy run from the source code never updates; a package without a (readable) version.txt is offered the latest release.
/// </summary>
internal static class Updater
{
    private const string Latest = "https://api.github.com/repos/Deiyox22/A2B/releases/latest";

    /// <summary>Where to get A2B by hand, when the update cannot be made.</summary>
    internal const string ByHand = "https://github.com/Deiyox22/A2B/releases/latest/download/Installer-SpBot.exe";

    /// <summary>A silent connection is given up after this long.</summary>
    internal static TimeSpan Stall { get; set; } = TimeSpan.FromSeconds(30);

    /// <param name="Size">The installer's size in bytes, 0 when GitHub does not give it.</param>
    /// <param name="Sha256">Its SHA-256 in hexadecimal, null when GitHub does not give it.</param>
    internal sealed record Release(string Tag, string Installer, long Size = 0, string? Sha256 = null);

    /// <summary>The version of a package that does not say its own: older than any release.</summary>
    internal static readonly Version Unknown = new(0, 0);

    internal static bool FromSource(string root) => Directory.Exists(Path.Combine(root, "src", "A2B.Relay"));

    /// <summary>The version of this copy (v2026.12.11, v2026.12.11.2 ...), <see cref="Unknown"/>, or null when it runs from the source code.</summary>
    internal static Version? Installed(string root)
    {
        if (FromSource(root))
        {
            return null;
        }

        try
        {
            var file = Path.Combine(root, "version.txt");
            return (File.Exists(file) ? Parse(File.ReadAllText(file)) : null) ?? Unknown;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return Unknown;
        }
    }

    /// <summary>Why A2B cannot write in its folder (unzipped in Program Files, blocked by an antivirus...), or null when it can.</summary>
    internal static string? CannotWrite(string root)
    {
        try
        {
            var logs = Path.Combine(root, "logs");
            Directory.CreateDirectory(logs);
            foreach (var folder in new[] { root, logs })
            {
                using var probe = new FileStream(Path.Combine(folder, $".test-{Guid.NewGuid():N}"), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return $"SpBot n'a pas le droit d'écrire dans son dossier ({root}). Réinstalle-le avec l'installateur, qui choisit un dossier autorisé : {ByHand}\n({e.Message})";
        }
    }

    /// <summary>What went wrong, for the player.</summary>
    internal static string Explain(Exception e) => e switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } => "GitHub refuse pour l'instant (trop de demandes depuis ta connexion). Réessaie dans une heure.",
        HttpRequestException { StatusCode: { } code } => $"GitHub a répondu par une erreur ({(int)code}). Réessaie plus tard, ou télécharge l'installateur : {ByHand}",
        HttpRequestException => $"GitHub est injoignable : vérifie ta connexion, ton pare-feu ou ton antivirus. ({e.Message})",
        HttpIOException => "Le téléchargement a été coupé : vérifie ta connexion, puis réessaie.",
        TaskCanceledException or TimeoutException => "GitHub ne répond plus : vérifie ta connexion, puis réessaie.",
        System.ComponentModel.Win32Exception => $"Windows ou ton antivirus a empêché l'installateur de démarrer. Autorise-le, ou télécharge-le ici : {ByHand}\n({e.Message})",
        _ => e.Message,
    };

    /// <summary>Notes each step of an update in logs/update.log, so an update that does not happen can be understood.</summary>
    internal static void Log(string root, string line)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "logs"));
            File.AppendAllText(Path.Combine(root, "logs", "update.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {line}{Environment.NewLine}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static string? _etag;
    private static string? _lastBody;

    /// <summary>The release last written in update.log: the same answer every three minutes is written once.</summary>
    private static string? _logged;

    private static Version? Parse(string tag) => Version.TryParse(tag.Trim().TrimStart('v', 'V'), out var version) ? version : null;

    private static HttpClient Client()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(5) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("SpBot-updater");
        return client;
    }

    /// <summary>The latest release when it is newer than this copy, else null; with what kept from knowing, for the player.</summary>
    internal static async Task<(Release? Newer, string? Problem)> NewerAsync(string root)
    {
        if (Installed(root) is not { } installed)
        {
            Log(root, "run from the source code: never updates");
            return (null, null);
        }

        try
        {
            using var client = Client();
            client.Timeout = TimeSpan.FromSeconds(15);

            // Asked every few minutes: with the last answer's tag, GitHub answers "unchanged" (304), which its hourly limit does not count.
            using var ask = new HttpRequestMessage(HttpMethod.Get, Latest);
            if (_etag is not null && _lastBody is not null)
            {
                ask.Headers.TryAddWithoutValidation("If-None-Match", _etag);
            }

            using var answer = await client.SendAsync(ask);
            if (answer.StatusCode != HttpStatusCode.NotModified)
            {
                answer.EnsureSuccessStatusCode();
                _lastBody = await answer.Content.ReadAsStringAsync();
                _etag = answer.Headers.ETag?.ToString();
            }

            using var json = JsonDocument.Parse(_lastBody!);
            var tag = json.RootElement.GetProperty("tag_name").GetString() ?? "";
            var release = json.RootElement.GetProperty("assets").EnumerateArray()
                .Where(a => a.GetProperty("name").GetString() == "Installer-SpBot.exe")
                .Select(a => new Release(
                    tag,
                    a.GetProperty("browser_download_url").GetString()!,
                    a.TryGetProperty("size", out var size) ? size.GetInt64() : 0,
                    a.TryGetProperty("digest", out var digest) && digest.GetString() is { } d && d.StartsWith("sha256:", StringComparison.Ordinal) ? d[7..] : null))
                .FirstOrDefault();
            if (Parse(tag) is not { } latest || release is null)
            {
                Log(root, $"latest on GitHub {tag}: {(release is null ? "no Installer-SpBot.exe in it" : "not a version")}");
                return (null, $"La dernière version sur GitHub ({tag}) est incomplète. Réessaie plus tard.");
            }

            var newer = latest > installed;
            if (tag == _logged)
            {
                return (newer ? release : null, null);
            }

            _logged = tag;
            Log(root,$"installed {(installed == Unknown ? "version unknown" : "v" + installed)}, latest on GitHub {tag}: {(newer ? "update offered" : "up to date")}");
            return (newer ? release : null, null);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            Log(root, $"GitHub did not answer: {e.GetType().Name} {e.Message}");
            return (null, e is JsonException or KeyNotFoundException or InvalidOperationException ? "La réponse de GitHub est illisible. Réessaie plus tard." : Explain(e));
        }
    }

    /// <summary>Downloads the installer, then starts it: it waits for A2B to close, installs over <paramref name="root"/> and starts A2B again.</summary>
    /// <param name="progress">Called now and then with the bytes received, the total (0 when unknown) and the bytes per second.</param>
    internal static async Task StartAsync(Release release, string root, Action<long, long, double>? progress = null)
    {
        // Said before the download, and before A2B closes.
        if (CannotWrite(root) is { } blocked)
        {
            throw new IOException(blocked);
        }

        Log(root, $"download of {release.Tag}");
        var folder = Path.Combine(Path.GetTempPath(), "SpBot-update");
        Directory.CreateDirectory(folder);
        var file = Path.Combine(folder, "Installer-SpBot.exe");
        using (var client = Client())
        {
            using var response = await client.GetAsync(release.Installer, HttpCompletionOption.ResponseHeadersRead);
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? release.Size;
            await using var source = await response.Content.ReadAsStreamAsync();
            await using var target = File.Create(file + ".part");
            var buffer = new byte[1 << 16];
            var clock = Stopwatch.StartNew();
            var shown = TimeSpan.Zero;
            long done = 0;
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            while (true)
            {
                // The client's own timeout stops at the headers: without this one, a connection gone silent left the update screen for ever.
                using var silent = new CancellationTokenSource(Stall);
                var read = await source.ReadAsync(buffer, silent.Token);
                if (read == 0)
                {
                    break;
                }

                hash.AppendData(buffer, 0, read);
                await target.WriteAsync(buffer.AsMemory(0, read));
                done += read;
                if (clock.Elapsed - shown > TimeSpan.FromMilliseconds(150) || done == total)
                {
                    shown = clock.Elapsed;
                    progress?.Invoke(done, total, done / Math.Max(0.001, clock.Elapsed.TotalSeconds));
                }
            }

            if ((release.Size > 0 && done != release.Size)
                || (release.Sha256 is { } expected && !expected.Equals(Convert.ToHexString(hash.GetHashAndReset()), StringComparison.OrdinalIgnoreCase)))
            {
                throw new IOException($"Le téléchargement est incomplet ou abîmé ({done} octets sur {release.Size}). Réessaie.");
            }
        }

        File.Move(file + ".part", file, true);
        Log(root, $"{release.Tag} downloaded ({new FileInfo(file).Length / 1024 / 1024} MB): starting the installer");
        var start = new ProcessStartInfo(file) { UseShellExecute = false };
        foreach (var arg in new[] { "/quiet", "/relaunch", "/wait", Environment.ProcessId.ToString(), "/dir", root })
        {
            start.ArgumentList.Add(arg);
        }

        // It waits for A2B to close: if it is already gone, something stopped it (an antivirus), and A2B must stay open to say so.
        using var installer = Process.Start(start) ?? throw new IOException("L'installateur n'a pas démarré.");
        using var early = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await installer.WaitForExitAsync(early.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        throw new IOException($"L'installateur s'est arrêté aussitôt (code {installer.ExitCode}), peut-être bloqué par ton antivirus. Télécharge-le ici : {ByHand}");
    }
}
