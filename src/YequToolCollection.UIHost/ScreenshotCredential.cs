using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;

namespace YequToolCollection.UIHost;

internal static class ScreenshotCredential
{
    public static async Task<string> ProtectAsync(string key)
    {
        var data = CryptographicBuffer.ConvertStringToBinary(key, BinaryStringEncoding.Utf8);
        var encrypted = await new DataProtectionProvider("LOCAL=user").ProtectAsync(data);
        return CryptographicBuffer.EncodeToBase64String(encrypted);
    }

    public static async Task<string?> ReadAsync(string? protectedKey)
    {
        if (string.IsNullOrEmpty(protectedKey)) return null;
        var encrypted = CryptographicBuffer.DecodeFromBase64String(protectedKey);
        var data = await new DataProtectionProvider().UnprotectAsync(encrypted);
        return CryptographicBuffer.ConvertBinaryToString(BinaryStringEncoding.Utf8, data);
    }
}
