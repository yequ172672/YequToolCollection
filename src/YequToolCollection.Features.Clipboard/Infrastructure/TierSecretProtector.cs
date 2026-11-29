using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class TierSecretProtector : ISecretProtector, IDisposable
{
    internal static readonly IReadOnlyList<string> ProtectedSettingKeys = Array.AsReadOnly<string>(
    [
        "mqtt_password", "mqtt_username", "ai_profiles",
        "cloud_sync_api_key", "cloud_sync_webdav_password", "e2e_key",
        GoogleOAuthClient.ClientSecretKey, GoogleOAuthClient.SessionKey
    ]);

    private const string ModernPrefix = "enc1:";
    private const string DpapiPrefix = "dpapi:";
    private const string PlainPrefix = "plain:";
    private const int KeyLength = 32;
    private const int NonceLength = 12;
    private const int TagLength = 16;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly string keyPath;
    private readonly bool portable;
    private readonly bool allowKeyCreation;
    private readonly object gate = new();
    private byte[]? key;
    private bool disposed;

    public TierSecretProtector(string profileDirectory, bool portable = false, bool allowKeyCreation = true)
    {
        keyPath = Path.Combine(Path.GetFullPath(profileDirectory), "master.key.dpapi");
        this.portable = portable;
        this.allowKeyCreation = allowKeyCreation;
    }

    public string Protect(string literal)
    {
        if (portable)
            return EncodePlain(literal);

        lock (gate)
        {
            byte[] plaintext = Utf8.GetBytes(literal);
            try
            {
                using var cipher = new AesGcm(GetKey(create: true), TagLength);
                byte[] packed = new byte[NonceLength + plaintext.Length + TagLength];
                RandomNumberGenerator.Fill(packed.AsSpan(0, NonceLength));
                cipher.Encrypt(packed.AsSpan(0, NonceLength), plaintext,
                    packed.AsSpan(NonceLength, plaintext.Length), packed.AsSpan(packed.Length - TagLength));
                return ModernPrefix + Convert.ToBase64String(packed);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    public bool TryUnprotect(string stored, out string literal)
    {
        literal = "";
        try
        {
            if (stored.StartsWith(PlainPrefix, StringComparison.Ordinal))
                literal = stored[PlainPrefix.Length..];
            else if (stored.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                literal = DecodeDpapi(stored);
            else if (stored.StartsWith(ModernPrefix, StringComparison.Ordinal))
            {
                lock (gate)
                    literal = DecodeModern(stored);
                // Older Windows versions wrapped authentic DPAPI envelopes in AES-GCM.
                if (literal.StartsWith(DpapiPrefix, StringComparison.Ordinal))
                {
                    try { literal = DecodeDpapi(literal); }
                    catch (Exception error) when (IsUnavailable(error)) { }
                }
            }
            else
                literal = stored;
            return true;
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return false;
        }
    }

    internal static string EncodePlain(string literal) =>
        IsEnvelope(literal) ? PlainPrefix + literal : literal;

    internal static string ProtectWithDpapi(string literal)
    {
        byte[] plaintext = Utf8.GetBytes(literal);
        try { return DpapiPrefix + Convert.ToBase64String(WindowsDpapi.Protect(plaintext)); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    internal static bool IsEnvelope(string value) =>
        value.StartsWith(ModernPrefix, StringComparison.Ordinal) ||
        value.StartsWith(DpapiPrefix, StringComparison.Ordinal) ||
        value.StartsWith(PlainPrefix, StringComparison.Ordinal);

    private static bool IsUnavailable(Exception error) =>
        error is FormatException or IOException or UnauthorizedAccessException or CryptographicException or DecoderFallbackException;

    private string DecodeModern(string stored)
    {
        byte[] packed = Convert.FromBase64String(stored[ModernPrefix.Length..]);
        if (packed.Length < NonceLength + TagLength)
            throw new FormatException("Invalid AES-GCM envelope.");
        byte[] plaintext = new byte[packed.Length - NonceLength - TagLength];
        try
        {
            using var cipher = new AesGcm(GetKey(create: false), TagLength);
            cipher.Decrypt(packed.AsSpan(0, NonceLength), packed.AsSpan(NonceLength, plaintext.Length),
                packed.AsSpan(packed.Length - TagLength), plaintext);
            return Utf8.GetString(plaintext);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static string DecodeDpapi(string stored)
    {
        byte[] plaintext = WindowsDpapi.Unprotect(Convert.FromBase64String(stored[DpapiPrefix.Length..]));
        try { return Utf8.GetString(plaintext); }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    private byte[] GetKey(bool create)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (key is not null)
            return key;
        try { return key = LoadKey(); }
        catch (FileNotFoundException) when (create && allowKeyCreation)
        {
            byte[] candidate = RandomNumberGenerator.GetBytes(KeyLength);
            string temp = keyPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    stream.Write(WindowsDpapi.Protect(candidate));
                    stream.Flush(flushToDisk: true);
                }
                try { File.Move(temp, keyPath); }
                catch (IOException) when (File.Exists(keyPath)) { }
                return key = LoadKey();
            }
            finally
            {
                CryptographicOperations.ZeroMemory(candidate);
                File.Delete(temp);
            }
        }
    }

    private byte[] LoadKey()
    {
        byte[] clear = WindowsDpapi.Unprotect(File.ReadAllBytes(keyPath));
        if (clear.Length == KeyLength)
            return clear;
        CryptographicOperations.ZeroMemory(clear);
        throw new CryptographicException("Invalid TieZ master key length.");
    }

    public void Dispose()
    {
        lock (gate)
        {
            disposed = true;
            if (key is not null)
                CryptographicOperations.ZeroMemory(key);
            key = null;
        }
    }
}

internal static class WindowsDpapi
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Length;
        public nint Data;
    }

    private const uint UiForbidden = 1;

    internal static byte[] Protect(byte[] data) => Transform(data, protect: true);
    internal static byte[] Unprotect(byte[] data) => Transform(data, protect: false);

    private static byte[] Transform(byte[] data, bool protect)
    {
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var input = new DataBlob { Length = data.Length, Data = pin.AddrOfPinnedObject() };
        var output = default(DataBlob);
        try
        {
            bool success = protect
                ? CryptProtectData(ref input, null, 0, 0, 0, UiForbidden, out output)
                : CryptUnprotectData(ref input, 0, 0, 0, 0, UiForbidden, out output);
            if (!success)
                throw new CryptographicException("Windows current-user DPAPI failed.", new Win32Exception());
            var result = new byte[output.Length];
            Marshal.Copy(output.Data, result, 0, result.Length);
            return result;
        }
        finally
        {
            pin.Free();
            if (output.Data != 0)
            {
                if (!protect)
                {
                    for (int i = 0; i < output.Length; i++)
                        Marshal.WriteByte(output.Data, i, 0);
                }
                LocalFree(output.Data);
            }
        }
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, nint description, nint entropy,
        nint reserved, nint prompt, uint flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint memory);
}
