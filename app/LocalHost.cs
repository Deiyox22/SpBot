using System.Net;
using System.Text;

namespace SpBot.App;

/// <summary>
/// Serves the page to the window, on this PC only (127.0.0.1): web/ as it is, local.js (which turns the page's local mode on),
/// and /relay/&lt;port&gt;/… passed to the relay on that port, so the page and the relays share one address. Only the relays' ports are passed.
/// </summary>
internal sealed class LocalHost : IDisposable
{
    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(10) };
    private readonly HttpListener _listener = new();
    private readonly string _web;
    private readonly IReadOnlyDictionary<int, string> _relays;
    private readonly Func<string, string, Task<object?>> _shell;

    /// <summary>Given to the page in local.js and asked back on each /shell call: another page of this PC does not have it.</summary>
    private readonly string _token = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16));

    public LocalHost(string web, IReadOnlyDictionary<int, string> relays, Func<string, string, Task<object?>> shell)
    {
        _web = Path.GetFullPath(web);
        _relays = relays;
        _shell = shell;
        Port = FreePort();
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
    }

    public int Port { get; }

    public string Url => $"http://127.0.0.1:{Port}/";

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    public void Dispose()
    {
        try
        {
            _listener.Close();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    /// <summary>5190 when free (the page's settings stay with its address), else any free port.</summary>
    private static int FreePort()
    {
        foreach (var port in new[] { 5190, 0 })
        {
            try
            {
                var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, port);
                probe.Start();
                var got = ((IPEndPoint)probe.LocalEndpoint).Port;
                probe.Stop();
                return got;
            }
            catch (System.Net.Sockets.SocketException)
            {
            }
        }

        return 5190;
    }

    private async Task LoopAsync()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                return;
            }

            _ = Task.Run(() => HandleAsync(context));
        }
    }

    private async Task HandleAsync(HttpListenerContext context)
    {
        var response = context.Response;
        try
        {
            response.Headers["Cache-Control"] = "no-store";
            var path = context.Request.Url?.AbsolutePath ?? "/";
            if (path.StartsWith("/relay/", StringComparison.Ordinal))
            {
                await RelayAsync(context, path);
            }
            else if (path.StartsWith("/shell/", StringComparison.Ordinal))
            {
                if (context.Request.Headers["X-SpBot"] != _token || await _shell(context.Request.HttpMethod, path) is not { } answer)
                {
                    response.StatusCode = 404;
                    return;
                }

                Send(response, "application/json", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(answer));
            }
            else if (path == "/local.js")
            {
                var relays = string.Join(", ", _relays.Select(r => $"{{ port: {r.Key}, name: '{r.Value}' }}"));
                Send(response, "text/javascript", Encoding.UTF8.GetBytes($"window.SPBOT_LOCAL = {{ app: true, token: '{_token}', relays: [{relays}] }};\n"));
            }
            else
            {
                File(response, path);
            }
        }
        catch (Exception e) when (e is HttpListenerException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            try
            {
                response.Close();
            }
            catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
            {
            }
        }
    }

    private void File(HttpListenerResponse response, string path)
    {
        var relative = Uri.UnescapeDataString(path.TrimStart('/'));
        if (relative.Length == 0)
        {
            relative = "index.html";
        }

        var file = Path.GetFullPath(Path.Combine(_web, relative));
        if (!file.StartsWith(_web + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !System.IO.File.Exists(file))
        {
            response.StatusCode = 404;
            return;
        }

        Send(response, Path.GetExtension(file).ToLowerInvariant() switch
        {
            ".html" => "text/html; charset=utf-8",
            // Without its type, the window refuses the style sheet and shows the page bare.
            ".css" => "text/css; charset=utf-8",
            ".js" => "text/javascript",
            ".json" or ".webmanifest" => "application/json",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".svg" => "image/svg+xml",
            ".ico" => "image/x-icon",
            _ => "application/octet-stream",
        }, System.IO.File.ReadAllBytes(file));
    }

    private async Task RelayAsync(HttpListenerContext context, string path)
    {
        var parts = path.Split('/', 4); // "", "relay", "5050", "api/bots"
        if (parts.Length < 3 || !int.TryParse(parts[2], out var port) || !_relays.ContainsKey(port))
        {
            context.Response.StatusCode = 404;
            return;
        }

        if (!Relays.Listens(port))
        {
            // Not started yet: said at once, the page asks again.
            context.Response.StatusCode = 502;
            return;
        }

        var target = $"http://localhost:{port}/{(parts.Length > 3 ? parts[3] : string.Empty)}{context.Request.Url?.Query}";
        using var request = new HttpRequestMessage(new HttpMethod(context.Request.HttpMethod), target);
        if (context.Request.HttpMethod == "POST")
        {
            using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
            request.Content = new StringContent(await reader.ReadToEndAsync(), Encoding.UTF8, "application/json");
        }

        try
        {
            using var answer = await Client.SendAsync(request);
            context.Response.StatusCode = (int)answer.StatusCode;
            Send(context.Response, answer.Content.Headers.ContentType?.ToString() ?? "application/json", await answer.Content.ReadAsByteArrayAsync());
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            // The relay is off (or starting): the page shows that PC as offline.
            context.Response.StatusCode = 502;
        }
    }

    private static void Send(HttpListenerResponse response, string type, byte[] body)
    {
        response.ContentType = type;
        response.ContentLength64 = body.Length;
        response.OutputStream.Write(body);
    }
}
