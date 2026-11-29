namespace YequToolCollection.Features.Clipboard.Core;

public static class ClipboardImages
{
    public const int MaximumBytes = 64 * 1024 * 1024;

    public static string? Extension(ReadOnlySpan<byte> bytes)
    {
        if (bytes is [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, ..]) return "png";
        if (bytes.StartsWith("GIF8"u8)) return "gif";
        if (bytes is [0xFF, 0xD8, 0xFF, ..]) return "jpg";
        if (bytes.Length >= 12 && bytes.StartsWith("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8)) return "webp";
        if (bytes.StartsWith("BM"u8)) return "bmp";
        return null;
    }

    public static string? ToDataUrl(ReadOnlySpan<byte> bytes) =>
        bytes.Length <= MaximumBytes && Extension(bytes) is { } extension
            ? $"data:image/{(extension == "jpg" ? "jpeg" : extension)};base64,{Convert.ToBase64String(bytes)}"
            : null;

    public static byte[]? FromDataUrl(string value)
    {
        int comma = value.IndexOf(',');
        if (!value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ||
            value.Length > (long)MaximumBytes * 4 / 3 + 1024 ||
            comma < 0 ||
            !value.AsSpan(0, comma).EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
            return null;
        try
        {
            var bytes = Convert.FromBase64String(value[(comma + 1)..]);
            return bytes.Length <= MaximumBytes && Extension(bytes) is not null ? bytes : null;
        }
        catch (FormatException) { return null; }
    }
}
