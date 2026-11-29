using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace YequToolCollection.Features.Clipboard.Core;

public static partial class ContentPolicy
{
    private static readonly string[] CodeKeywords =
    [
        "import ", "const ", "let ", "var ", "function ", "class ", "pub fn ", "impl ",
        "#include", "package ", "interface ", "namespace ", "void ", "return ", "if (", "for (", "while (", "=>"
    ];
    private static readonly string[] Images = [".png", ".gif", ".jpg", ".jpeg", ".webp", ".bmp"];
    private static readonly string[] Videos = [".mp4", ".mov", ".mkv", ".avi", ".wmv", ".webm", ".m4v", ".flv", ".mpeg", ".mpg", ".3gp", ".ts"];

    public static string NormalizeLineEndings(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    public static ClipboardContentType? Classify(ClipboardSnapshot snapshot, bool captureFiles, bool captureRichText)
    {
        if (UsesSnowShotRaster(snapshot))
            return ClipboardContentType.Image;
        if (snapshot.Files is { Count: 1 } files)
        {
            string extension = Path.GetExtension(files[0]);
            if (Images.Contains(extension, StringComparer.OrdinalIgnoreCase))
                return ClipboardContentType.Image;
            if (captureFiles && Videos.Contains(extension, StringComparer.OrdinalIgnoreCase))
                return ClipboardContentType.Video;
        }
        if (snapshot.Files is { Count: > 0 })
            return captureFiles ? ClipboardContentType.File : null;

        bool hasImage = !snapshot.Image.IsEmpty || snapshot.Text.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        bool hasHtmlText = false;
        if (snapshot.Html is { } html)
        {
            string selected = RichClipboardFormats.SelectedHtml(html);
            hasHtmlText = !string.IsNullOrWhiteSpace(HtmlText(selected));
            if (!hasHtmlText && ImageElement().IsMatch(selected))
                return ClipboardContentType.Image;
        }

        // Registered formats can be application metadata. Only HTML or RTF can establish a rich payload.
        bool hasRtf = snapshot.Formats?.Any(format => format.Name.Equals("Rich Text Format", StringComparison.OrdinalIgnoreCase) &&
            format.Bytes.Span.StartsWith(@"{\rtf"u8)) == true;
        if (captureRichText && (hasHtmlText || (hasRtf && (!hasImage || !string.IsNullOrWhiteSpace(snapshot.Text)))))
            return ClipboardContentType.RichText;
        if (hasImage)
            return ClipboardContentType.Image;
        return snapshot.Text.Length == 0 ? null : ClassifyText(snapshot.Text);
    }

    public static bool IsSnowShotSource(string source) =>
        source.Equals("snow_shot.exe", StringComparison.OrdinalIgnoreCase) ||
        source.Equals("snow_shot", StringComparison.OrdinalIgnoreCase);

    internal static bool UsesSnowShotRaster(ClipboardSnapshot snapshot) =>
        snapshot.Files is { Count: 1 } && !snapshot.Image.IsEmpty && IsSnowShotSource(snapshot.SourceApp);

    public static ClipboardContentType ClassifyText(string text)
    {
        string trimmed = text.Trim();
        if (BaiduShareTitle(text) is not null || UrlStart().IsMatch(trimmed))
            return ClipboardContentType.Url;

        int score = CodeKeywords.Count(keyword => text.Contains(keyword, StringComparison.Ordinal));
        if (text.Contains(';'))
            score++;
        if (text.Contains('{') && text.Contains('}'))
            score++;
        if (text.Contains("</", StringComparison.Ordinal) && text.Contains('>'))
            score += 2;
        return score >= 2 || (trimmed.StartsWith('{') && trimmed.EndsWith('}') && text.Contains(':') && text.Contains('"'))
            ? ClipboardContentType.Code : ClipboardContentType.Text;
    }

    public static string? BaiduShareTitle(string text)
    {
        var lines = NormalizeLineEndings(text).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length < 2)
            return null;
        var title = lines[0].Split([':', '：'], 2, StringSplitOptions.TrimEntries);
        var link = lines[1].Split([':', '：'], 2, StringSplitOptions.TrimEntries);
        if (title.Length != 2 || title[0] != "通过网盘分享的文件" || title[1].Length == 0 ||
            link.Length != 2 || link[0] != "链接")
            return null;
        string linkText = link[1].Length == 0 && lines.Length > 2 ? lines[2] : link[1];
        string address = linkText.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
        if (address.Contains('\\') || !BaiduUrl().IsMatch(address) ||
            !Uri.TryCreate(address, UriKind.Absolute, out var uri) ||
            !BaiduPath().IsMatch(uri.AbsolutePath))
            return null;
        return title[1];
    }

    public static ClipboardEntry ApplyBaiduShare(ClipboardEntry entry)
    {
        if (!entry.ContentType.IsText() || BaiduShareTitle(entry.Content) is not { } title)
            return entry;
        return entry with
        {
            ContentType = ClipboardContentType.Url, HtmlContent = null,
            Note = entry.Note.Length == 0 ? title : entry.Note,
            Preview = Preview(ClipboardContentType.Url, entry.Content)
        };
    }

    public static string Preview(ClipboardContentType type, string content, string? html = null)
    {
        if (type == ClipboardContentType.Image)
            return "[Image Content]";

        string text = NormalizeLineEndings(content);
        if (type == ClipboardContentType.RichText)
        {
            if (text.Length == 0 || HtmlTag().IsMatch(text))
                text = HtmlText(html ?? text);
            if (text.Length == 0)
                return "[Rich Text Content]";
        }

        bool showWhitespace = type.IsText() && text.Length != 0 &&
            (char.IsWhiteSpace(text[0]) || char.IsWhiteSpace(text[^1]));
        text = showWhitespace ? text.Replace(' ', '·').Replace('\t', '→')
            : WhiteSpace().Replace(text, " ").Trim();
        return TruncatePreview(text);
    }

    public static string TruncatePreview(string text)
    {
        int count = 0;
        int end = 0;
        int prefixEnd = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            count++;
            end += rune.Utf16SequenceLength;
            if (count == 497)
                prefixEnd = end;
            if (count > 500)
                return text[..prefixEnd] + "...";
        }
        return text;
    }

    public static string HtmlText(string html) =>
        WebUtility.HtmlDecode(HtmlTag().Replace(HtmlBoilerplate().Replace(html, ""), " ")).Trim();

    [GeneratedRegex(@"^(?:www\.|[a-zA-Z0-9+.-]+://)", RegexOptions.CultureInvariant)]
    private static partial Regex UrlStart();
    [GeneratedRegex(@"^https?://pan\.baidu\.com/", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BaiduUrl();
    [GeneratedRegex(@"^/s/[a-zA-Z0-9_-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex BaiduPath();
    [GeneratedRegex(@"<img\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImageElement();
    [GeneratedRegex(@"<!--[\s\S]*?-->|<(head|style|script)\b[^>]*>[\s\S]*?</\1\s*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlBoilerplate();
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex HtmlTag();
    [GeneratedRegex(@"\s+")]
    private static partial Regex WhiteSpace();
}
