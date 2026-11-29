using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record LanPeer(string Id, string Name, long LastSeen);
public sealed record LanMessage(long Id, string Direction, string MsgType, string Content, long Timestamp,
    string SenderId, string SenderName, string? FilePath = null, string? BatchId = null, string? BatchName = null,
    int? BatchIndex = null, int? BatchTotal = null, long? BatchSize = null, long? FileSize = null);
public sealed record LanPairing(Uri Endpoint, string Token, string Key)
{
    public Uri QrPayload => new UriBuilder(Endpoint)
    {
        Query = "auth=" + Uri.EscapeDataString(Token), Fragment = "k=" + Uri.EscapeDataString(Key)
    }.Uri;

    public LanPairingQr CreateQrCode(int pixelsPerModule = 6) => LanPairingQr.Generate(QrPayload, pixelsPerModule);

    public static LanPairing Parse(Uri payload)
    {
        if (payload.Scheme is not ("http" or "https") || payload.UserInfo.Length != 0 ||
            LanTransferProtocol.Query(payload.Query, "auth") is not { Length: > 0 and <= 256 } token ||
            LanTransferProtocol.Query(payload.Fragment, "k") is not { } key)
            throw new ArgumentException("Invalid LAN transfer pairing payload.", nameof(payload));
        byte[] bytes = LanTransferProtocol.DecodeKey(key);
        CryptographicOperations.ZeroMemory(bytes);
        return new(new UriBuilder(payload) { Path = "/", Fragment = "", Query = "" }.Uri, token, key);
    }

    public override string ToString() => $"LAN transfer at {Endpoint}";
}

internal static class LanTransferProtocol
{
    internal static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
    internal static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int ChunkSize = 256 * 1024;
    internal const int Overhead = 32;
    internal const int MaxBody = 4 * 1024 * 1024;
    internal const long MaxFileSize = 2L * 1024 * 1024 * 1024;

    internal static byte[] DecodeKey(string key)
    {
        if (key.Length != 43)
            throw new ArgumentException("Invalid LAN transfer key.", nameof(key));
        byte[] bytes;
        try { bytes = Convert.FromBase64String(key.Replace('-', '+').Replace('_', '/') + "="); }
        catch (FormatException error) { throw new ArgumentException("Invalid LAN transfer key.", nameof(key), error); }
        if (bytes.Length != 32)
            throw new ArgumentException("Invalid LAN transfer key.", nameof(key));
        return bytes;
    }

    internal static byte[] Seal(ReadOnlySpan<byte> key, string kind, ReadOnlySpan<byte> plaintext)
    {
        byte[] output = new byte[plaintext.Length + Overhead];
        "TZL1"u8.CopyTo(output);
        Span<byte> nonce = output.AsSpan(4, 12);
        RandomNumberGenerator.Fill(nonce);
        using var cipher = new AesGcm(key, 16);
        cipher.Encrypt(nonce, plaintext, output.AsSpan(16, plaintext.Length), output.AsSpan(output.Length - 16),
            Encoding.ASCII.GetBytes("tiez-lan-v1/" + kind));
        return output;
    }

    internal static byte[] Open(ReadOnlySpan<byte> key, string kind, ReadOnlySpan<byte> box)
    {
        if (box.Length < Overhead || !box.StartsWith("TZL1"u8))
            throw new InvalidDataException("Invalid LAN transfer frame.");
        byte[] output = new byte[box.Length - Overhead];
        try
        {
            using var cipher = new AesGcm(key, 16);
            cipher.Decrypt(box.Slice(4, 12), box.Slice(16, output.Length), box[^16..], output,
                Encoding.ASCII.GetBytes("tiez-lan-v1/" + kind));
            return output;
        }
        catch (CryptographicException error)
        {
            CryptographicOperations.ZeroMemory(output);
            throw new InvalidDataException("Invalid LAN transfer frame.", error);
        }
    }

    internal static string DownloadKind(long index, bool last) => FormattableString.Invariant($"download/{index}/{(last ? 1 : 0)}");

    internal static byte[] UploadBody<T>(T metadata, ReadOnlySpan<byte> bytes)
    {
        byte[] info = JsonSerializer.SerializeToUtf8Bytes(metadata, Json);
        byte[] result = new byte[4 + info.Length + bytes.Length];
        BinaryPrimitives.WriteInt32BigEndian(result, info.Length);
        info.CopyTo(result.AsSpan(4));
        bytes.CopyTo(result.AsSpan(4 + info.Length));
        return result;
    }

    internal static (T Metadata, ReadOnlyMemory<byte> Bytes) ParseUpload<T>(byte[] payload) where T : class
    {
        if (payload.Length < 4)
            throw new InvalidDataException("Invalid LAN upload frame.");
        int length = BinaryPrimitives.ReadInt32BigEndian(payload);
        if (length < 0 || length > Math.Min(payload.Length - 4, 16 * 1024))
            throw new InvalidDataException("Invalid LAN upload metadata length.");
        return (JsonSerializer.Deserialize<T>(payload.AsSpan(4, length), Json) ??
            throw new InvalidDataException("Invalid LAN upload metadata."), payload.AsMemory(4 + length));
    }

    internal static string? Query(string query, string name)
    {
        foreach (string pair in query.TrimStart('?', '#').Split('&'))
        {
            int equal = pair.IndexOf('=');
            if (equal > 0 && pair.AsSpan(0, equal).SequenceEqual(name))
                return Uri.UnescapeDataString(pair[(equal + 1)..]);
        }
        return null;
    }

    internal static bool IsLanAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal || address.IsIPv6UniqueLocal)
            return true;
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        return address.GetAddressBytes() is [var first, var second, _, _] && (first == 10 ||
            first == 172 && second is >= 16 and <= 31 || first == 192 && second == 168 || first == 169 && second == 254);
    }

    internal sealed record Chat(string Content, string SenderId, string SenderName);
    internal sealed record Chunk(string UploadId, int ChunkIndex, int TotalChunks, string FileName, string SenderId,
        string SenderName, long TotalSize, string? BatchId = null, string? BatchName = null,
        int? BatchIndex = null, int? BatchTotal = null, long? BatchSize = null);
}
