"""SpBot's single interface, served on this PC for testing (the future app shell will do the same in C#).

    python dev/serve.py            -> http://localhost:5190

- web/ is served as it is (the same page as the website);
- /local.js tells the page it runs on this PC and which relays to read (Alea on 5050, Zia on 5052, Auralis on 5054);
- /relay/<port>/<path> is passed to the relay on that port, so the page and the relays share one address
  (no change needed in the relays). Only the relay ports are passed, and only to localhost.
"""
import http.server
import os
import sys
import urllib.error
import urllib.request

ROOT = os.path.join(os.path.dirname(os.path.abspath(__file__)), '..', 'web')
PORT = int(os.environ.get('SPBOT_PORT', '5190'))
RELAYS = {5050: 'Alea', 5052: 'Zia', 5054: 'Auralis'}
LOCAL_JS = ('window.SPBOT_LOCAL = { relays: ['
            + ', '.join(f"{{ port: {p}, name: 'Relais {n}' }}" for p, n in RELAYS.items())
            + '] };\n').encode()


class Handler(http.server.SimpleHTTPRequestHandler):
    def __init__(self, *args, **kwargs):
        super().__init__(*args, directory=ROOT, **kwargs)

    def end_headers(self):
        self.send_header('Cache-Control', 'no-store')
        super().end_headers()

    def log_message(self, *args):
        pass

    def relay(self, method):
        parts = self.path.split('/', 3)  # ['', 'relay', '5050', 'api/bots?bot=..']
        try:
            port = int(parts[2])
        except (IndexError, ValueError):
            port = 0
        if port not in RELAYS:
            self.send_error(404)
            return
        body = None
        if method == 'POST':
            body = self.rfile.read(int(self.headers.get('Content-Length') or 0))
        request = urllib.request.Request(f'http://localhost:{port}/' + (parts[3] if len(parts) > 3 else ''), data=body, method=method)
        if body is not None:
            request.add_header('Content-Type', 'application/json')
        try:
            with urllib.request.urlopen(request, timeout=5) as answer:
                data, status, kind = answer.read(), answer.status, answer.headers.get('Content-Type', 'application/json')
        except urllib.error.HTTPError as e:
            data, status, kind = e.read(), e.code, e.headers.get('Content-Type', 'text/plain')
        except (urllib.error.URLError, TimeoutError, ConnectionError):
            self.send_error(502, 'relay off')
            return
        self.send_response(status)
        self.send_header('Content-Type', kind)
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def do_GET(self):
        if self.path.startswith('/relay/'):
            return self.relay('GET')
        if self.path.split('?')[0] == '/local.js':
            self.send_response(200)
            self.send_header('Content-Type', 'text/javascript')
            self.send_header('Content-Length', str(len(LOCAL_JS)))
            self.end_headers()
            self.wfile.write(LOCAL_JS)
            return
        return super().do_GET()

    def do_POST(self):
        if self.path.startswith('/relay/'):
            return self.relay('POST')
        self.send_error(405)


if __name__ == '__main__':
    server = http.server.ThreadingHTTPServer(('127.0.0.1', PORT), Handler)
    print(f'SpBot (test) : http://localhost:{PORT}', file=sys.stderr)
    server.serve_forever()
