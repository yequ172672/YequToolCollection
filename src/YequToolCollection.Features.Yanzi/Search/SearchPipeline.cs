using YequToolCollection.Features.Yanzi.Commands;

namespace YequToolCollection.Features.Yanzi.Search;

public sealed class SearchPipeline(IApplicationCatalog? applications = null, IFileSearchProvider? files = null)
{
    public async Task<IReadOnlyList<SearchResult>> SearchAsync(string? input,
        IEnumerable<CommandDescriptor> extensions, int limit = 50, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        cancellationToken.ThrowIfCancellationRequested();
        var query = input?.Trim() ?? "";
        var local = extensions.Select(command => SearchRanking.Match(command, query))
            .OfType<SearchResult>().ToArray();
        var longestPrefix = local.Select(result => result.MatchedPrefix?.Length ?? 0)
            .DefaultIfEmpty(0).Max();
        if (longestPrefix > 0)
        {
            var prefixed = local.Where(result => result.MatchedPrefix?.Length == longestPrefix);
            return Order(prefixed, limit);
        }

        var applicationTask = applications?.GetApplicationsAsync(cancellationToken);
        var fileTask = query.Length == 0 ? null : files?.SearchAsync(query, limit, cancellationToken);
        await Task.WhenAll(applicationTask ?? Task.FromResult<IReadOnlyList<CommandDescriptor>>([]),
            fileTask ?? Task.FromResult<IReadOnlyList<CommandDescriptor>>([])).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var appResults = (applicationTask?.Result ?? []).Select(command => SearchRanking.Match(command, query))
            .OfType<SearchResult>();
        var fileResults = (fileTask?.Result ?? []).Select(command =>
            SearchRanking.Match(command, query) ?? new SearchResult(command, 100));
        return Order(local.Concat(appResults).Concat(fileResults), limit);
    }

    private static SearchResult[] Order(IEnumerable<SearchResult> results, int limit) => results
        .OrderByDescending(result => result.Score)
        .ThenBy(result => result.Command.Title, StringComparer.OrdinalIgnoreCase)
        .ThenBy(result => result.Command.Id, StringComparer.OrdinalIgnoreCase)
        .DistinctBy(result => (result.Command.Kind, result.Command.Id.ToUpperInvariant()))
        .Take(limit).ToArray();
}
