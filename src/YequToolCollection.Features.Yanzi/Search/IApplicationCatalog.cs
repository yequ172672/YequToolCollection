using YequToolCollection.Features.Yanzi.Commands;

namespace YequToolCollection.Features.Yanzi.Search;

public interface IApplicationCatalog
{
    Task<IReadOnlyList<CommandDescriptor>> GetApplicationsAsync(CancellationToken cancellationToken);
}
