using System.Text.Json;
using System.Text.RegularExpressions;

namespace YequToolCollection.Features.Clipboard.Core;

/// <summary>Applies capture settings before publishing attachments or writing an entry.</summary>
public static class CapturePolicy
{
    private static readonly TimeSpan RuleTimeout = TimeSpan.FromMilliseconds(50);

    public static ClipboardEntry? Apply(ClipboardEntry entry, AppSettings settings)
    {
        foreach (var policy in ReadPolicies(settings.Get("app.app_cleanup_policies")))
        {
            if (!Matches(policy, entry))
                continue;
            if (TagPolicy.EqualsAsciiIgnoreCase(policy.Action, "ignore"))
                return null;
            if (entry.ContentType.IsText())
            {
                var changed = ApplyRules(entry, policy.CleanupRules);
                if (changed is null)
                    return null;
                entry = changed;
            }
        }

        if (entry.ContentType.IsText())
        {
            var changed = ApplyRules(entry, settings.Get("app.cleanup_rules") ?? "");
            if (changed is null)
                return null;
            entry = changed;
        }
        return TagPolicy.AutoTag(ContentPolicy.ApplyBaiduShare(entry), settings);
    }

    private static PerAppPolicy[] ReadPolicies(string? json)
    {
        try { return json is null ? [] : JsonSerializer.Deserialize<PerAppPolicy[]>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public static bool Matches(PerAppPolicy policy, ClipboardEntry entry)
    {
        if (!policy.Enabled || (!TagPolicy.EqualsAsciiIgnoreCase(policy.Action, "ignore") &&
            !policy.ContentTypes.Contains(entry.ContentType)))
            return false;

        string name = policy.AppName.Trim();
        string path = policy.AppPath.Trim();
        string source = entry.SourceApp.Trim();
        string sourcePath = entry.SourceAppPath?.Trim() ?? "";
        return (path.Length > 0 &&
                (MatchesAppValue(path, sourcePath) || SameExecutable(path, source) || MatchesPackage(path, sourcePath))) ||
            (name.Length > 0 && (MatchesAppValue(name, source) || SameExecutable(name, sourcePath)));
    }

    private static bool MatchesAppValue(string rule, string value)
    {
        if (value.Length == 0)
            return false;
        if (rule.Length >= 2 && rule[0] == '/' && rule[^1] == '/')
        {
            try
            {
                if (Regex.IsMatch(value, rule[1..^1], RegexOptions.CultureInvariant, RuleTimeout))
                    return true;
            }
            catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException) { }
        }
        return TagPolicy.EqualsAsciiIgnoreCase(rule, value) || SameExecutable(rule, value);
    }

    private static bool SameExecutable(string rule, string source)
    {
        string left = ExecutableName(rule);
        return left.Length > 0 && TagPolicy.EqualsAsciiIgnoreCase(left, ExecutableName(source));

        static string ExecutableName(string value)
        {
            string name = value[(value.LastIndexOfAny(['\\', '/']) + 1)..].Trim();
            return name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? name[..^4].TrimEnd() : name;
        }
    }

    private static bool MatchesPackage(string appId, string processPath)
    {
        int separator = appId.IndexOf('!');
        if (separator <= 0)
            return false;
        string package = appId[..separator].Trim();
        int publisher = package.LastIndexOf('_');
        return publisher > 0 && publisher < package.Length - 1 &&
            processPath.Contains(package[..publisher], StringComparison.OrdinalIgnoreCase) &&
            processPath.Contains(package[(publisher + 1)..], StringComparison.OrdinalIgnoreCase);
    }

    private static ClipboardEntry? ApplyRules(ClipboardEntry entry, string rules)
    {
        string text = entry.Content;
        bool ignoreNext = false;
        bool appliedAnyRule = false;
        foreach (string line in ContentPolicy.NormalizeLineEndings(rules).Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith('#'))
            {
                var parts = line[1..].Split(':', 2, StringSplitOptions.TrimEntries);
                if (parts.Length == 2 && TagPolicy.EqualsAsciiIgnoreCase(parts[0], "action"))
                    ignoreNext = TagPolicy.EqualsAsciiIgnoreCase(parts[1], "ignore");
                continue;
            }

            bool ignore = ignoreNext;
            ignoreNext = false;
            int arrow = line.IndexOf("=>", StringComparison.Ordinal);
            if (arrow <= 0)
                continue;
            string pattern = line[..arrow].Trim();
            if (pattern.Length == 0)
                continue;
            try
            {
                var regex = new Regex(pattern, RegexOptions.CultureInvariant, RuleTimeout);
                appliedAnyRule = true;
                if (ignore)
                {
                    if (regex.IsMatch(text))
                        return null;
                    continue;
                }
                string replacement = line[(arrow + 2)..].Trim().Replace(@"\n", "\n").Replace(@"\r", "\r").Replace(@"\t", "\t");
                text = regex.Replace(text, replacement);
            }
            catch (Exception error) when (error is ArgumentException or RegexMatchTimeoutException) { }
        }

        if (!appliedAnyRule)
            return entry;
        if (string.IsNullOrWhiteSpace(text) || text == "__IGNORE_CAPTURE__")
            return null;
        text = text.Replace("\r\n", "\n");
        return entry with { Content = text, Preview = ContentPolicy.Preview(entry.ContentType, text) };
    }
}
