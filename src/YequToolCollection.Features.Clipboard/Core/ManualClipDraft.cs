using System.Net;

namespace YequToolCollection.Features.Clipboard.Core;

internal static class ManualClipDraft
{
    internal static (ClipboardEntry? Entry, string? ErrorKey) Create(ClipboardEntry? original,
        ClipboardContentType? typeChoice, string content, string markup, string initialMarkup)
    {
        var type = typeChoice ?? ContentPolicy.ClassifyText(content);
        bool external = type is ClipboardContentType.File or ClipboardContentType.Video or ClipboardContentType.Image;
        string? html = null;
        if (type == ClipboardContentType.RichText)
        {
            html = markup != initialMarkup ? markup : content == original?.Content ? original.HtmlContent :
                original?.HtmlContent is null ? null : $"<pre>{WebUtility.HtmlEncode(content)}</pre>";
            if (content.Length == 0 && !string.IsNullOrWhiteSpace(html)) content = ContentPolicy.HtmlText(html);
        }
        if (content.Length == 0 && string.IsNullOrWhiteSpace(html)) return (null, "ClipContentRequired");

        if (external && (original is null || original.Content != content || original.ContentType != type))
        {
            var paths = ContentPolicy.NormalizeLineEndings(content)
                .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (paths.Length == 0 || (type != ClipboardContentType.File && paths.Length != 1) ||
                paths.Any(path => !Path.IsPathFullyQualified(path) ||
                    (!File.Exists(path) && (type != ClipboardContentType.File || !Directory.Exists(path)))))
                return (null, "ClipPathRequired");
            content = string.Join('\n', paths);
        }
        else if (external) external = original!.IsExternal;

        return (new ClipboardEntry { ContentType = type, Content = content, HtmlContent = html, IsExternal = external }, null);
    }
}
