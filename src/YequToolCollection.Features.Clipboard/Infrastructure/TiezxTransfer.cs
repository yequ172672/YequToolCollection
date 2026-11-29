using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record TransferReport(int Transferred, int Excluded);

/// <summary>Tier's authenticated v1 text-history transfer format.</summary>
public sealed class TiezxTransfer(TierStorage storage)
{
    internal const int MaxRows = 50_000;
    internal const int MaxPayloadBytes = 64 * 1024 * 1024;
    private const int HeaderSize = 36;
    private const int TagSize = 16;
    private const int MaxFileBytes = MaxPayloadBytes + HeaderSize + TagSize;
    private static ReadOnlySpan<byte> Magic => "TIEZXFR\u0001"u8;
    internal static readonly JsonSerializerOptions WireJson = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };

    public async Task<TransferReport> ExportAsync(string path, string password, CancellationToken cancellationToken = default)
    {
        var (plain, report) = await storage.History.ReadTransferAsync(cancellationToken).ConfigureAwait(false);
        byte[] encrypted;
        try { encrypted = Seal(plain, password); }
        finally { CryptographicOperations.ZeroMemory(plain); }
        cancellationToken.ThrowIfCancellationRequested();

        string target = Path.GetFullPath(path);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, $".tiezx-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(encrypted, cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
        return report;
    }

    public async Task<TransferReport> ImportAsync(string path, string password, bool acknowledgePlaintext,
        CancellationToken cancellationToken = default)
    {
        if (!acknowledgePlaintext)
            throw new InvalidOperationException("Confirm that ordinary history is stored as readable text in the destination.");

        byte[] encrypted;
        await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
        {
            if (stream.Length is < HeaderSize + TagSize or > MaxFileBytes)
                throw new InvalidDataException("Invalid transfer archive size.");
            encrypted = new byte[(int)stream.Length];
            await stream.ReadExactlyAsync(encrypted, cancellationToken).ConfigureAwait(false);
            if (stream.ReadByte() != -1)
                throw new InvalidDataException("The archive changed during the read.");
        }

        byte[] plain = Unseal(encrypted, password);
        Archive archive;
        try
        {
            archive = JsonSerializer.Deserialize<Archive>(plain, WireJson) ??
                throw new InvalidDataException("The archive has no payload.");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException("Invalid transfer archive contents.", error);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }

        if (archive.Entries is null || archive.Excluded < 0 || archive.Entries.Length > MaxRows)
            throw new InvalidDataException("Invalid transfer archive entries.");
        var entries = archive.Entries.Select(row => row?.ToEntry() ??
            throw new InvalidDataException("The archive contains a null entry.")).ToArray();
        await storage.History.ImportTransferAsync(entries, cancellationToken).ConfigureAwait(false);
        return new(entries.Length, archive.Excluded);
    }

    internal static byte[] Seal(ReadOnlySpan<byte> plaintext, string password)
    {
        if (plaintext.Length > MaxPayloadBytes)
            throw new InvalidDataException("The transfer archive exceeds 64 MiB.");
        byte[] bytes = new byte[HeaderSize + plaintext.Length + TagSize];
        Magic.CopyTo(bytes);
        RandomNumberGenerator.Fill(bytes.AsSpan(8, HeaderSize - 8));
        Span<byte> key = stackalloc byte[32];
        try
        {
            DeriveKey(password, bytes.AsSpan(8, 16), key);
            using var cipher = new AesGcm(key, TagSize);
            cipher.Encrypt(bytes.AsSpan(24, 12), plaintext, bytes.AsSpan(HeaderSize, plaintext.Length),
                bytes.AsSpan(HeaderSize + plaintext.Length), bytes.AsSpan(0, HeaderSize));
            return bytes;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    internal static byte[] Unseal(ReadOnlySpan<byte> bytes, string password)
    {
        if (bytes.Length is < HeaderSize + TagSize or > MaxFileBytes)
            throw new InvalidDataException("Invalid transfer archive size.");
        if (!bytes[..8].SequenceEqual(Magic))
            throw new InvalidDataException("Unsupported transfer archive format or version.");
        Span<byte> key = stackalloc byte[32];
        byte[] plaintext = new byte[bytes.Length - HeaderSize - TagSize];
        try
        {
            DeriveKey(password, bytes.Slice(8, 16), key);
            using var cipher = new AesGcm(key, TagSize);
            cipher.Decrypt(bytes.Slice(24, 12), bytes.Slice(HeaderSize, plaintext.Length), bytes[^TagSize..],
                plaintext, bytes[..HeaderSize]);
            return plaintext;
        }
        catch (CryptographicException error)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw new InvalidDataException("Wrong password or damaged transfer archive.", error);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static void DeriveKey(string password, ReadOnlySpan<byte> salt, Span<byte> key)
    {
        var utf8 = new UTF8Encoding(false, true);
        int length = utf8.GetByteCount(password);
        if (length is < 12 or > 1024)
            throw new ArgumentException("The password must be 12–1024 UTF-8 bytes.", nameof(password));
        Span<byte> bytes = stackalloc byte[length];
        try
        {
            utf8.GetBytes(password, bytes);
            Rfc2898DeriveBytes.Pbkdf2(bytes, salt, key, 600_000, HashAlgorithmName.SHA256);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Archive([property: JsonRequired] Entry?[] Entries, [property: JsonRequired] int Excluded);

    internal sealed record Entry
    {
        [JsonRequired] public long Id { get; init; }
        [JsonRequired] public string ContentType { get; init; } = "";
        [JsonRequired] public string Content { get; init; } = "";
        public string? HtmlContent { get; init; }
        public string? SourceAppPath { get; init; }
        [JsonRequired] public string SourceApp { get; init; } = "";
        [JsonRequired] public long Timestamp { get; init; }
        public long CreatedAt { get; init; }
        public long LastUsedAt { get; init; }
        public long SortAt { get; init; }
        [JsonRequired] public string Preview { get; init; } = "";
        [JsonRequired] public bool IsPinned { get; init; }
        public string[] Tags { get; init; } = [];
        public string Note { get; init; } = "";
        public int UseCount { get; init; }
        public bool IsExternal { get; init; }
        public long PinnedOrder { get; init; }
        public bool FilePreviewExists { get; init; }

        public static Entry FromEntry(ClipboardEntry entry) => new()
        {
            ContentType = entry.ContentType.ToStorage(), Content = entry.Content, HtmlContent = entry.HtmlContent,
            SourceApp = entry.SourceApp, Timestamp = entry.Timestamp, CreatedAt = entry.CreatedAt,
            LastUsedAt = entry.LastUsedAt, SortAt = entry.SortAt, Preview = entry.Preview,
            IsPinned = entry.IsPinned, Tags = entry.Tags.ToArray(), Note = entry.Note,
            UseCount = checked((int)entry.UseCount), PinnedOrder = entry.PinnedOrder
        };

        public ClipboardEntry ToEntry()
        {
            var type = ClipboardContentTypes.FromStorage(ContentType);
            if (IsExternal || type is null || !type.Value.IsText() || Content is null || Preview is null ||
                SourceApp is null || Note is null || Tags is null || Tags.Any(tag => tag is null))
                throw new InvalidDataException("Unsupported transfer archive entry.");

            return new()
            {
                ContentType = type.Value, Content = Content, HtmlContent = HtmlContent, SourceApp = SourceApp,
                Timestamp = Timestamp, CreatedAt = CreatedAt, LastUsedAt = LastUsedAt, SortAt = SortAt,
                Preview = Preview, IsPinned = IsPinned, Tags = Tags, Note = Note, UseCount = UseCount,
                PinnedOrder = PinnedOrder
            };
        }
    }
}
