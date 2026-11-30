namespace YequToolCollection.Features.Yanzi.Search;

public sealed record PrefixQuery(string Prefix, string Argument)
{
    public static PrefixQuery? Parse(string? input, IEnumerable<string> prefixes)
    {
        var query = input?.Trim() ?? "";
        var prefix = prefixes.Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Where(value => query.StartsWith(value, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(value => value.Length)
            .FirstOrDefault();

        return prefix is null ? null : new(prefix, query[prefix.Length..].Trim());
    }
}
