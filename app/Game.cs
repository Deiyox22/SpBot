using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;

namespace SpBot.App;

// Copied from the A2B app (GamePage.cs, GameView): the Alea web client, its connection sent to the Alea relay's bridge.
// Its own session folder (%LOCALAPPDATA%\SpBot\game): sign in once in SpBot.
/// <summary>One embedded game: its own WebView, its own session folder, and its own bridge to the relay.</summary>
internal sealed class GameView
{
    private const string ClientUrl = "https://play.aleaonline.com/";

    private const string Script = """
(() => {
  if (window.__a2bInstalled) return;
  window.__a2bInstalled = true;
  const PORT_JEU = '3462';
  const Vrai = window.WebSocket;
  let relaisOuvert = true;
  let suivant = 0;
  const sockets = new Map();
  const versBase64 = (o) => { let t = ''; for (let i = 0; i < o.length; i += 0x8000) t += String.fromCharCode(...o.subarray(i, i + 0x8000)); return btoa(t); };
  const deBase64 = (t) => Uint8Array.from(atob(t), (c) => c.charCodeAt(0));
  const versHote = (m) => window.chrome.webview.postMessage(JSON.stringify(m));
  class SocketA2B extends EventTarget {
constructor(url) {
  super();
  this.url = url; this.binaryType = 'blob'; this.readyState = 0; this.bufferedAmount = 0;
  this.protocol = ''; this.extensions = '';
  this.onopen = this.onmessage = this.onerror = this.onclose = null;
  this.id = ++suivant; sockets.set(this.id, this);
  versHote({ quoi: 'ouvrir', id: this.id, port: PORT_JEU });
}
emettre(type, props = {}) {
  const ev = type === 'message' ? new MessageEvent('message', props) : type === 'close' ? new CloseEvent('close', props) : new Event(type);
  this['on' + type]?.(ev); this.dispatchEvent(ev);
}
send(donnees) {
  if (this.readyState !== 1) throw new DOMException('WebSocket is not open', 'InvalidStateError');
  const o = donnees instanceof ArrayBuffer ? new Uint8Array(donnees) : ArrayBuffer.isView(donnees) ? new Uint8Array(donnees.buffer, donnees.byteOffset, donnees.byteLength) : new TextEncoder().encode(String(donnees));
  versHote({ quoi: 'envoyer', id: this.id, donnees: versBase64(o) });
}
close() { if (this.readyState >= 2) return; this.readyState = 2; versHote({ quoi: 'fermer', id: this.id }); }
recevoir(m) {
  if (m.quoi === 'ouvert' && this.readyState === 0) { this.readyState = 1; this.emettre('open'); }
  else if (m.quoi === 'donnees' && this.readyState === 1) { const o = deBase64(m.donnees); this.emettre('message', { data: this.binaryType === 'arraybuffer' ? o.buffer : new Blob([o]) }); }
  else if (m.quoi === 'erreur') { this.emettre('error'); }
  else if (m.quoi === 'ferme' && this.readyState !== 3) { this.readyState = 3; sockets.delete(this.id); this.emettre('close', { code: m.code ?? 1006, reason: m.raison ?? '', wasClean: m.code === 1000 }); }
}
  }
  for (const [n, v] of Object.entries({ CONNECTING: 0, OPEN: 1, CLOSING: 2, CLOSED: 3 })) { SocketA2B[n] = v; SocketA2B.prototype[n] = v; }
  window.__a2b = (m) => { if (m.quoi === 'relais') { relaisOuvert = m.ouvert; } else { sockets.get(m.id)?.recevoir(m); } };
  const pourLeRelais = (url) => {
try { const u = new URL(String(url), location.href); return relaisOuvert && /\/(alea-bridge\/tcp|play\/tcp)$/.test(u.pathname) && u.searchParams.get('port') === PORT_JEU; }
catch { return false; }
  };
  window.WebSocket = new Proxy(Vrai, { construct(cible, args) { return pourLeRelais(args[0]) ? new SocketA2B(String(args[0])) : new cible(...args); } });
  console.info('[A2B] pont embarqué prêt');
})();
""";

    private static int BridgePort => int.TryParse(Environment.GetEnvironmentVariable("A2B_BRIDGE_PORT"), out var p) ? p : 5051;

    private readonly NativeWebView _web = new();
    private readonly ConcurrentDictionary<int, ClientWebSocket> _conns = new();
    private readonly string _profile;
    private bool _loaded;

    public GameView(int index)
    {
        _profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SpBot", "game", index.ToString(System.Globalization.CultureInfo.InvariantCulture));
        _web.EnvironmentRequested += (_, e) =>
        {
            if (e is WindowsWebView2EnvironmentRequestedEventArgs windows)
            {
                windows.UserDataFolder = _profile;
            }
        };
        _web.NavigationStarted += (_, _) => Inject();
        _web.NavigationCompleted += (_, _) => Inject();
        _web.WebMessageReceived += (_, e) => OnMessage(e.Body ?? string.Empty);
    }

    public Control Surface => _web;

    public void EnsureLoaded()
    {
        if (_loaded)
        {
            return;
        }

        _loaded = true;
        _web.Source = new Uri(ClientUrl);
    }

    private void Inject()
    {
        try
        {
            _ = _web.InvokeScript(Script);
        }
        catch
        {
            // The page is not ready yet: the NavigationCompleted injection takes over.
        }
    }

    private void OnMessage(string body)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch
        {
            return;
        }

        using (doc)
        {
            var root = doc.RootElement;
            var quoi = root.TryGetProperty("quoi", out var q) ? q.GetString() : null;
            var id = root.TryGetProperty("id", out var i) ? i.GetInt32() : 0;
            if (quoi == "ouvrir")
            {
                var port = root.TryGetProperty("port", out var pr) ? pr.GetString() ?? "3462" : "3462";
                _ = OpenAsync(id, port);
            }
            else if (quoi == "envoyer" && _conns.TryGetValue(id, out var ws) && ws.State == WebSocketState.Open)
            {
                var bytes = Convert.FromBase64String(root.TryGetProperty("donnees", out var d) ? d.GetString() ?? string.Empty : string.Empty);
                _ = ws.SendAsync(bytes, WebSocketMessageType.Binary, true, CancellationToken.None);
            }
            else if (quoi == "fermer" && _conns.TryRemove(id, out var closing))
            {
                try
                {
                    _ = closing.CloseAsync(WebSocketCloseStatus.NormalClosure, string.Empty, CancellationToken.None);
                }
                catch
                {
                    // Already closed.
                }
            }
        }
    }

    private async Task OpenAsync(int id, string port)
    {
        var ws = new ClientWebSocket();
        ws.Options.SetRequestHeader("Origin", "https://play.aleaonline.com");
        _conns[id] = ws;
        try
        {
            await ws.ConnectAsync(new Uri($"ws://localhost:{BridgePort}/tcp?port={port}"), CancellationToken.None);
        }
        catch
        {
            _conns.TryRemove(id, out _);
            ToPage(new Dictionary<string, object?> { ["quoi"] = "ferme", ["id"] = id, ["code"] = 1006 });
            return;
        }

        ToPage(new Dictionary<string, object?> { ["quoi"] = "ouvert", ["id"] = id });

        var buffer = new byte[64 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                using var frame = new MemoryStream();
                WebSocketReceiveResult result;
                do
                {
                    result = await ws.ReceiveAsync(buffer, CancellationToken.None);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        break;
                    }

                    frame.Write(buffer, 0, result.Count);
                }
                while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                if (frame.Length > 0)
                {
                    ToPage(new Dictionary<string, object?> { ["quoi"] = "donnees", ["id"] = id, ["donnees"] = Convert.ToBase64String(frame.ToArray()) });
                }
            }
        }
        catch
        {
            // Connection dropped: the page is told below.
        }

        _conns.TryRemove(id, out _);
        ToPage(new Dictionary<string, object?> { ["quoi"] = "ferme", ["id"] = id, ["code"] = 1000 });
    }

    private void ToPage(Dictionary<string, object?> message)
    {
        var json = JsonSerializer.Serialize(message);
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                _ = _web.InvokeScript("window.__a2b(" + json + ")");
            }
            catch
            {
                // The page went away (reload): the page restarts the connection itself.
            }
        });
    }
}
