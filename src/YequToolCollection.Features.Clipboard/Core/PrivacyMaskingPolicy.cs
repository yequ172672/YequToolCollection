using System.Text;
using System.Text.RegularExpressions;

namespace YequToolCollection.Features.Clipboard.Core;

public readonly record struct PrivacyMaskingOptions(int PrefixVisible, int SuffixVisible, bool MaskEmailDomain)
{
    public static PrivacyMaskingOptions FromSettings(AppSettings settings) => new(
        settings.Integer("app.sensitive_mask_prefix_visible", 3),
        settings.Integer("app.sensitive_mask_suffix_visible", 3),
        settings.Enabled("app.sensitive_mask_email_domain"));
}

public static partial class PrivacyMaskingPolicy
{
    public static bool ShouldMask(ClipboardEntry entry, AppSettings settings, bool revealed = false) =>
        !revealed && settings.Enabled("app.privacy_protection") && TagPolicy.IsSensitive(entry.Tags);

    public static string FormatPreview(string content, ClipboardContentType type, PrivacyMaskingOptions options)
    {
        if (content.Length == 0)
            return "";
        if (type == ClipboardContentType.Url)
        {
            int prefix = UrlScheme().Match(content).Length;
            return content[..prefix] + MaskMiddle(content[prefix..], options);
        }

        string email = content.Trim();
        if (Email().IsMatch(email))
        {
            int at = email.IndexOf('@');
            string domain = email[(at + 1)..];
            return MaskMiddle(email[..at], options) + "@" + (options.MaskEmailDomain ? MaskMiddle(domain, options) : domain);
        }
        return MaskMiddle(content, options);
    }

    private static string MaskMiddle(string content, PrivacyMaskingOptions options)
    {
        const string mask = "...";
        Rune[] characters = content.EnumerateRunes().ToArray();
        int available = characters.Length - 2;
        if (available <= 0)
            return mask;
        int prefix = Math.Clamp(options.PrefixVisible, 0, 20);
        int suffix = Math.Clamp(options.SuffixVisible, 0, 20);
        if (prefix + suffix > available)
        {
            prefix = available * prefix / (prefix + suffix);
            suffix = Math.Min(suffix, available - prefix);
        }

        var result = new StringBuilder();
        foreach (Rune character in characters.AsSpan(0, prefix))
            result.Append(character.ToString());
        result.Append(mask);
        foreach (Rune character in characters.AsSpan(characters.Length - suffix))
            result.Append(character.ToString());
        return result.ToString();
    }

    [GeneratedRegex(@"^[a-zA-Z][a-zA-Z0-9+.\-]*://", RegexOptions.NonBacktracking)]
    private static partial Regex UrlScheme();

    [GeneratedRegex(@"\A[^\s@]+@[^\s@]+\.[^\s@]+\z", RegexOptions.NonBacktracking)]
    private static partial Regex Email();
}
