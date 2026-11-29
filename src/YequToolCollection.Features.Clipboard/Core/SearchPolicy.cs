using System.Globalization;
using System.Text;

namespace YequToolCollection.Features.Clipboard.Core;

public enum SearchScope { All, Tag, Note }

public sealed record ParsedSearchQuery(string Term, SearchScope Scope)
{
    public bool IsSearch => Scope != SearchScope.All || Term.Length != 0;

    public static ParsedSearchQuery Parse(string raw)
    {
        string text = raw.Trim().ToLowerInvariant();
        if (text.StartsWith("tag:", StringComparison.Ordinal))
            return new(text[4..].Trim(), SearchScope.Tag);
        if (text.StartsWith("note:", StringComparison.Ordinal))
            return new(text[5..].Trim(), SearchScope.Note);
        return new(text, SearchScope.All);
    }
}

public static class SearchPolicy
{
    public const int ResultLimit = 500;
    private static readonly Lazy<Dictionary<int, string>> Pinyin = new(LoadPinyin);

    public static int Rank(ClipboardEntry entry, ParsedSearchQuery query)
    {
        int metadata = MetadataScore(entry.Note, entry.Tags, query);
        int body = query.Scope == SearchScope.All ? BodyScore(entry, query.Term) : 0;
        return Combine(metadata, body, query.Scope);
    }

    public static int Combine(int metadata, int body, SearchScope scope) => scope == SearchScope.All
        ? (metadata > 0 ? 4 + metadata : body)
        : metadata;

    public static int MetadataScore(string note, IEnumerable<string> tags, ParsedSearchQuery query)
    {
        string term = query.Term;
        if (query.Scope == SearchScope.Tag)
            return term.Length > 0 && tags.Any(tag => TagPolicy.EqualsAsciiIgnoreCase(tag, term)) ? 4 : 0;
        if (term.Length == 0)
            return query.Scope == SearchScope.Note && !string.IsNullOrWhiteSpace(note) ? 4 : 0;
        int score = FuzzyScore(note, term, true);
        if (query.Scope == SearchScope.Note)
            return score;
        return Math.Max(score, tags.Select(tag => FuzzyScore(tag, term, true)).DefaultIfEmpty().Max());
    }

    public static int BodyScore(ClipboardEntry entry, string term)
    {
        int source = FuzzyScore(entry.SourceApp, term, false);
        if (!entry.ContentType.IsText())
            return source;
        return Math.Max(source, Math.Max(FuzzyScore(entry.Content, term, false), FuzzyScore(entry.Preview, term, false)));
    }

    public static int FuzzyScore(string value, string term, bool allowPinyin)
    {
        value = value.Trim().ToLowerInvariant();
        if (value.Length == 0 || term.Length == 0)
            return 0;
        if (value == term)
            return 4;
        if (value.Contains(term, StringComparison.Ordinal))
            return 3;

        var wanted = term.EnumerateRunes().ToArray();
        if (wanted.Length < 2)
            return 0;
        if (allowPinyin && term.All(char.IsAsciiLetter) && PinyinMatches(value, term))
            return 2;

        var runes = value.EnumerateRunes().ToArray();
        int budget = wanted.Length * 2 + 2;
        for (int start = 0; start < runes.Length; start++)
        {
            if (runes[start] != wanted[0])
                continue;
            int next = 1;
            for (int i = start + 1; i < runes.Length && i - start <= budget; i++)
            {
                if (runes[i] == wanted[next] && ++next == wanted.Length)
                    return 1;
            }
        }
        return 0;
    }

    private static bool PinyinMatches(string value, string term)
    {
        var initials = new StringBuilder();
        var full = new StringBuilder();
        bool hasPinyin = false;
        foreach (var rune in value.EnumerateRunes())
        {
            if (!rune.IsAscii && Pinyin.Value.TryGetValue(rune.Value, out string? syllable))
            {
                initials.Append(syllable[0]);
                full.Append(syllable);
                hasPinyin = true;
            }
            else
            {
                char letter = rune.IsAscii && char.IsAsciiLetterOrDigit((char)rune.Value) ? (char)rune.Value : ' ';
                initials.Append(letter);
                full.Append(letter);
            }
        }
        return hasPinyin && (initials.ToString().Contains(term, StringComparison.Ordinal) ||
            full.ToString().Contains(term, StringComparison.Ordinal));
    }

    private static Dictionary<int, string> LoadPinyin()
    {
        using var resource = typeof(SearchPolicy).Assembly.GetManifestResourceStream("YequToolCollection.Features.Clipboard.Core.Pinyin");
        using var reader = new StreamReader(resource ?? throw new InvalidOperationException("Missing pinyin data."));
        var pinyin = new Dictionary<int, string>();
        while (reader.ReadLine() is { } line)
        {
            if (line.Length == 0 || line[0] == '#')
                continue;
            int separator = line.IndexOf(' ');
            pinyin.Add(int.Parse(line.AsSpan(0, separator), NumberStyles.HexNumber, CultureInfo.InvariantCulture),
                line[(separator + 1)..]);
        }
        return pinyin;
    }
}
