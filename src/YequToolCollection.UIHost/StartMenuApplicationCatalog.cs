using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.Yanzi.Commands;
using YequToolCollection.Features.Yanzi.Search;

namespace YequToolCollection.UIHost;

internal sealed class StartMenuApplicationCatalog : IApplicationCatalog
{
    private Task<IReadOnlyList<CommandDescriptor>>? catalog;

    public Task<IReadOnlyList<CommandDescriptor>> GetApplicationsAsync(CancellationToken cancellationToken)
    {
        if (catalog is null || catalog.IsFaulted) catalog = ScanAsync();
        return catalog.WaitAsync(cancellationToken);
    }

    private static async Task<IReadOnlyList<CommandDescriptor>> ScanAsync()
    {
        var entries = await StartAppScanner.ScanAsync().ConfigureAwait(false);
        return AppEntry.FlattenApplications(entries).Select(app =>
            new CommandDescriptor(app.LaunchTarget, app.Name, CommandKind.Application)
            { OpenTarget = app.LaunchTarget, Description = app.LaunchTarget }).ToArray();
    }
}
