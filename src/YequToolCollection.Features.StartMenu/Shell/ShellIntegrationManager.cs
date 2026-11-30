using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Shell;

internal interface IShellIntegration : IAsyncDisposable
{
    bool Start();
}

internal sealed class ShellIntegrationManager(string? distribution = null) : IShellIntegration
{
    private const string Injector = "TileStart.Injector.exe";
    private const string Hook = "TileStart.ShellHook.dll";
    private readonly EventWaitHandle stop = new(false, EventResetMode.ManualReset,
        $@"Local\YequToolCollection.StartMenu.Stop.{Environment.ProcessId}");

    private Process? watcher;

    public bool Start()
    {
        var native = Path.Combine(distribution ?? AppContext.BaseDirectory, "StartMenu", "native");
        var path = Path.Combine(native, Injector);
        if (!File.Exists(path) || !File.Exists(Path.Combine(native, Hook))) return false;

        var start = new ProcessStartInfo(path)
        {
            WorkingDirectory = native,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("--watch");
        start.ArgumentList.Add(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture));
        stop.Reset();
        try
        {
            watcher = Process.Start(start);
            if (watcher is null) return false;
            watcher.OutputDataReceived += (_, args) => LogLine(args.Data);
            watcher.ErrorDataReceived += (_, args) => LogLine(args.Data);
            watcher.BeginOutputReadLine();
            watcher.BeginErrorReadLine();
            return true;
        }
        catch (Win32Exception exception)
        {
            DiagnosticLog.Write(exception.Message);
            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (watcher is not { HasExited: false } process) return;
            stop.Set();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try { await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                if (!process.HasExited)
                {
                    DiagnosticLog.Write("Native Shell watcher exceeded its stop timeout.");
                    try { process.Kill(); }
                    catch (InvalidOperationException) when (process.HasExited) { }
                    await process.WaitForExitAsync().ConfigureAwait(false);
                }
            }
        }
        finally
        {
            watcher?.Dispose();
            watcher = null;
            stop.Dispose();
        }
    }

    private static void LogLine(string? line)
    {
        if (!string.IsNullOrWhiteSpace(line)) DiagnosticLog.Write(line);
    }
}
