using System.Security.Cryptography;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public enum TierE2eKind { Mqtt, Snapshot, Ops, Settings, Blob }

public sealed class TierE2eKeys : IDisposable
{
    public const string SettingKey = "e2e_key";
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int HeaderSize = 4 + NonceSize;
    private static ReadOnlySpan<byte> Magic => "TZE1"u8;
    private readonly byte[] mqtt, webDav, blobName;
    private bool disposed;
    public string Fingerprint { get; }

    private TierE2eKeys(ReadOnlySpan<byte> master)
    {
        mqtt = HMACSHA256.HashData(master, "tiez-e2e-v1 mqtt"u8);
        webDav = HMACSHA256.HashData(master, "tiez-e2e-v1 webdav"u8);
        blobName = HMACSHA256.HashData(master, "tiez-e2e-v1 blob-name"u8);
        string hex = Convert.ToHexString(SHA256.HashData(master).AsSpan(0, 4));
        Fingerprint = hex[..4] + "-" + hex[4..];
    }

    public static string GenerateKey()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        try { return Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_'); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static TierE2eKeys? Parse(string text)
    {
        string normalized = string.Concat(text.Where(ch => !char.IsWhiteSpace(ch)))
            .TrimEnd('=').Replace('-', '+').Replace('_', '/');
        if (normalized.Length != 43)
            return null;
        Span<byte> master = stackalloc byte[32];
        try
        {
            return Convert.TryFromBase64String(normalized + "=", master, out int count) && count == master.Length
                ? new(master) : null;
        }
        finally { CryptographicOperations.ZeroMemory(master); }
    }

    public static TierE2eKeys? FromSettings(AppSettings settings)
    {
        if (settings.UnavailableKeys.Contains(SettingKey))
            throw new InvalidDataException("The stored E2E key is unavailable.");
        string value = settings.Get(SettingKey) ?? "";
        return string.IsNullOrWhiteSpace(value) ? null :
            Parse(value) ?? throw new InvalidDataException("The configured E2E key is invalid.");
    }

    public static string? GetFingerprint(string key)
    {
        using var parsed = Parse(key);
        return parsed?.Fingerprint;
    }

    public static async Task<string?> ReadFingerprintAsync(ISettingsStore settings, CancellationToken cancellationToken = default)
    {
        using var keys = FromSettings(await settings.LoadAsync(cancellationToken).ConfigureAwait(false));
        return keys?.Fingerprint;
    }

    public static async Task<string> RotateAsync(ISettingsStore settings, CancellationToken cancellationToken = default)
    {
        string key = GenerateKey();
        await settings.SaveAsync(new Dictionary<string, string> { [SettingKey] = key }, cancellationToken).ConfigureAwait(false);
        return key;
    }

    public static async Task DisableAsync(ISettingsStore settings, CancellationToken cancellationToken = default)
    {
        var configuration = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (configuration.UnavailableKeys.Contains(SettingKey))
            throw new InvalidDataException("The stored E2E key is unavailable.");
        await settings.SaveAsync(new Dictionary<string, string> { [SettingKey] = "" }, cancellationToken).ConfigureAwait(false);
    }

    public byte[] Seal(TierE2eKind kind, ReadOnlySpan<byte> plaintext)
    {
        Span<byte> nonce = stackalloc byte[NonceSize];
        RandomNumberGenerator.Fill(nonce);
        return Seal(kind, plaintext, nonce);
    }

    internal byte[] Seal(TierE2eKind kind, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> nonce)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (nonce.Length != NonceSize)
            throw new ArgumentException("Invalid E2E nonce length.", nameof(nonce));
        byte[] packed = new byte[HeaderSize + plaintext.Length + TagSize];
        Magic.CopyTo(packed);
        nonce.CopyTo(packed.AsSpan(4));
        using var cipher = new AesGcm(kind == TierE2eKind.Mqtt ? mqtt : webDav, TagSize);
        cipher.Encrypt(nonce, plaintext, packed.AsSpan(HeaderSize, plaintext.Length), packed.AsSpan(HeaderSize + plaintext.Length),
            AssociatedData(kind));
        return packed;
    }

    public byte[]? Open(TierE2eKind kind, ReadOnlySpan<byte> packed)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (packed.Length < HeaderSize + TagSize || !IsSealed(packed))
            return null;
        byte[] plaintext = new byte[packed.Length - HeaderSize - TagSize];
        try
        {
            using var cipher = new AesGcm(kind == TierE2eKind.Mqtt ? mqtt : webDav, TagSize);
            cipher.Decrypt(packed.Slice(4, NonceSize), packed.Slice(HeaderSize, plaintext.Length), packed[^TagSize..], plaintext,
                AssociatedData(kind));
            return plaintext;
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(plaintext);
            return null;
        }
    }

    public string BlobName(ReadOnlySpan<byte> plaintext)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return Convert.ToHexStringLower(HMACSHA256.HashData(blobName, plaintext));
    }

    public static bool IsSealed(ReadOnlySpan<byte> bytes) => bytes.StartsWith(Magic);

    private static ReadOnlySpan<byte> AssociatedData(TierE2eKind kind) => kind switch
    {
        TierE2eKind.Mqtt => "tiez-e2e-v1/mqtt"u8, TierE2eKind.Snapshot => "tiez-e2e-v1/snapshot"u8,
        TierE2eKind.Ops => "tiez-e2e-v1/ops"u8, TierE2eKind.Settings => "tiez-e2e-v1/settings"u8,
        TierE2eKind.Blob => "tiez-e2e-v1/blob"u8, _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    public void Dispose()
    {
        disposed = true;
        CryptographicOperations.ZeroMemory(mqtt);
        CryptographicOperations.ZeroMemory(webDav);
        CryptographicOperations.ZeroMemory(blobName);
    }
}
