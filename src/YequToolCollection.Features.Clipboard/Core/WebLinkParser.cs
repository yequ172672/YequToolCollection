using System.Text.RegularExpressions;

namespace YequToolCollection.Features.Clipboard.Core;

public readonly record struct WebLinkSpan(int Start, int Length, string RawText, string Url);

public static partial class WebLinkParser
{
    public const int DefaultMaxScanLength = 100_000;

    public static string? ToWebUrl(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        foreach (char ch in text)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch == '\\')
                return null;
        }

        string url;
        if (text.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            if (text.Length <= 7 || text[7] == '/')
                return null;
            url = text;
        }
        else if (text.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (text.Length <= 8 || text[8] == '/')
                return null;
            url = text;
        }
        else if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
        {
            url = "https://" + text;
        }
        else
        {
            return null;
        }

        return Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
               uri.Scheme is "http" or "https" &&
               !string.IsNullOrEmpty(uri.Host)
            ? uri.AbsoluteUri
            : null;
    }

    public static IReadOnlyList<WebLinkSpan> FindLinks(string text, int maxLength = DefaultMaxScanLength)
    {
        if (string.IsNullOrEmpty(text) || maxLength <= 0)
            return [];

        bool truncated = text.Length > maxLength;
        string scan = truncated ? text[..maxLength] : text;
        var results = new List<WebLinkSpan>();

        try
        {
            foreach (Match match in LinkPattern().Matches(scan))
            {
                if (truncated && match.Index + match.Length >= scan.Length)
                    continue;

                string candidate = match.Value.TrimEnd('.', ',', '!', '?', ';', ':');
                int parens = 0;
                int brackets = 0;
                int end = candidate.Length;
                for (int i = 0; i < candidate.Length; i++)
                {
                    char ch = candidate[i];
                    if (ch == '(')
                        parens++;
                    else if (ch == '[')
                        brackets++;
                    else if ((ch == ')' && --parens < 0) || (ch == ']' && --brackets < 0))
                    {
                        end = i;
                        break;
                    }
                }

                string value = candidate[..end].TrimEnd('.', ',', '!', '?', ';', ':');
                if (value.Length != 0 && ToWebUrl(value) is { } url)
                    results.Add(new(match.Index, value.Length, value, url));
            }
        }
        catch (RegexMatchTimeoutException)
        {
        }

        return results;
    }

    [GeneratedRegex(@"(?:(?<![\w@./-])https?://|(?<![\w@./:-])www\.)[^\s<>""'`\\，。！？、；：（）【】《》]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, 250)]
    private static partial Regex LinkPattern();
}
