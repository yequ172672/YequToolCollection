using System.IO;
using System.Windows.Threading;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Applications;

internal sealed class NativeStartPinWatcher : IDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromMilliseconds(750);
    private readonly Dispatcher dispatcher;
    private readonly Func<CancellationToken, Task> sync;
    private readonly DispatcherTimer timer;
    private readonly CancellationTokenSource lifetime = new();
    private readonly List<FileSystemWatcher> watchers = [];
    private bool dirty;
    private bool running;
    private bool disposed;

    internal NativeStartPinWatcher(Dispatcher dispatcher, Func<CancellationToken, Task> sync,
        IEnumerable<(string Directory, string Filter, bool Recursive)> sources)
    {
        this.dispatcher = dispatcher;
        this.sync = sync;
        timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher) { Interval = Debounce };
        timer.Tick += SyncPending;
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
    private void QueueChange() => dispatcher.BeginInvoke(DispatcherPriority.Background, MarkDirty);

    internal void MarkDirty()
    {
        if (disposed) return;
        dirty = true;
        timer.Stop();
        RequestPending();
    }

    internal void RequestPending()
    {
        if (dirty && !running && !disposed)
            timer.Start();
    }

    private async void SyncPending(object? sender, EventArgs args)
    {
        timer.Stop();
        if (!dirty || running || disposed) return;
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
        timer.Stop();
        lifetime.Cancel();
        foreach (var watcher in watchers) watcher.Dispose();
        lifetime.Dispose();
    }
}
