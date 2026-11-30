namespace YequToolCollection.Contracts.Core;

public interface IUtilityModule : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken);
    Task StartAsync(CancellationToken cancellationToken);
    Task ActivateAsync(string command, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public sealed record ModuleContext(string ProfileDirectory, IRunnerServices Runner);
public sealed record ModuleCommand(string ModuleId, string Command);
