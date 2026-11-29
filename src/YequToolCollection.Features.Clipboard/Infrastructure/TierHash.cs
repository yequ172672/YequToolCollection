using System.Buffers.Binary;
using System.Numerics;
using System.Text;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public static class TierHash
{
    public static ulong Text(string content)
    {
        string normalized = ContentPolicy.NormalizeLineEndings(content);
        byte[] bytes = new byte[Encoding.UTF8.GetByteCount(normalized) + 1];
        Encoding.UTF8.GetBytes(normalized, bytes.AsSpan());
        bytes[^1] = 0xff; // Rust str::hash terminator.
        return SipHash13(bytes);
    }

    // Rust [u8] hashes its x64 little-endian usize length before the bytes.
    public static ulong Bytes(ReadOnlySpan<byte> bytes) => SipHash13(bytes, (ulong)bytes.Length);

    public static long Fnv1a(ReadOnlySpan<byte> bytes)
    {
        uint hash = 2166136261;
        foreach (byte value in bytes)
            hash = unchecked((hash ^ value) * 16777619);
        return hash == 0 ? 1 : hash;
    }

    public static long Sync(ClipboardContentType type, string content, Func<string, string?>? resolveImage = null)
    {
        if (type != ClipboardContentType.Image)
            return Fnv1a(Encoding.UTF8.GetBytes(ContentPolicy.NormalizeLineEndings(content)));

        string trimmed = content.Trim();
        if (!trimmed.StartsWith("data:", StringComparison.Ordinal))
        {
            string? path = resolveImage is null ? trimmed : resolveImage(trimmed);
            if (path is not null)
            {
                try
                {
                    using var stream = File.OpenRead(path);
                    Span<byte> buffer = stackalloc byte[4096];
                    uint hash = 2166136261;
                    int count;
                    while ((count = stream.Read(buffer)) > 0)
                    {
                        foreach (byte value in buffer[..count])
                            hash = unchecked((hash ^ value) * 16777619);
                    }
                    return hash == 0 ? 1 : hash;
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    // Tier uses the trimmed payload when it cannot read the source file.
                }
            }
        }
        return TryImageData(trimmed, out var data) ? Fnv1a(data) : Fnv1a(Encoding.UTF8.GetBytes(trimmed));
    }

    internal static bool TryImageData(string content, out byte[] data)
    {
        data = [];
        int comma = content.IndexOf(',');
        if (comma < 0)
            return false;
        string payload = content[(comma + 1)..].Replace("\r", "").Replace("\n", "");
        if (payload.Any(char.IsWhiteSpace) || payload.Length % 4 != 0)
            return false;
        try
        {
            data = Convert.FromBase64String(payload);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static ulong SipHash13(ReadOnlySpan<byte> bytes) => SipHash13(bytes, null);

    private static ulong SipHash13(ReadOnlySpan<byte> bytes, ulong? lengthPrefix)
    {
        ulong v0 = 0x736f6d6570736575, v1 = 0x646f72616e646f6d;
        ulong v2 = 0x6c7967656e657261, v3 = 0x7465646279746573;
        int length = bytes.Length;
        if (lengthPrefix is ulong prefix)
        {
            Compress(prefix);
            length += sizeof(ulong);
        }
        while (bytes.Length >= sizeof(ulong))
        {
            Compress(BinaryPrimitives.ReadUInt64LittleEndian(bytes));
            bytes = bytes[sizeof(ulong)..];
        }

        ulong final = (ulong)(length & 0xff) << 56;
        for (int i = 0; i < bytes.Length; i++)
            final |= (ulong)bytes[i] << (8 * i);
        Compress(final);
        v2 ^= 0xff;
        Round();
        Round();
        Round();
        return v0 ^ v1 ^ v2 ^ v3;

        void Compress(ulong word)
        {
            v3 ^= word;
            Round();
            v0 ^= word;
        }

        void Round()
        {
            v0 = unchecked(v0 + v1);
            v1 = BitOperations.RotateLeft(v1, 13) ^ v0;
            v0 = BitOperations.RotateLeft(v0, 32);
            v2 = unchecked(v2 + v3);
            v3 = BitOperations.RotateLeft(v3, 16) ^ v2;
            v0 = unchecked(v0 + v3);
            v3 = BitOperations.RotateLeft(v3, 21) ^ v0;
            v2 = unchecked(v2 + v1);
            v1 = BitOperations.RotateLeft(v1, 17) ^ v2;
            v2 = BitOperations.RotateLeft(v2, 32);
        }
    }
}
