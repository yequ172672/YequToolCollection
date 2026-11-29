using System.Diagnostics;
using System.IO;

namespace YequToolCollection.StartMenu.Tests;

public sealed class NativeRuntimeTests
{
    [Fact]
    public async Task PackagedWatcherHonorsTheHostStopEvent()
    {
        var native = Path.Combine(AppContext.BaseDirectory, "StartMenu", "native");
        Assert.True(File.Exists(Path.Combine(native, "TileStart.ShellHook.dll")));
        using var stop = new EventWaitHandle(true, EventResetMode.ManualReset,
            $@"Local\YequToolCollection.StartMenu.Stop.{Environment.ProcessId}");
        var info = new ProcessStartInfo(Path.Combine(native, "TileStart.Injector.exe"))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        info.ArgumentList.Add("--watch");
        info.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var watcher = Assert.IsType<Process>(Process.Start(info));

        // The event is signaled before launch so the watcher exits before it checks Explorer.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try { await watcher.WaitForExitAsync(timeout.Token); }
        finally
        {
            if (!watcher.HasExited) watcher.Kill();
        }
        Assert.Equal(0, watcher.ExitCode);
    }
}