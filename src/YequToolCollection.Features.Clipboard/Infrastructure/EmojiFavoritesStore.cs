using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class EmojiFavoritesStore
{
    private readonly string root;
    private readonly object gate;
    public EmojiFavoritesStore(string profileDirectory) : this(profileDirectory, new()) { }
    internal EmojiFavoritesStore(string profileDirectory, object gate)
    {
        root = Path.Combine(Path.GetFullPath(profileDirectory), "emoji_favorites");
        this.gate = gate;
    }

    public IReadOnlyList<string> List()
    {
        lock (gate)
        {
            ProfileSnapshot.EnsureRealPath(root);
            return !Directory.Exists(root) ? [] : new DirectoryInfo(root).EnumerateFiles()
                .Where(entry => (entry.Attributes & FileAttributes.ReparsePoint) == 0 && Extension(entry.Extension) is not null)
                .OrderBy(entry => entry.Name, StringComparer.Ordinal).Select(entry => entry.FullName).ToArray();
        }
    }

    public string SaveFile(string source)
    {
        string ext = Extension(Path.GetExtension(source)) ?? throw new InvalidDataException("Unsupported emoji image type.");
        byte[] bytes = TierAttachmentStore.ReadImage(Path.GetFullPath(source));
        return Save(bytes, ext);
    }

    public string SaveDataUrl(string dataUrl)
    {
        if (!dataUrl.StartsWith("data:image/", StringComparison.Ordinal) ||
            dataUrl.Length > (ClipboardImages.MaximumBytes + 2L) / 3 * 4 + 100 ||
            !TierHash.TryImageData(dataUrl, out var bytes))
            throw new InvalidDataException("Invalid emoji image data.");
        string ext = FavoriteExtension(bytes) ?? throw new InvalidDataException("Unsupported emoji image type.");
        return Save(bytes, ext);
    }

    internal string Save(ReadOnlySpan<byte> bytes, string ext)
    {
        if (bytes.Length is <= 0 or > ClipboardImages.MaximumBytes || FavoriteExtension(bytes) != ext)
            throw new InvalidDataException("Invalid or unsupported emoji image.");
        lock (gate)
        {
            ProfileSnapshot.EnsureRealPath(root);
            Directory.CreateDirectory(root);
            string file = Path.Combine(root, $"fav_{TierHash.Bytes(bytes):x}.{ext}");
            if (File.Exists(file))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0 ||
                    !TierAttachmentStore.ReadImage(file).AsSpan().SequenceEqual(bytes))
                    throw new IOException("A different file occupies this emoji favorite path.");
                return file;
            }
            string temporary = Path.Combine(root, $".favorite-{Guid.NewGuid():N}");
            try
            {
                using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    output.Write(bytes);
                    output.Flush(flushToDisk: true);
                }
                File.Move(temporary, file);
            }
            finally { File.Delete(temporary); }
            return file;
        }
    }

    public bool Remove(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return false;
        string name = Path.GetFullPath(path);
        if (!string.Equals(Path.GetDirectoryName(name), root, StringComparison.OrdinalIgnoreCase) ||
            Extension(Path.GetExtension(name)) is null)
            throw new ArgumentException("Choose an emoji favorite from the active profile.", nameof(path));
        lock (gate)
        {
            ProfileSnapshot.EnsureRealPath(root);
            if (!File.Exists(name) || (File.GetAttributes(name) & FileAttributes.ReparsePoint) != 0)
                return false;
            File.Delete(name);
            return true;
        }
    }

    internal static string? FavoriteExtension(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 16 && bytes.Slice(4, 4).SequenceEqual("ftyp"u8) &&
            (bytes.Slice(8, 4).SequenceEqual("avif"u8) || bytes.Slice(8, 4).SequenceEqual("avis"u8)))
            return "avif";
        return Extension(ClipboardImages.Extension(bytes));
    }

    private static string? Extension(string? value) => value?.TrimStart('.').ToLowerInvariant() switch
    {
        "jpg" or "jpeg" => "jpg", "gif" => "gif", "png" => "png", "webp" => "webp", "avif" => "avif", _ => null
    };
}
