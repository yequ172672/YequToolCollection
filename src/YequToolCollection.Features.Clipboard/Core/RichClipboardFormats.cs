using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace YequToolCollection.Features.Clipboard.Core;

public static partial class RichClipboardFormats
{
    public const string WindowsStandardFormatPrefix = "TieZ.WindowsStandardFormat.";
    public const string NamedMarker = "<!--TIEZ_RICH_FORMATS:";
    public const string ImageMarker = "<!--TIEZ_RICH_IMAGE:";
    private const string MarkerEnd = "-->";

    public static string Pack(string html, IEnumerable<ClipboardFormat> formats)
    {
        var items = formats.Where(format => !string.IsNullOrWhiteSpace(format.Name) && !format.Bytes.IsEmpty)
            .Select(format => new StoredFormat(format.Name, Convert.ToBase64String(format.Bytes.Span))).ToArray();
        return items.Length == 0 ? html : html.TrimEnd() + '\n' + NamedMarker +
            Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(items)) + MarkerEnd;
    }

    // A valid named-formats comment can be removed for native paste. Image comments stay independent.
    public static (string Html, IReadOnlyList<ClipboardFormat> Formats) Unpack(string html)
    {
        int start = html.LastIndexOf(NamedMarker, StringComparison.Ordinal);
        if (start < 0)
            return (html, []);
        int payload = start + NamedMarker.Length;
        int end = html.IndexOf(MarkerEnd, payload, StringComparison.Ordinal);
        if (end < 0)
            return (html, []);
        try
        {
            var items = JsonSerializer.Deserialize<StoredFormat[]>(Convert.FromBase64String(html[payload..end].Trim()));
            if (items is null || items.Any(item => item?.Name is null || item.Base64 is null))
                return (html, []);
            var formats = new List<ClipboardFormat>();
            foreach (var item in items)
            {
                if (string.IsNullOrWhiteSpace(item.Name))
                    continue;
                try
                {
                    byte[] data = Convert.FromBase64String(item.Base64);
                    if (data.Length > 0)
                        formats.Add(new(item.Name, data));
                }
                catch (FormatException) { }
            }
            int markerStart = start > 0 && html[start - 1] == '\n' ? start - 1 : start;
            return (html.Remove(markerStart, end + MarkerEnd.Length - markerStart), formats);
        }
        catch (Exception error) when (error is FormatException or JsonException)
        {
            return (html, []);
        }
    }

    public static IEnumerable<string> ImageFallbacks(string html) =>
        ImageMarkerPattern().Matches(html).Select(match => match.Groups["source"].Value.Trim());

    public static string SelectedHtml(string html) => FragmentPattern().Match(html) is { Success: true } fragment
        ? fragment.Groups["selection"].Value : html;

    public static IEnumerable<string> ImageSources(string html) =>
        ImageSourcePattern().Matches(html).Select(match => DecodeSource(match));

    public static string RewriteImageSources(string html, Func<string, string?> rewrite) =>
        ImageSourcePattern().Replace(html, match => rewrite(DecodeSource(match)) is { } updated
            ? match.Groups["prefix"].Value + "\"" + WebUtility.HtmlEncode(updated) + "\"" : match.Value);

    private static string DecodeSource(Match match) => WebUtility.HtmlDecode(match.Groups["source"].Value);

    [GeneratedRegex(@"<!--TIEZ_RICH_IMAGE:(?<source>[\s\S]*?)-->")]
    private static partial Regex ImageMarkerPattern();

    [GeneratedRegex(@"<!--\s*StartFragment\s*-->(?<selection>[\s\S]*?)<!--\s*EndFragment\s*-->",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex FragmentPattern();

    [GeneratedRegex("""(?<prefix><img\b[^>]*?\s+src\s*=\s*)(?:"(?<source>[^"]*)"|'(?<source>[^']*)'|(?<source>[^\s>]+))""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageSourcePattern();

    private sealed record StoredFormat(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("data_base64")] string Base64);
}
