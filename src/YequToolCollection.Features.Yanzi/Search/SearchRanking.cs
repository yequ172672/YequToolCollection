using YequToolCollection.Features.Yanzi.Commands;

namespace YequToolCollection.Features.Yanzi.Search;

public static class SearchRanking
{
    public static SearchResult? Match(CommandDescriptor command, string query)
    {
        if (query.Length == 0)
            return new(command, 1);

        var prefix = PrefixQuery.Parse(query, command.QueryPrefixes);
        if (prefix is not null)
        {
            return (prefix.Argument.Length == 0
                ? new SearchResult(command, 260, prefix.Argument)
                : new SearchResult(command, 300, prefix.Argument)) with { MatchedPrefix = prefix.Prefix };
        }

        if (command.QueryPrefixes.Any(value => Contains(value, query)))
            return new(command, 260);

        if (command.Title.Equals(query, StringComparison.OrdinalIgnoreCase))
            return new(command, 250);

        if (command.Title.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return new(command, 240);

        if (Contains(command.Title, query))
            return new(command, 220);

        if (Contains(command.Id, query))
            return new(command, 210);

        if (PinyinSearch.Matches(command.Title, query))
            return new(command, 200);

        if (Contains(command.Description, query))
            return new(command, 160);

        if (command.Keywords.Any(value => Contains(value, query) || PinyinSearch.Matches(value, query)))
            return new(command, 140);

        return Contains(command.Category, query) ? new(command, 120) : null;
    }

    private static bool Contains(string? value, string query) =>
        value?.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
}
