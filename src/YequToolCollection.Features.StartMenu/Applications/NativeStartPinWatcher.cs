using System.IO;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Applications;

internal sealed class NativeStartPinWatcher : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(750);
    private readonly SynchronizationContext ui;
    private readonly Func<CancellationToken, Task> sync;
    private readonly Timer timer;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private bool dirty;
    private bool running;
    private bool disposed;
    private long dueAt;

    internal NativeStartPinWatcher(SynchronizationContext ui, Func<CancellationToken, Task> sync,
        IEnumerable<(string Directory, string Filter, bool Recursive)> sources)
    {
        this.ui = ui;
        this.sync = sync;
        timer = new(_ => ui.Post(SyncPending, null));
        foreach (var (directory, filter, recursive) in sources)
        {
            if (!Directory.Exists(directory)) continue;
            try
            {
                var watcher = new FileSystemWatcher(directory, filter)
                {
                    IncludeSubdirectories = recursive,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size
                };
                watchers.Add(watcher);
                watcher.Changed += Changed;
                watcher.Created += Changed;
                watcher.Deleted += Changed;
                watcher.Renamed += Changed;
                watcher.Error += (_, _) => QueueChange();
                watcher.EnableRaisingEvents = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                DiagnosticLog.Write($"Unable to watch native Start pins: {error.Message}");
            }
        }
        MarkDirty();
    }

    internal static IEnumerable<(string Directory, string Filter, bool Recursive)> WindowsSources()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string state = Path.Combine(local, "Packages", "Microsoft.Windows.StartMenuExperienceHost_cw5n1h2txyewy", "LocalState");
        yield return (state, "start*.bin", false);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.Programs), "*", true);
        yield return (Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "*", true);
    }

    private void Changed(object sender, FileSystemEventArgs args) => QueueChange();
    private void QueueChange() => ui.Post(_ => MarkDirty(), null);

    internal void MarkDirty()
    {
        if (disposed) return;
        dirty = true;
        dueAt = 0;
        RequestPending();
    }

    internal void RequestPending()
    {
        if (!dirty || running || disposed || dueAt != 0) return;
        dueAt = Environment.TickCount64 + (long)Debounce.TotalMilliseconds;
        timer.Change(Debounce, Timeout.InfiniteTimeSpan);
    }

    private async void SyncPending(object? _)
    {
        if (!dirty || running || disposed) return;
        long remaining = dueAt - Environment.TickCount64;
        if (remaining > 0)
        {
            timer.Change(TimeSpan.FromMilliseconds(remaining), Timeout.InfiniteTimeSpan);
            return;
        }
        dueAt = 0;
        dirty = false;
        running = true;
        var token = lifetime.Token;
        bool failed = false;
        try { await sync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            failed = true;
            DiagnosticLog.Write($"Unable to sync native Start pins: {error.Message}");
        }
        finally
        {
            running = false;
            RequestPending();
            // Retry a failed export on the next open or file event.
            dirty |= failed;
        }
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        timer.Dispose();
        lifetime.Cancel();
        foreach (var watcher in watchers) watcher.Dispose();
        lifetime.Dispose();
    }
}
