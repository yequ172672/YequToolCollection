using YequToolCollection.Features.Yanzi.Commands;

namespace YequToolCollection.Features.Yanzi.Search;

public interface IFileSearchProvider
{
    Task<IReadOnlyList<CommandDescriptor>> SearchAsync(string query, int limit, CancellationToken cancellationToken);
}
