using System.Globalization;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.App;

public sealed class ClipCardNoteConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ClipboardEntry entry && !TagPolicy.IsSensitive(entry.Tags)
            ? entry.Note.Trim().ReplaceLineEndings(" ")
            : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ClipPrivacyConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is ClipboardEntry entry && TagPolicy.IsSensitive(entry.Tags);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ClipTimeConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is long time && time is > 0 and <= 253402300799999
            ? DateTimeOffset.FromUnixTimeMilliseconds(time).ToLocalTime().ToString("g", CultureInfo.CurrentCulture)
            : "";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

internal sealed class PreviewMedia(Func<long, CancellationToken, Task<ClipboardEntry?>> get)
{
    private readonly SemaphoreSlim decoders = new(2);
    private readonly Dictionary<(long Id, long Timestamp), BitmapSource> thumbnails = new();

    public void Invalidate() => thumbnails.Clear();

    public async Task<BitmapSource?> ThumbnailAsync(ClipboardEntry item, CancellationToken token)
    {
        if (item.ContentType != ClipboardContentType.Image || !item.FilePreviewExists || TagPolicy.IsSensitive(item.Tags))
            return null;
        var key = (item.Id, item.Timestamp);
        if (thumbnails.TryGetValue(key, out var cached))
            return cached;
        var full = await get(item.Id, token);
        if (full is null || TagPolicy.IsSensitive(full.Tags))
            return null;
        var image = await ImageAsync(full.Content, 100, token);
        token.ThrowIfCancellationRequested();
        if (image is not null)
        {
            if (thumbnails.Count >= 96)
                thumbnails.Remove(thumbnails.Keys.First());
            thumbnails[key] = image;
        }
        return image;
    }

    public async Task<BitmapSource?> ImageAsync(string content, int width, CancellationToken token)
    {
        await decoders.WaitAsync(token);
        try
        {
            return await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var stream = OpenImage(content);
                    var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
                    int originalWidth = frame.PixelWidth;
                    int originalHeight = frame.PixelHeight;
                    stream.Position = 0;
                    var image = new BitmapImage();
                    image.BeginInit();
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    if (originalWidth >= originalHeight && originalWidth > width)
                        image.DecodePixelWidth = width;
                    else if (originalHeight > width)
                        image.DecodePixelHeight = width;
                    image.StreamSource = stream;
                    image.EndInit();
                    image.Freeze();
                    return image;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                    FormatException or NotSupportedException or ArgumentException or InvalidOperationException)
                {
                    return null;
                }
            }, token);
        }
        finally { decoders.Release(); }
    }

    internal static Stream OpenImage(string content)
    {
        if (content.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            int marker = content.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase);
            if (marker < 0 || content.Length > 4L * ClipboardImages.MaximumBytes / 3 + 1024)
                throw new InvalidDataException();
            return new MemoryStream(Convert.FromBase64String(content[(marker + 8)..]), writable: false);
        }
        var file = new FileInfo(content);
        if (!file.Exists || file.Length > ClipboardImages.MaximumBytes)
            throw new IOException();
        return file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    }
}

public sealed class ClipThumbnail : System.Windows.Controls.Image
{
    public ClipThumbnail()
    {
        Loaded += (_, _) => Load();
        Unloaded += (_, _) => Reset();
        DataContextChanged += (_, _) => Load();
    }

    private CancellationTokenSource? work;

    private void Reset()
    {
        work?.Cancel();
        work?.Dispose();
        work = null;
        Source = null;
        Visibility = Visibility.Collapsed;
    }

    private async void Load()
    {
        Reset();
        if (!IsLoaded || DataContext is not ClipboardEntry entry ||
            Window.GetWindow(this) is not HistoryWindow window || !window.IsVisible)
            return;
        var token = (work = new()).Token;
        try
        {
            var image = await window.Media.ThumbnailAsync(entry, token);
            if (!token.IsCancellationRequested && image is not null)
            {
                Source = image;
                Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Thumbnail failed: {0}", error.GetType().Name); }
    }
}

internal static partial class RichPreview
{
    private const int HtmlPreviewLimit = 500_000;

    public static FlowDocument Create(ClipboardEntry item)
    {
        var document = new FlowDocument { PagePadding = new Thickness(9), ColumnWidth = double.MaxValue };
        document.SetResourceReference(FlowDocument.ForegroundProperty, "Ink");
        if (item.HtmlContent is not { Length: > 0 and <= HtmlPreviewLimit } html)
        {
            document.Blocks.Add(new Paragraph(new Run(item.Content)));
            return document;
        }

        // Only construct local text inlines. Attributes, links, images and embedded objects
        // never become WPF objects and cannot resolve URLs or execute markup.
        var paragraph = new Paragraph();
        document.Blocks.Add(paragraph);
        int bold = 0, italic = 0, underline = 0;
        foreach (Match match in Tokens().Matches(html))
        {
            if (!match.Groups["tag"].Success)
            {
                if (match.Groups["text"].Success)
                    AddText(WebUtility.HtmlDecode(match.Value));
                continue;
            }
            string tag = match.Groups["tag"].Value.ToLowerInvariant();
            int direction = match.Groups["close"].Success ? -1 : 1;
            switch (tag)
            {
                case "b" or "strong": bold = Math.Max(0, bold + direction); break;
                case "i" or "em": italic = Math.Max(0, italic + direction); break;
                case "u": underline = Math.Max(0, underline + direction); break;
                case "br": paragraph.Inlines.Add(new LineBreak()); break;
                case "li": if (direction > 0) AddText("• "); else NewLine(); break;
                case "p" or "div" or "tr" or "h1" or "h2" or "h3" or "blockquote":
                    if (direction < 0) NewLine();
                    break;
                case "td" or "th": if (direction < 0) AddText("  "); break;
            }
        }
        if (!document.Blocks.OfType<Paragraph>().Any(block => block.Inlines.OfType<Run>().Any(run => !string.IsNullOrWhiteSpace(run.Text))))
        {
            document.Blocks.Clear();
            document.Blocks.Add(new Paragraph(new Run(item.Content)));
        }
        return document;

        void NewLine()
        {
            if (paragraph.Inlines.Count != 0)
                paragraph.Inlines.Add(new LineBreak());
        }

        void AddText(string text)
        {
            var run = new Run(text);
            if (bold > 0) run.FontWeight = FontWeights.Bold;
            if (italic > 0) run.FontStyle = FontStyles.Italic;
            if (underline > 0) run.TextDecorations = TextDecorations.Underline;
            paragraph.Inlines.Add(run);
        }
    }

    [GeneratedRegex(@"<!--[\s\S]*?(?:-->|$)|<(?<skip>script|style|head|iframe|object|template)\b[^>]*>[\s\S]*?(?:</\k<skip>\s*>|$)|<(?<close>/)?(?<tag>[a-z][\w:-]*)\b(?:[^>""']|""[^""]*""|'[^']*')*>|<![^>]*>|(?<text>[^<]+|<)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Tokens();
}
