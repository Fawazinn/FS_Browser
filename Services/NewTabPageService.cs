using System.Net;
using System.Text;

namespace FSBrowser.Services;

/// <summary>A site shown as a tile on the New Tab page.</summary>
public sealed record NewTabTile(string Title, string Url);

/// <summary>
/// Generates the New Tab start page: recently visited sites as animated tiles. Tiles use a
/// coloured initial instead of a fetched favicon, so no site list is ever sent to a third party.
/// Typing anywhere on the page hands off to the address bar (which has suggestions).
/// </summary>
public static class NewTabPageService
{
    public const string NewTabUrl = "about:blank";

    /// <summary>
    /// Legacy New Tab search target (reserved .invalid host). Still handled by the browser so an
    /// older New Tab page left open keeps working.
    /// </summary>
    public const string SearchActionUrl = "https://fs-newtab.invalid/search";

    private static readonly string[] TileColors =
    {
        "#4cc2ff", "#7f77dd", "#1d9e75", "#d85a30", "#d4537e", "#ba7517", "#378add", "#639922"
    };

    public static string BuildHtml(IReadOnlyList<NewTabTile>? tiles = null)
    {
        tiles ??= Array.Empty<NewTabTile>();
        var grid = new StringBuilder();
        for (int i = 0; i < tiles.Count; i++)
        {
            NewTabTile t = tiles[i];
            if (!Uri.TryCreate(t.Url, UriKind.Absolute, out Uri? u) ||
                (u.Scheme != Uri.UriSchemeHttps && u.Scheme != Uri.UriSchemeHttp))
            {
                continue;
            }

            string host = u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
            string title = string.IsNullOrWhiteSpace(t.Title) ? host : t.Title.Trim();
            string letter = host.Length > 0 ? char.ToUpperInvariant(host[0]).ToString() : "?";
            string color = TileColors[(int)((uint)host.GetHashCode(StringComparison.OrdinalIgnoreCase) % TileColors.Length)];

            grid.Append("<a class=\"tile\" style=\"--i:").Append(i).Append("\" href=\"")
                .Append(WebUtility.HtmlEncode(u.AbsoluteUri)).Append("\" title=\"")
                .Append(WebUtility.HtmlEncode(title)).Append("\">")
                .Append("<span class=\"ic\" style=\"--c:").Append(color).Append("\">")
                .Append(WebUtility.HtmlEncode(letter)).Append("</span>")
                .Append("<span class=\"nm\">").Append(WebUtility.HtmlEncode(title)).Append("</span>")
                .Append("<span class=\"hs\">").Append(WebUtility.HtmlEncode(host)).Append("</span>")
                .Append("<button class=\"rm\" data-host=\"").Append(WebUtility.HtmlEncode(u.Host))
                .Append("\" title=\"Remove\" aria-label=\"Remove ").Append(WebUtility.HtmlEncode(host)).Append("\">&#x2715;</button>")
                .Append("</a>");
        }

        string body = grid.Length > 0
            ? $"<div class=\"grid\">{grid}</div>"
            : "<p class=\"empty\">Sites you visit will appear here.</p>";

        return Template.Replace("{{TILES}}", body);
    }

    private const string Template = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'" />
          <title>New Tab</title>
          <style>
            :root { color-scheme: dark; --bg: #0d0e11; --fg: #eef0f4; --muted: #7d8493; --line: rgba(255,255,255,.08); --fill: rgba(255,255,255,.04); }
            * { box-sizing: border-box; }
            html { background: var(--bg); height: 100%; overflow: hidden; }
            body {
              margin: 0; height: 100%; overflow: hidden; color: var(--fg);
              font-family: "Segoe UI Variable Text", "Segoe UI", system-ui, sans-serif;
              display: flex; flex-direction: column; align-items: center; justify-content: center;
              padding: 24px 20px 72px;
              background: radial-gradient(60% 45% at 50% 38%, rgba(76,194,255,.07), transparent 70%), var(--bg);
            }
            main { width: 100%; max-width: 720px; }
            .brand { text-align: center; font-size: 34px; font-weight: 300; letter-spacing: .02em; margin: 0 0 36px;
                     animation: rise .45s cubic-bezier(.2,0,0,1) both; }
            .brand b { font-weight: 600; }
            .grid { display: grid; grid-template-columns: repeat(4, minmax(0, 1fr)); gap: 14px; }
            .tile {
              display: flex; flex-direction: column; align-items: center; gap: 8px; padding: 18px 10px 14px;
              border-radius: 16px; background: var(--fill); border: 1px solid var(--line);
              color: inherit; text-decoration: none; min-width: 0;
              animation: rise .42s cubic-bezier(.2,0,0,1) both; animation-delay: calc(var(--i) * 45ms + 80ms);
              transition: transform .18s cubic-bezier(.2,0,0,1), background .18s, border-color .18s;
            }
            .tile:hover { transform: translateY(-3px); background: rgba(255,255,255,.07); border-color: rgba(255,255,255,.14); }
            .tile:active { transform: translateY(-1px) scale(.98); }
            .ic {
              width: 44px; height: 44px; border-radius: 14px; display: grid; place-items: center;
              font-size: 19px; font-weight: 600; color: var(--c);
              background: color-mix(in srgb, var(--c) 16%, transparent);
              transition: transform .18s cubic-bezier(.2,0,0,1);
            }
            .tile:hover .ic { transform: scale(1.06); }
            .tile { position: relative; }
            .rm {
              position: absolute; top: 6px; right: 6px; width: 22px; height: 22px; border-radius: 11px;
              border: 0; background: rgba(255,255,255,.08); color: var(--muted); font-size: 10px; cursor: pointer;
              opacity: 0; transform: scale(.85); transition: opacity .15s, transform .15s, background .15s, color .15s;
            }
            .tile:hover .rm, .rm:focus-visible { opacity: 1; transform: none; }
            .rm:hover { background: rgba(255,255,255,.16); color: var(--fg); }
            .tile.out { animation: out .2s cubic-bezier(.4,0,1,1) forwards; pointer-events: none; }
            @keyframes out { to { opacity: 0; transform: scale(.9); } }
            .nm, .hs { max-width: 100%; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
            .nm { font-size: 13px; }
            .hs { font-size: 11px; color: var(--muted); margin-top: -4px; }
            .empty { text-align: center; color: var(--muted); font-size: 13px; animation: rise .4s .1s both; }
            .hint { text-align: center; color: #4f5560; font-size: 12px; margin-top: 28px; animation: rise .4s .4s both; }
            .credit { position: fixed; bottom: 22px; left: 0; right: 0; text-align: center; font-size: 11px; letter-spacing: .04em; color: #4f5560; }
            @keyframes rise { from { opacity: 0; transform: translateY(10px) scale(.98); } to { opacity: 1; transform: none; } }
            @media (max-width: 560px) { .grid { grid-template-columns: repeat(2, minmax(0, 1fr)); } }
            @media (prefers-reduced-motion: reduce) { .brand, .tile, .empty, .hint { animation: none; } .tile, .ic { transition: none; } }
          </style>
        </head>
        <body>
          <main>
            <h1 class="brand"><b>FS</b> Browser</h1>
            {{TILES}}
          </main>
          <div class="credit">FS Browser by Fawaz</div>
          <script>
            // ✕ on a tile: remove it (remembered by the browser), fading it out.
            document.addEventListener('click', (e) => {
              const b = e.target.closest('.rm');
              if (!b) return;
              e.preventDefault(); e.stopPropagation();
              const tile = b.closest('.tile');
              try { chrome.webview.postMessage({ t: 'ntp', a: 'remove', h: b.dataset.host }); } catch (err) {}
              tile.classList.add('out');
              tile.addEventListener('animationend', () => {
                tile.remove();
                if (!document.querySelector('.tile')) {
                  const g = document.querySelector('.grid');
                  if (g) g.outerHTML = '<p class="empty">Sites you visit will appear here.</p>';
                }
              }, { once: true });
            });
            // Typing anywhere hands off to the address bar, which has suggestions.
            document.addEventListener('keydown', (e) => {
              if (e.ctrlKey || e.altKey || e.metaKey || e.key.length !== 1) return;
              e.preventDefault();
              try { chrome.webview.postMessage({ t: 'ntp', a: 'type', k: e.key }); } catch (err) {}
            });
          </script>
        </body>
        </html>
        """;
}
