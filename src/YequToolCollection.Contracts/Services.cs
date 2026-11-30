using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.Contracts.Core;

// Host implementations own their framework-specific views, dispatcher and settings navigation.
public interface IRunnerServices
{
    Task ReplaceInputAsync(InputConfiguration configuration, CancellationToken cancellationToken);
    Task<ForegroundTarget?> FreezeForegroundAsync(CancellationToken cancellationToken);
    Task<bool> IsForegroundValidAsync(ForegroundTarget target, CancellationToken cancellationToken);
    Task ReplaceTrayAsync(TrayConfiguration configuration, CancellationToken cancellationToken);
    Task RequestShutdownAsync(CancellationToken cancellationToken);
}
