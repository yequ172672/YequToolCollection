using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace YequToolCollection.Features.Clipboard.Core;

public static class TagPolicy
{
    private static readonly TimeSpan MatchTimeout = TimeSpan.FromMilliseconds(50);
    private static readonly Dictionary<string, Regex> AutoTagPatterns = new(StringComparer.Ordinal)
    {
        ["url"] = Pattern(@"(?i)(?:[a-z][a-z0-9+.-]*://|www\.)\S+"),
        ["phone"] = Pattern(@"(?:\+?86)?[-\s(]*1[3-9]\d[-\s)]*\d{4}[-\s]*\d{4}"),
        ["idcard"] = Pattern(@"\b[1-9]\d{5}[1-9]\d{3}(?:0\d|1[0-2])(?:[012]\d|3[01])\d{3}[0-9Xx]\b"),
        ["email"] = Pattern(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}"),
        ["secret"] = Pattern(@"(?i)(?:(?:sk|pk|ghp|gho|github_pat|AIza|AKIA|ya29)[-_][\w-]{20,}|(?:password|secret|api[_-]?key|access[_-]?key|token|bearer)[\s:=]+[\w-]{16,})")
    };

    public static string[] Normalize(IEnumerable<string> tags) =>
        tags.Select(tag => tag.Trim()).Where(tag => tag.Length > 0).Distinct(StringComparer.Ordinal).ToArray();

    // Tier rejects the whole JSON array if any element is malformed or non-string.
    public static string[] ReadJson(string json)
    {
        try
        {
            var tags = JsonSerializer.Deserialize<string[]>(json);
            return tags is null || tags.Any(tag => tag is null) ? [] : tags;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static bool IsSensitive(IEnumerable<string> tags) =>
        tags.Any(tag => EqualsAsciiIgnoreCase(tag, "sensitive") || tag == "密码" || EqualsAsciiIgnoreCase(tag, "password"));

    public static bool EqualsAsciiIgnoreCase(string a, string b)
    {
        if (a.Length != b.Length)
            return false;
        for (int i = 0; i < a.Length; i++)
        {
            char left = a[i], right = b[i];
            if (left != right && Fold(left) != Fold(right))
                return false;
        }
        return true;

        static char Fold(char c) => char.IsAsciiLetterUpper(c) ? (char)(c + 'a' - 'A') : c;
    }

    public static ClipboardEntry AutoTag(ClipboardEntry entry, AppSettings settings)
    {
        if (!entry.ContentType.IsText() || !settings.Enabled("app.privacy_auto_tag_sensitive") ||
            IsSensitive(entry.Tags))
            return entry;
        string[] kinds = (settings.Get("app.privacy_protection_kinds") ?? "").Split(',', StringSplitOptions.TrimEntries);
        string[] custom = ContentPolicy.NormalizeLineEndings(settings.Get("app.privacy_protection_custom_rules") ?? "")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return ContainsSensitiveInfo(entry.Content, kinds, custom)
            ? entry with { Tags = [.. entry.Tags, "sensitive"] } : entry;
    }

    public static bool ContainsSensitiveInfo(string text, IEnumerable<string> kinds, IEnumerable<string> customRules)
    {
        int bytes = Encoding.UTF8.GetByteCount(text);
        if (bytes > 5000 || text.StartsWith("data:", StringComparison.Ordinal))
            return false;

        foreach (string kind in kinds)
        {
            if (AutoTagPatterns.TryGetValue(kind, out var pattern) && Matches(pattern, text))
                return true;
            if (kind == "password" && bytes is >= 8 and <= 64 && !text.Contains(' ') && !text.Contains('\n'))
            {
                var chars = text.EnumerateRunes().ToArray();
                if (chars.Any(Rune.IsUpper) && chars.Any(Rune.IsLower) && chars.Any(Rune.IsNumber) &&
                    chars.Any(rune => !Rune.IsLetterOrDigit(rune) && !Rune.IsNumber(rune)))
                    return true;
            }
        }
        foreach (string rule in customRules)
        {
            try
            {
                if (Matches(Pattern(rule), text))
                    return true;
            }
            catch (ArgumentException)
            {
                // Tier ignores invalid user-configured patterns.
            }
        }
        return false;
    }

    private static Regex Pattern(string pattern) => new(pattern, RegexOptions.CultureInvariant, MatchTimeout);

    private static bool Matches(Regex pattern, string text)
    {
        try { return pattern.IsMatch(text); }
        catch (RegexMatchTimeoutException) { return false; }
    }
}

public static class RetentionPolicy
{
    public const int DefaultLimit = 500;
    public static int? Limit(AppSettings settings) => settings.Enabled("app.persistent_limit_enabled")
        ? Math.Max(0, settings.Integer("app.persistent_limit", DefaultLimit)) : null;

    public static long? ImageCutoff(AppSettings settings, long now) => settings.Enabled("app.keep_images")
        ? null : now - Math.Clamp(settings.Integer("app.image_retention_hours", 24), 1, 720) * 3_600_000L;

    public static bool CanEvict(ClipboardEntry entry) =>
        !entry.IsPinned && entry.Tags.Count == 0 && entry.ContentType != ClipboardContentType.Image;

    public static bool MatchesClear(ClipboardEntry entry, HistoryClearFilter filter) =>
        !entry.IsPinned && (filter.ContentType is null || filter.ContentType == entry.ContentType) &&
        (filter.CreatedAtOrBefore is null || (entry.CreatedAt > 0 ? entry.CreatedAt : entry.Timestamp) <= filter.CreatedAtOrBefore) &&
        (filter.Tag is null ? entry.Tags.Count == 0 && (!filter.PreserveNotes || entry.Note.Length == 0)
            : entry.Tags.Any(tag => TagPolicy.EqualsAsciiIgnoreCase(tag, filter.Tag)));
}
