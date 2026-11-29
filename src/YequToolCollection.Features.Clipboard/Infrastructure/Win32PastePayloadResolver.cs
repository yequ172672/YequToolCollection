using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class Win32PastePayloadResolver(IAttachmentStore attachments) : IPastePayloadResolver
{
    public Task<ClipboardSnapshot> ResolveAsync(ClipboardEntry entry, bool plain, CancellationToken cancellationToken = default) =>
        Task.Run(() => Resolve(entry, plain, cancellationToken), cancellationToken);

    private ClipboardSnapshot Resolve(ClipboardEntry entry, bool plain, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        switch (entry.ContentType)
        {
            case ClipboardContentType.File:
            case ClipboardContentType.Video:
                var files = ContentPolicy.NormalizeLineEndings(entry.Content).Split('\n', StringSplitOptions.RemoveEmptyEntries);
                return new(0, Files: files.Select(path => attachments.ResolveExistingPath(path) ?? path).ToArray());
            case ClipboardContentType.Image:
                string? existing = attachments.ResolveExistingPath(entry.Content);
                if (ReadImage(entry.Content) is not { Length: > 0 } image)
                    throw new FileNotFoundException("The image payload is unavailable.");
                return new(0, Image: image, Files: existing is null ? null : [existing]);
        }

        if (plain || entry.ContentType != ClipboardContentType.RichText || entry.HtmlContent is not { } stored)
            return new(0, Text: entry.Content);

        var (html, formats) = RichClipboardFormats.Unpack(stored);
        var imageFallback = RichClipboardFormats.ImageFallbacks(stored).Select(ReadImage).FirstOrDefault(data => data is { Length: > 0 });
        html = RichClipboardFormats.RewriteImageSources(html, source =>
        {
            token.ThrowIfCancellationRequested();
            if (source.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return null;
            var image = ReadImage(source);
            return image is null ? null : ClipboardImages.ToDataUrl(image);
        });
        // Some Office payloads carry only a native image or a Tier fallback marker.
        string fragment = CfHtmlCodec.GetFragment(html);
        if (imageFallback is not null && ContentPolicy.HtmlText(fragment).Length == 0 &&
            !RichClipboardFormats.ImageSources(fragment)
            .Any(source => source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) &&
            ClipboardImages.ToDataUrl(imageFallback) is { } url)
            html = CfHtmlCodec.AppendToFragment(html, $"<img src=\"{url}\">");

        return new(0, entry.Content, html, Image: imageFallback ?? [], Formats: formats);
    }

    private byte[]? ReadImage(string value)
    {
        if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
            return ClipboardImages.FromDataUrl(value);
        if (attachments.ResolveExistingPath(value) is not { } path)
            return null;
        var data = TierAttachmentStore.ReadImage(path);
        return ClipboardImages.Extension(data) is null ? null : data;
    }
}
