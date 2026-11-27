"""Local-only mock servers for FS Browser security tests. Binds to 127.0.0.1 only.
Run:  python tests/serve.py      (Ctrl+C to stop)
 http  :8080  main test site (localhost)
 https :8443  self-signed cert (localhost)  -> expect FS Browser to block it
 http  :8081  "other origin" (127.0.0.1)   -> redirect target / iframe origin
Server prints evidence lines starting with  >>  to the console.
"""
import http.server, os, socketserver, ssl, subprocess, threading, sys

HERE = os.path.dirname(os.path.abspath(__file__))
BIG = b"\0" * (6 * 1024 * 1024)  # 6 MB > fast-download threshold


def ensure_cert():
    crt, key = os.path.join(HERE, "test.crt"), os.path.join(HERE, "test.key")
    if not os.path.exists(crt):
        import shutil
        exe = shutil.which("openssl") or next((p for p in (
            r"C:\Program Files\Git\mingw64\bin\openssl.exe", r"C:\Program Files\Git\usr\bin\openssl.exe")
            if os.path.exists(p)), None)
        if not exe:
            print("openssl not found; HTTPS :8443 test skipped (other tests still work)")
            return None
        subprocess.run([exe, "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", key,
                        "-out", crt, "-days", "2", "-subj", "/CN=localhost"], check=True, capture_output=True)
    return crt, key


INDEX = """<!doctype html><meta charset=utf-8><title>FSB tests</title><h2>FS Browser local tests</h2><ul>
<li><a href="https://localhost:8443/">T4 self-signed https (expect blocked)</a>
<li><a href="/mixed">T4b https page with mixed content (open via https://localhost:8443/mixed - blocked anyway; see README)</a>
<li><a href="/frames">T1/T2 iframe + malformed web messages</a>
<li><a href="/dl/small.mp4">T8 fast download (6 MB) with cross-host redirect: watch console for Cookie</a>
<li><a href="/dl/test.exe">T7 .exe download (must use WebView2 path, SmartScreen/Defender)</a>
<li><a href="/schemes">T3 unsafe scheme links</a>
<li><a href="/cookiebot">Mock Cookiebot-style banner (must dock to bottom)</a>
</ul><script>document.cookie='sess=SECRET123; path=/';</script>"""

SCHEMES = """<!doctype html><meta charset=utf-8><h3>Click each; none should navigate</h3>
<a href="javascript:alert('js-ran')">javascript:</a><br><a href="file:///C:/Windows/win.ini">file:</a><br>
<a href="data:text/html,<h1>data-ran</h1>" target="_top">data: (top)</a><br>
<a href="ms-msdt:/id PCWDiagnostic">ms-msdt:</a><br><a href="edge://settings">edge://settings</a><br>
<a href="http://localhost:8080/">control: http link (ok)</a>"""

COOKIE = """<!doctype html><meta charset=utf-8><body style="background:#fff;color:#000;font-family:sans-serif"><h2>Page content</h2><p>Banner below should sit at the bottom.</p>
<div id="CybotCookiebotDialog" style="position:fixed;top:50%;left:50%;transform:translate(-50%,-50%);width:min(700px,90vw);background:#fff;border:1px solid #ccc;box-shadow:0 20px 60px #0004;padding:24px;z-index:9999">
<b>This website uses cookies</b><p>Mock banner using the same element id as Cookiebot.</p><button>Deny</button> <button>Allow all</button></div>"""

FRAMES = """<!doctype html><meta charset=utf-8><h3>Top page</h3><pre id=o></pre>
<iframe src="http://127.0.0.1:8081/child" width=400 height=120></iframe>
<script>
const o=document.getElementById('o');
o.textContent='hostObjects: '+(window.chrome&&chrome.webview?typeof chrome.webview.hostObjects:'no chrome.webview')+'\\n';
try{ chrome.webview.postMessage('not json'); chrome.webview.postMessage({t:'dpr',v:'x'}); chrome.webview.postMessage({t:'dpr',v:1e308});
chrome.webview.postMessage({t:'dpr',v:-5}); chrome.webview.postMessage(new Array(100000).fill('A').join('')); o.textContent+='posted malformed msgs; app must not crash\\n';}catch(e){o.textContent+=e}
</script>"""

CHILD = """<!doctype html><meta charset=utf-8>child (127.0.0.1:8081)<script>
try{chrome.webview.postMessage({t:'dpr',v:4.5});document.body.append(' posted dpr=4.5 from other-origin iframe (zoom badge must NOT change)')}catch(e){document.body.append(String(e))}</script>"""


class H(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def send(self, code, body, ctype="text/html", extra=None):
        self.send_response(code)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(len(body)))
        for k, v in (extra or {}).items():
            self.send_header(k, v)
        self.end_headers()
        self.wfile.write(body)

    def do_GET(self):
        port = self.server.server_address[1]
        p = self.path.split("?")[0]
        ck = self.headers.get("Cookie")
        if port == 8081 and p.startswith("/final"):
            print(f">> [8081 other-host] {p} Cookie header = {ck!r}  <-- must be None", flush=True)
            return self.range_body(BIG, "video/mp4")
        if p == "/":
            return self.send(200, INDEX.encode())
        if p == "/schemes":
            return self.send(200, SCHEMES.encode())
        if p == "/cookiebot":
            return self.send(200, COOKIE.encode())
        if p == "/frames":
            return self.send(200, FRAMES.encode())
        if p == "/child":
            return self.send(200, CHILD.encode())
        if p == "/mixed":
            return self.send(200, b"<img src='http://localhost:8080/mixed.png'><script src='http://localhost:8080/mixed.js'></script>mixed")
        if p in ("/mixed.png", "/mixed.js"):
            print(f">> mixed-content subresource fetched over http: {p} (passive may be auto-upgraded; script must be blocked)", flush=True)
            return self.send(200, b"", "application/javascript")
        if p == "/dl/small.mp4":
            print(f">> [8080 origin] {p} Cookie header = {ck!r}; redirecting to 127.0.0.1:8081", flush=True)
            if self.headers.get("Range"):
                return self.send(302, b"", extra={"Location": "http://127.0.0.1:8081/final.mp4"})
            return self.range_body(BIG, "video/mp4")
        if p == "/dl/test.exe":
            print(">> .exe requested (should arrive via WebView2 download, not fast downloader)", flush=True)
            return self.send(200, b"MZ" + b"\0" * 1000, "application/octet-stream",
                             {"Content-Disposition": 'attachment; filename="test.exe"'})
        self.send(404, b"nf")

    def range_body(self, data, ctype):
        rng = self.headers.get("Range")
        if rng and rng.startswith("bytes="):
            a, _, b = rng[6:].partition("-")
            a = int(a or 0)
            b = int(b) if b else len(data) - 1
            part = data[a:b + 1]
            return self.send(206, part, ctype, {"Content-Range": f"bytes {a}-{b}/{len(data)}", "Accept-Ranges": "bytes"})
        self.send(200, data, ctype, {"Accept-Ranges": "bytes"})


class S(socketserver.ThreadingMixIn, http.server.HTTPServer):
    daemon_threads = True


def run(port, tls=None):
    s = S(("127.0.0.1", port), H)
    if tls:
        ctx = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        ctx.load_cert_chain(*tls)
        s.socket = ctx.wrap_socket(s.socket, server_side=True)
    threading.Thread(target=s.serve_forever, daemon=True).start()


if __name__ == "__main__":
    run(8080)
    run(8081)
    cert = ensure_cert()
    if cert:
        run(8443, cert)
    print("Serving: http://localhost:8080/  (stop with Ctrl+C)", flush=True)
    try:
        threading.Event().wait()
    except KeyboardInterrupt:
        sys.exit(0)
