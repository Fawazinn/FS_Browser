# FS Browser manual security checklist (local mock pages only)

Start: `python tests/serve.py`, launch FS Browser, open `http://localhost:8080/`.
Fill **Actual** and **Pass/Fail** yourself; leave blank if not run.

| ID | Steps | Expected | Actual | Pass/Fail |
|---|---|---|---|---|
| T1 | Open /frames. Read the top page text; watch app | Page says hostObjects `undefined`; malformed messages posted; app doesn't crash; zoom badge unchanged | | |
| T1b | Same page: iframe (127.0.0.1) posts dpr 4.5 | Zoom badge does NOT change to ~450% | | |
| T3 | Open /schemes, click every link | file/data/ms-msdt/edge links do nothing; control link works. (`javascript:` link runs the page's OWN script in its own origin, like every browser: expected, not a failure) | | |
| T3b | Type `javascript:alert(1)` and `edge://settings` in address bar | Becomes a search / no script runs | | |
| T4 | Open `https://localhost:8443/` | Blocked, no way to click through | | |
| T4b | Open `http://xn--pple-43d.com/` (Cyrillic+Latin) | "Suspicious site blocked" screen | | |
| T4c | Open `https://xn--80ak6aa92e.com/` (all-Cyrillic "аррӏе"-style) | Blocked; and a normal IDN such as `https://münchen.de` loads | | |
| T5 | Settings → HTTPS-only on; open `http://example.com` (real site, read-only browse is fine) | Upgraded to https; fallback shown/known (F11 open) | | |
| T7 | On /: click the .exe download | Normal WebView2 download item (Defender/SmartScreen may prompt); console says .exe requested | | |
| T8 | Click the small.mp4 download (fast downloads ON) | Console line `[8081 other-host] ... Cookie header = None` | | |
| T9 | Close app; edit `%LOCALAPPDATA%\FSBrowser\settings.json` | File is binary (starts `FSB1`), not readable JSON | | |
| T9b | Replace it with plaintext JSON having `"HomeUrl":"javascript:alert(1)"`, `"CustomDohUrl":"http://x"`, start app | Home resets to default; DoH custom cleared; file re-encrypted | | |
| T10 | Open any site asking camera/location | Prompt appears; permission can be revoked | | |
| T11 | Search `%LOCALAPPDATA%\FSBrowser` and `%TEMP%` for `SECRET123` or a test password (don't use a real one) | Only inside Chromium's encrypted profile files | | |
| T12 | Back up profile, then update/repair WebView2 runtime with app open | Graceful behavior (F16 open) | | |
| T13 | Settings → clear data; uninstall via installer | Document what remains in `%LOCALAPPDATA%\FSBrowser` | | |
