namespace FSBrowser.Services;

/// <summary>
/// Generates the branded charcoal &amp; champagne-gold New Tab start page.
/// </summary>
public static class NewTabPageService
{
    public const string NewTabUrl = "about:blank";

    public static string BuildHtml()
    {
        return """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1" />
          <title>New Tab — FS Browser</title>
          <style>
            :root {
              color-scheme: dark;
              --bg: #111215;
              --surface: #1f2229;
              --surface-hover: #272b34;
              --border: #2e333e;
              --gold: #0078d4;
              --gold-muted: #4cc2ff;
              --text: #f2f3f5;
              --muted: #9ba1ae;
            }
            * { box-sizing: border-box; }
            html { background: var(--bg); overflow: hidden; height: 100%; }
            body {
              margin: 0;
              height: 100%;
              overflow: hidden;
              background: radial-gradient(circle at 50% 25%, #1b1e25 0%, var(--bg) 65%);
              color: var(--text);
              font-family: "Segoe UI", system-ui, -apple-system, sans-serif;
              display: flex;
              flex-direction: column;
              align-items: center;
              justify-content: center;
              padding: 32px 20px;
            }
            .brand {
              display: flex;
              align-items: center;
              gap: 12px;
              margin-bottom: 28px;
            }
            .monogram {
              padding: 6px 12px;
              border-radius: 8px;
              background: var(--surface);
              border: 1px solid var(--gold-muted);
              color: var(--gold);
              font-weight: 600;
              font-size: 16px;
              letter-spacing: 0.5px;
            }
            .title {
              font-size: 26px;
              font-weight: 600;
              letter-spacing: -0.3px;
            }
            .search-form {
              width: 100%;
              max-width: 600px;
              display: flex;
              align-items: center;
              background: var(--surface);
              border: 1px solid var(--border);
              border-radius: 12px;
              padding: 6px 8px 6px 16px;
              transition: border-color 0.16s ease, background 0.16s ease;
            }
            .search-form:focus-within {
              border-color: var(--gold-muted);
              background: var(--surface-hover);
            }
            .search-input {
              flex: 1;
              background: transparent;
              border: none;
              outline: none;
              color: var(--text);
              font-size: 15px;
              padding: 8px 0;
            }
            .search-input::placeholder { color: var(--muted); }
            .search-btn {
              background: var(--gold);
              color: #ffffff;
              border: none;
              border-radius: 8px;
              padding: 9px 18px;
              font-weight: 600;
              font-size: 13px;
              cursor: pointer;
              transition: opacity 0.15s ease;
            }
            .search-btn:hover { opacity: 0.9; }
            .shortcuts {
              margin-top: 28px;
              display: flex;
              flex-wrap: wrap;
              gap: 12px;
              justify-content: center;
              max-width: 600px;
            }
            .chip {
              text-decoration: none;
              color: var(--text);
              background: var(--surface);
              border: 1px solid var(--border);
              border-radius: 10px;
              padding: 10px 16px;
              font-size: 13px;
              transition: background 0.15s ease, border-color 0.15s ease;
            }
            .chip:hover {
              background: var(--surface-hover);
              border-color: var(--gold-muted);
            }
            .credit {
              margin-top: 40px;
              font-size: 12px;
              color: #6c7280;
            }
          </style>
        </head>
        <body>
          <div class="brand">
            <div class="monogram">FS</div>
            <div class="title">FS Browser</div>
          </div>
          <form class="search-form" action="https://www.google.com/search" method="get">
            <input type="hidden" name="hl" value="en" />
            <input class="search-input" type="text" name="q" placeholder="Search Google or enter a web address..." autofocus />
            <button class="search-btn" type="submit">Search</button>
          </form>
          <div class="shortcuts">
            <a class="chip" href="https://www.google.com/?hl=en">Google</a>
            <a class="chip" href="https://www.youtube.com/">YouTube</a>
            <a class="chip" href="https://github.com/">GitHub</a>
            <a class="chip" href="https://en.wikipedia.org/">Wikipedia</a>
            <a class="chip" href="https://news.ycombinator.com/">Hacker News</a>
          </div>
          <div class="credit">&copy; 2026 FS Browser by Fawaz</div>
        </body>
        </html>
        """;
    }
}
