# FS Browser – Security Audit (Phase 1–4: static review only)

Scope: source review of repo at HEAD + working tree. **No code changed. No tests run. No user data touched.**
Microsoft doc comparison below is from my knowledge of the WebView2 API surface and is **not yet checked against live docs** (no web access used) – items marked "verify".

## Phase 1 – Inventory

| Item | Finding | Evidence |
|---|---|---|
| Web→native channel | One `chrome.webview.postMessage` handler (zoom DPR), injected into every page incl. iframes (script returns early in subframes, but the *bridge exists* in all frames) | MainWindow.Features.cs:97-135 |
| Host objects | Disabled | MainWindow.xaml.cs:233 |
| Script exec | `ExecuteScriptAsync` used by app (line 1987), no page data interpolated – verify | MainWindow.xaml.cs:1987 |
| Profile / data | `%LOCALAPPDATA%\FSBrowser\Profiles\Default\EBWebView` (cookies, Login Data, Local State); `settings.json`, `history.json`, `bookmarks.json`, `threats\*.txt` all plaintext | Services/*.cs |
| Passwords | Engine-managed (Chromium AES-GCM + DPAPI key). App reads Login Data copy into temp file, decrypts in memory for viewer | Services/PasswordStore.cs |
| Update | Manual check of GitHub Releases `latest`, opens release page in default browser. No in-app install | MainWindow.xaml.cs:1708-1745 |
| Installer | Inno Setup, per-user, `PrivilegesRequired=lowest`, no signing configured | installer/FSBrowser.iss |
| Dependencies | Microsoft.Data.Sqlite 8.0.11, Microsoft.WindowsAppSDK 1.6.* (floating), SDK.BuildTools 26100.* | FSBrowser.csproj |
| Runtime | WindowsAppSDK **self-contained**; WebView2 runtime = Evergreen (system) – verify installed/handled | csproj:15 |
| Privilege | Standard user (manifest not inspected for requestedExecutionLevel – verify app.manifest) | |

## Phase 2 – Threat model (summary)
Assumptions: attacker controls web content and network position of a normal user; not kernel/admin-level. Out of scope: malware already running as the user (can read DPAPI-protected data by design), physical access to an unlocked session. FS Browser cannot prevent all attacks.

## Phase 3 – Edge / WebView2 comparison
Categories: 1 = provided & verified, 2 = needs config, 3 = not available, 4 = not verified.

| Feature | Cat | Notes |
|---|---|---|
| SmartScreen for navigation | 4 | `IsReputationCheckingRequired=true` set (xaml.cs:234). Behavior not tested. Docs: setting applies to WebView2 navigations; **verify** |
| SmartScreen download reputation | **2/3** | Native WebView2 downloads: verify. **FastDownload path cancels the WebView2 download and re-downloads via own HttpClient → bypasses it (F1)** |
| Edge "enhanced security"/Super Duper Secure Mode | 3 | Edge-browser feature, not exposed through WebView2 – verify |
| Tracking prevention | 1/2 | `PreferredTrackingPreventionLevel` set from user setting; level mapping not reviewed |
| Secure DNS (DoH) | 2 | Implemented via `--force-fieldtrials` hack (xaml.cs:157-167) – **Chromium-internal, unsupported, may silently stop working**; browser-only, not system-wide. Not verified working |
| Password encryption | 1 (engine) | Chromium AES-GCM + DPAPI. Not Edge's cloud/Windows Hello protections |
| Compromised-password warnings | 3/4 | Edge-account feature; verify |
| Autofill origin restriction | 1 (engine) | Done by Chromium; `FillOnAccountSelect` flag added. Native autofill not implemented, so lookalike-origin risk is the engine's |
| Permissions | 2 | App only observes `PermissionRequested` (Features.cs:66); default engine prompt decides. Revoke via `SetPermissionStateAsync` exists (Features.cs:403) |
| Certificate errors | 4 | No handler, no bypass found. But `IsBuiltInErrorPageEnabled=false` (xaml.cs:236) may suppress the interstitial; need to confirm what user sees |
| Runtime/security updates | 4 | Evergreen runtime updates itself; app has no restart-needed handling (`NewBrowserVersionAvailable` not used) |

Official references to confirm before final: learn.microsoft.com WebView2 → *Security best practices*, `CoreWebView2Settings.IsReputationCheckingRequired`, `CoreWebView2Profile` (tracking prevention, permission state), `CoreWebView2Environment.NewBrowserVersionAvailable`, `CoreWebView2EnvironmentOptions.AdditionalBrowserArguments`.

## Phase 4 – Findings (prioritized)

### HIGH
**F1 – Fast-download path bypasses WebView2 download protections**
- Component: MainWindow.Features.cs:577-636 (`TryBeginFastDownload`), 239-293 (media sniffer)
- Evidence: `args.Cancel = true` then separate HttpClient transfer; no SmartScreen/Defender check besides OS Mark-of-the-Web.
- Impact: malware download from a page SmartScreen would block is fetched anyway; user gets file in Downloads. Windows Defender real-time scan still applies on write, but no reputation block/warning UI.
- Repro: (test plan T7) serve a benign EICAR test file / SmartScreen test URL with `FastDownloads` on vs. off.
- Fix: disable fast downloads for file types executable/script/archive by default, or only run segmented download *after* WebView2 allowed the download (not cancel); at minimum call `IAttachmentExecute`/`IAttachmentExecute::Save` (Windows Attachment Services) on completion so SmartScreen/AV evaluate the file.

**F2 – Cookies forwarded to the secondary downloader across redirects**
- Evidence: Features.cs:604-613 builds `Cookie` header from `GetCookiesAsync(uri)`; FastDownload follows redirects? (not yet reviewed in FastDownload.cs).
- Impact: if HttpClient follows a cross-origin redirect with manual headers, session cookies leak to third party.
- Fix: send cookies only to original host, disable auto-redirect or strip Cookie/Authorization on host change.

### MEDIUM
**F3 – Mark-of-the-Web failure is silent and incomplete** (Features.cs:708-721): `catch {}` swallows errors; ZoneId written only for fast-downloads; ReferrerUrl/HostUrl may contain tokens in URL query. Fix: report failure, strip query strings.

**F4 – Unsupported Chromium fieldtrial switches for DoH** (xaml.cs:157-167). Not weakening security, but fragile and unverified; DoH may silently fall back to system DNS (user thinks protected). Fix: add a runtime check/test, show state honestly, document browser-only scope.

**F5 – Certificate-error UX unverified** (xaml.cs:236). Fix: leave built-in error page enabled for cert errors, or implement `ServerCertificateErrorDetected` returning Cancel + own interstitial; never `Allow`.

**F6 – WebView2 message bridge injected into all frames/origins** (Features.cs:109). Handler validates shape and clamps value, so impact is low today, but sender origin/`frame` is not checked. Fix: check `args.Source` origin == top-level, ignore non-top; keep strict schema.

**F7 – Plaintext local data**: history.json, settings.json, bookmarks.json, threat lists unprotected; `settings.json` controls HomeUrl/DoH template/CustomDohUrl. Another process as the same user can change DoH endpoint or home page. Fix: validate on load (https, allow-list), optionally integrity-HMAC with DPAPI key; document that same-user malware is out of scope.

**F8 – Supply chain / update integrity**: no code signing, installer unsigned, no published hash; WindowsAppSDK floating `1.6.*` version; update is manual (good: no auto-install). Fix: sign exe + installer, publish SHA-256, pin versions, enable NuGet audit (`<NuGetAudit>`), `dotnet list package --vulnerable`.

**F9 – Threat-list feeds fetched over HTTPS without integrity** (ThreatListService.cs:20-82): poisoned/oversized feed could block sites (DoS) or cause memory use; size cap missing. Fix: cap size, sanity-check entries.

### LOW
- **F10** – "edge" scheme allowed in `AllowedSchemes` (NavigationHelper.cs:23-29): restrict to an explicit allow-list (`edge://version` etc.) or drop.
- **F11** – HTTPS-only upgrade only tried once per host (`_httpsUpgradeTried`, xaml.cs:372); after one failure plain HTTP is allowed silently, no warning. Fix: interstitial for HTTP fallback.
- **F12** – Media filename = page title + `m.Extension` (Features.cs:275-289): invalid chars stripped, but reserved names (CON, NUL), trailing dots, and page-controlled extension not validated (e.g. `.exe`/`.lnk`/`.scr`). Fix: allow-list extensions for media.
- **F13** – Exception messages shown in UI (`ex.Message`) – low info leak risk; no log file found (good). Confirm no logging of URLs/cookies: logging grep found none to disk.
- **F14** – Password viewer decrypts all logins to managed `string`s (immutable, GC-resident); uses temp-file copy of Login Data (encrypted, deleted in `finally`). Same-user malware can do this anyway. Fix: require Windows Hello/confirmation before reveal; shorten lifetime.
- **F15** – `Process.Start("explorer.exe", /select,"path")` (xaml.cs:1938) path comes from app-owned item; ok, but quote-injection if filename contains `"` – NTFS forbids it. Informational.
- **F16** – Self-contained WinAppSDK: app must be rebuilt to get WinAppSDK fixes; no runtime-update/restart handling.

### Positives verified in source
- `AreHostObjectsAllowed=false`, DevTools off in Release, no certificate bypass, no `--disable-web-security`/`--ignore-certificate-errors`, top-frame `data:` navigation blocked, new windows go through scheme allow-list, per-user installer, session restore filters URLs, custom DoH must be https.

## Remediation order
1. F1, F2 (download path) → 2. F5 (cert UX) → 3. F6, F7, F10 (hardening of inputs) → 4. F8, F16 (signing, pins, runtime-update handling) → 5. F3, F4, F9, F11, F12, F14.

## Test plan (ALL NOT RUN)
| ID | Test | Expected | Actual | Status |
|---|---|---|---|---|
| T1 | Local page in iframe posts malformed/oversized `chrome.webview.postMessage` | ignored, no crash | – | NOT RUN |
| T2 | Page tries `window.chrome.webview.hostObjects` | undefined | – | NOT RUN |
| T3 | Navigate to `javascript:`, `file:`, `data:`, `ms-msdt:`, `edge://settings` from page/redirect | blocked | – | NOT RUN |
| T4 | Local TLS server with self-signed/expired cert | blocked w/ clear warning | – | NOT RUN |
| T5 | `http://` page with HttpsOnly on/off, upgrade fail | upgrade, then warn | – | NOT RUN |
| T6 | Lookalike origin vs saved login (`examp1e.com`, `example.com.evil.local` via hosts file) | no fill | – | NOT RUN |
| T7 | EICAR/SmartScreen test file, FastDownloads on vs off | same protection both ways | – | NOT RUN (F1 predicts fail) |
| T8 | Cross-host redirect on fast download with cookies | Cookie not sent to 2nd host | – | NOT RUN |
| T9 | Edit settings.json: DoH url → `http://`, HomeUrl → `javascript:` | rejected | – | NOT RUN |
| T10 | Permission prompts (cam/mic/geo/notif) + revoke | prompt, revocable | – | NOT RUN |
| T11 | Grep logs/crash dumps/temp for cookie/password strings | none | – | NOT RUN |
| T12 | Remove WebView2 runtime / update runtime while running | graceful message / restart prompt | – | NOT RUN |
| T13 | Clear data + uninstall | profile folder behavior documented | – | NOT RUN (Inno script has no `[UninstallDelete]`; profile is left behind – to confirm) |

## Residual risks
Same-user malware can read cookies/passwords (DPAPI by design); chromium engine bugs depend on runtime patch level; SmartScreen/DoH/tracking behavior unverified; threat lists are best-effort, not malware protection.

## Next step needed from you
Approve which fixes to implement (suggest F1+F2+F5+F6+F10 first), and I'll also review `FastDownload.cs` redirect behavior and `app.manifest`, then run the safe tests against local mock pages.

## Remediation status (code changed, build succeeds, NOT yet tested at runtime)
| Finding | Change |
|---|---|
| F1 | Fast downloader limited to media/image/PDF; other types use WebView2 download path |
| F2 | FastDownload follows redirects manually; Cookie/Referer dropped on host change; https→http refused |
| F5 | `ServerCertificateErrorDetected` always cancels |
| F6 | Web message accepted only from top-level document origin |
| F7 | history.json/settings.json DPAPI-encrypted; settings validated on load (bookmarks.json still plaintext) |
| F10 | `edge` scheme removed from allow-list |
| New | IDN homograph guard (Services/IdnGuard.cs) reuses blocked-site screen |
| New | HttpsOnly now defaults to true for NEW settings files (existing users keep their saved value) |
| New | Optional "Cookie banners at bottom" CSS-only setting, off by default |
Still open: F3, F4, F8, F9, F11, F12, F14, F16; all Phase 5 tests NOT RUN.
