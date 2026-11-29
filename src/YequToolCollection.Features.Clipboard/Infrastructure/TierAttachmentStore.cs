using System.Net;
using System.Text.RegularExpressions;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class TierAttachmentStore : IAttachmentStore
{
    public const int MaximumImageBytes = ClipboardImages.MaximumBytes;
    private readonly string root;
    private readonly string sessionRoot;
    internal object Gate { get; } = new();

    public TierAttachmentStore(string profileDirectory)
    {
        profileDirectory = Path.GetFullPath(profileDirectory);
        root = Path.Combine(profileDirectory, "attachments");
        sessionRoot = Path.Combine(profileDirectory, "session", "attachments");
    }

    public Task<string> SaveImageAsync(ReadOnlyMemory<byte> bytes, bool session = false, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            lock (Gate)
            {
                cancellationToken.ThrowIfCancellationRequested();
                return Save(bytes.Span, session);
            }
        }, cancellationToken);

    internal string Save(ReadOnlySpan<byte> bytes, bool session = false)
    {
        if (bytes.Length > MaximumImageBytes)
            throw new ArgumentException("An attachment cannot exceed 64 MiB.", nameof(bytes));
        string extension = DetectExtension(bytes) ?? throw new InvalidDataException("Unsupported image format.");
        string directory = session ? sessionRoot : root;
        EnsureSafeRoot(directory);
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, $"img_{TierHash.Bytes(bytes):x}.{extension}");
        if (File.Exists(path))
        {
            if (!IsSafeFile(path))
                throw new IOException("An attachment path points to a reparse point.");
            if (new FileInfo(path).Length == bytes.Length)
            {
                if (File.ReadAllBytes(path).AsSpan().SequenceEqual(bytes))
                    return path;
                throw new IOException("Different attachment bytes have the same Tier hash.");
            }
        }

        string temporary = Path.Combine(directory, $".{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
            return path;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public string? ResolveExistingPath(string stored)
    {
        string? managed = ManagedPath(stored);
        if (managed is not null)
            return IsSafeFile(managed) ? managed : null;
        string path = DecodePath(stored);
        return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
    }

    internal string? ManagedPath(string stored)
    {
        string path = DecodePath(stored);
        if (!Path.IsPathFullyQualified(path))
            return null;
        try
        {
            var full = Path.GetFullPath(path);
            string fileName = Path.GetFileName(full);
            string? parent = Path.GetDirectoryName(full);
            if (parent is null || !AttachmentName().IsMatch(fileName) ||
                !Path.GetFileName(parent).Equals("attachments", StringComparison.OrdinalIgnoreCase))
                return null;
            bool session = string.Equals(Path.GetFileName(Path.GetDirectoryName(parent)), "session", StringComparison.OrdinalIgnoreCase);
            return Path.Combine(session ? sessionRoot : root, fileName);
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal ClipboardEntry RelocateProfileEntry(ClipboardEntry entry) => entry with
    {
        Content = entry.ContentType is ClipboardContentType.Image or ClipboardContentType.File or ClipboardContentType.Video
            ? string.Join('\n', entry.Content.Split('\n').Select(path => ManagedPath(path) ?? path))
            : entry.Content,
        HtmlContent = entry.HtmlContent is { } html ? RelocateRichHtml(html) : null
    };

    internal IReadOnlyList<string> References(ClipboardEntry entry)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (entry.ContentType is ClipboardContentType.Image or ClipboardContentType.File or ClipboardContentType.Video)
        {
            foreach (string value in entry.Content.Split('\n'))
                Add(value);
        }
        if (entry.HtmlContent is { } html)
        {
            string unrecognized = HtmlImages().Replace(html, match => Add(ImageSource(match)) ? "" : match.Value);
            unrecognized = RichFallback().Replace(unrecognized, match => Add(match.Groups["src"].Value) ? "" : match.Value);
            // A malformed attribute or comment may still contain a local file name.
            foreach (Match match in AttachmentMention().Matches(WebUtility.HtmlDecode(unrecognized)))
            {
                paths.Add(Path.Combine(root, match.Value));
                paths.Add(Path.Combine(sessionRoot, match.Value));
            }
        }
        return [.. paths];

        bool Add(string value)
        {
            if (ManagedPath(value) is not { } path)
                return false;
            paths.Add(path);
            return true;
        }
    }

    internal bool IsSessionPath(string path) =>
        string.Equals(Path.GetDirectoryName(path), sessionRoot, StringComparison.OrdinalIgnoreCase);

    internal (string Content, long Hash, bool External) PrepareImage(string content, bool external)
    {
        if (content.TrimStart().StartsWith("data:image/", StringComparison.Ordinal) &&
            TierHash.TryImageData(content.Trim(), out byte[] bytes))
        {
            if (bytes.Length <= MaximumImageBytes && DetectExtension(bytes) is not null)
                return (Save(bytes), unchecked((long)TierHash.Bytes(bytes)), true);
            return (content, unchecked((long)TierHash.Bytes(bytes)), external);
        }
        string? path = ResolveExistingPath(content);
        if (path is null && ManagedPath(content) is { } missing && IsSessionPath(missing))
            throw new FileNotFoundException("The session image could not be promoted.", missing);
        if (path is null)
            return (content, 0, external);
        bytes = ReadImage(path);
        if (IsSessionPath(path) || ManagedPath(content) is null)
        {
            if (bytes.Length != 0 && DetectExtension(bytes) is not null)
                path = Save(bytes);
            else if (IsSessionPath(path))
                throw new InvalidDataException("The session image could not be promoted.");
        }
        long hash = bytes.Length > 0 ? unchecked((long)TierHash.Bytes(bytes)) : 0;
        return (path, hash, true);
    }

    internal string PrepareRichHtml(string html)
    {
        html = HtmlImages().Replace(html, match =>
        {
            string value = ImageSource(match);
            string? stored = PrepareRichImage(value);
            if (stored is null)
                return match.Value;
            string uri = new Uri(stored).AbsoluteUri;
            return match.Groups["prefix"].Value + "\"" + WebUtility.HtmlEncode(uri) + "\"";
        });
        return RichFallback().Replace(html, match =>
        {
            string? path = PrepareRichImage(match.Groups["src"].Value);
            return path is null ? match.Value : $"<!--TIEZ_RICH_IMAGE:{path}-->";
        });
    }

    // Keep stored HTML untouched on read. Detached detail data points only at the selected profile.
    internal string RelocateRichHtml(string html)
    {
        html = HtmlImages().Replace(html, match =>
        {
            string source = ImageSource(match);
            string? managed = ManagedPath(source);
            if (managed is null || string.Equals(DecodePath(source), managed, StringComparison.OrdinalIgnoreCase))
                return match.Value;
            return match.Groups["prefix"].Value + "\"" + WebUtility.HtmlEncode(new Uri(managed).AbsoluteUri) + "\"";
        });
        return RichFallback().Replace(html, match =>
        {
            string source = match.Groups["src"].Value;
            string? managed = ManagedPath(source);
            return managed is null || string.Equals(DecodePath(source), managed, StringComparison.OrdinalIgnoreCase)
                ? match.Value : $"<!--TIEZ_RICH_IMAGE:{managed}-->";
        });
    }

    private string? PrepareRichImage(string value)
    {
        if (value.Trim().StartsWith("data:image/", StringComparison.Ordinal))
            return TierHash.TryImageData(value.Trim(), out var data) &&
                data.Length <= MaximumImageBytes && DetectExtension(data) is not null ? Save(data) : null;
        string? path = ResolveExistingPath(value);
        if (path is null && ManagedPath(value) is { } missing && IsSessionPath(missing))
            throw new FileNotFoundException("A rich-text session image could not be promoted.", missing);
        if (path is null)
            return null;
        if (ManagedPath(value) is not null && !IsSessionPath(path))
            return path;
        byte[] bytes = ReadImage(path);
        if (DetectExtension(bytes) is not null)
            return Save(bytes);
        if (IsSessionPath(path))
            throw new InvalidDataException("A rich-text session image could not be promoted.");
        return null;
    }

    internal static byte[] ReadImage(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length is <= 0 or > MaximumImageBytes)
                return [];
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return stream.ReadByte() == -1 ? bytes : [];
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    internal IEnumerable<string> EnumerateOrphans(bool session, DateTime olderThanUtc)
    {
        string directory = session ? sessionRoot : root;
        if (!Directory.Exists(directory) || !HasSafeAncestors(directory))
            yield break;
        foreach (string path in Directory.EnumerateFiles(directory))
        {
            string name = Path.GetFileName(path);
            if ((AttachmentName().IsMatch(name) || TemporaryName().IsMatch(name)) &&
                IsSafeFile(path) && File.GetLastWriteTimeUtc(path) <= olderThanUtc)
                yield return path;
        }
    }

    internal void Remove(string path)
    {
        string? parent = Path.GetDirectoryName(path);
        if ((!string.Equals(parent, root, StringComparison.OrdinalIgnoreCase) &&
             !string.Equals(parent, sessionRoot, StringComparison.OrdinalIgnoreCase)) || !IsSafeFile(path))
            return;
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A later sweep can retry locked files after the transaction has committed.
        }
    }

    public static string? DetectExtension(ReadOnlySpan<byte> bytes) => ClipboardImages.Extension(bytes);

    private static string ImageSource(Match match) => match.Groups["double"].Success ? match.Groups["double"].Value
        : match.Groups["single"].Success ? match.Groups["single"].Value : match.Groups["bare"].Value;

    private static string DecodePath(string stored)
    {
        string value = WebUtility.HtmlDecode(stored.Trim());
        if (value.StartsWith("file:", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsFile)
            return uri.LocalPath;
        return value;
    }

    private static bool IsSafeFile(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0 &&
                HasSafeAncestors(Path.GetDirectoryName(path)!);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    private static bool HasSafeAncestors(string directory)
    {
        for (DirectoryInfo? current = new(directory); current is not null; current = current.Parent)
        {
            if (current.Exists && (current.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
        }
        return true;
    }

    private static void EnsureSafeRoot(string directory)
    {
        if (!HasSafeAncestors(directory))
            throw new IOException("A managed attachment directory points to a reparse point.");
    }

    [GeneratedRegex(@"\Aimg_[0-9a-f]{1,16}\.(?:png|gif|jpe?g|webp|bmp)\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentName();
    [GeneratedRegex(@"\A\.img_[0-9a-f]{1,16}\.(?:png|gif|jpe?g|webp|bmp)\.[0-9a-f]+\.tmp\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TemporaryName();
    [GeneratedRegex(@"img_[0-9a-f]{1,16}\.(?:png|gif|jpe?g|webp|bmp)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AttachmentMention();
    [GeneratedRegex("""(?<prefix><img\b[^>]*?\s+src\s*=\s*)(?:"(?<double>[^"]*)"|'(?<single>[^']*)'|(?<bare>[^\s>]+))""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex HtmlImages();
    [GeneratedRegex(@"<!--TIEZ_RICH_IMAGE:(?<src>[\s\S]*?)-->")]
    private static partial Regex RichFallback();
}
