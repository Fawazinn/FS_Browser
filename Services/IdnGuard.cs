using System.Globalization;

namespace FSBrowser.Services;

/// <summary>
/// Detects IDN homograph hosts: punycode (xn--) labels that decode to a mix of alphabets,
/// or Cyrillic/Greek letters that look like Latin ones. Legitimate single-script IDNs pass.
/// </summary>
public static class IdnGuard
{
    private enum Script { None, Latin, Cyrillic, Greek, Armenian, Other }

    public static bool IsSuspicious(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        string ascii = uri.IdnHost;
        if (!ascii.Contains("xn--", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        string unicode;
        try
        {
            unicode = new IdnMapping().GetUnicode(ascii);
        }
        catch (ArgumentException)
        {
            return true; // malformed punycode
        }

        foreach (string label in unicode.Split('.'))
        {
            if (IsSuspiciousLabel(label))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSuspiciousLabel(string label)
    {
        var scripts = new HashSet<Script>();
        bool hasLatin = false;
        foreach (char c in label)
        {
            if (c < 0x80)
            {
                if (char.IsLetter(c))
                {
                    hasLatin = true;
                    scripts.Add(Script.Latin);
                }

                continue;
            }

            Script s = ScriptOf(c);
            if (s != Script.None)
            {
                scripts.Add(s);
            }
        }

        if (scripts.Count > 1)
        {
            return true; // mixed alphabets within one label
        }

        // Whole-script lookalike: only Cyrillic/Greek/Armenian letters that resemble Latin ones.
        if (!hasLatin && scripts.Count == 1 && scripts.Contains(Script.Cyrillic) && label.All(IsCyrillicLatinLookalike))
        {
            return true;
        }

        return false;
    }

    private static Script ScriptOf(char c) => c switch
    {
        >= 'À' and <= 'ɏ' => Script.Latin,
        >= 'Ͱ' and <= 'Ͽ' => Script.Greek,
        >= 'Ѐ' and <= 'ӿ' => Script.Cyrillic,
        >= '԰' and <= '֏' => Script.Armenian,
        _ when char.IsLetter(c) => Script.Other,
        _ => Script.None
    };

    // а е о р с х у і ј ѕ ԁ ԛ ԝ ɡ — Cyrillic letters visually identical to Latin ones.
    private const string Lookalikes = "аеорсхуіјѕԁԛԝ";

    private static bool IsCyrillicLatinLookalike(char c) =>
        Lookalikes.Contains(c) || c == '-' || char.IsDigit(c);
}
