using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using YequToolCollection.Maintenance;

namespace YequToolCollection.UIHost;

internal sealed class HostUpdates(string profile, string distribution, bool installed,
    Func<HostPreferences> preferences, CancellationToken lifetime)
{
    private static readonly HttpClient Http = new();
    private static readonly GitHubUpdateChecker Checker = new(Http);
    private readonly string stagingRoot = Path.Combine(profile, "update-staging");
    private readonly string stateFile = Path.Combine(profile, "update-check.json");
    private CheckState? state;
    private DateTimeOffset retryInstallAfter;
    private bool busy;

    internal event Action? Changed;
    internal string? StatusKey { get; private set; }
    internal GitHubRelease? Available => state is { Result.Status: UpdateCheckStatus.Available } current &&
        current.IncludePrereleases == preferences().IncludePrereleases ? current.Result.Release : null;
    internal bool CanInstall => installed && Available?.Package is not null;
    internal bool IsInstalled => installed;
    internal bool Busy => busy;

    internal async Task RunAsync()
    {
        if (!installed) return;
        try
        {
            try
            {
                if (File.Exists(stateFile))
                {
                    var cached = JsonSerializer.Deserialize<CheckState>(File.ReadAllText(stateFile));
                    if (cached?.InstalledVersion == GitHubUpdateChecker.InstalledVersion &&
                        cached.CheckedAt <= DateTimeOffset.UtcNow)
                        state = cached;
                }
            }
            catch (Exception error) { Trace.TraceWarning(error.ToString()); }
            PreferencesChanged();
            await Task.Delay(TimeSpan.FromSeconds(5), lifetime);
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
            do
            {
                CleanStaging();
                var settings = preferences();
                var now = DateTimeOffset.UtcNow;
                if (state is null || state.IncludePrereleases != settings.IncludePrereleases ||
                    now >= state.CheckedAt.AddHours(settings.EffectiveUpdateIntervalHours))
                    await CheckAsync();
                if (CanInstall && preferences().IdleAutoUpdate && now >= retryInstallAfter &&
                    UpdateIdleDetector.CanInstall())
                    await InstallAsync(automatic: true);
            }
            while (await timer.WaitForNextTickAsync(lifetime));
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceError(error.ToString()); }
    }

    internal void PreferencesChanged()
    {
        if (!busy) StatusKey = state is { } current && current.IncludePrereleases == preferences().IncludePrereleases
            ? "HostUpdate" + (current.Result?.Status.ToString() ?? "Failed") : null;
        Changed?.Invoke();
    }

    internal async Task CheckAsync()
    {
        if (busy) return;
        bool previews = preferences().IncludePrereleases;
        busy = true;
        SetStatus("HostUpdateChecking");
        var previous = state is { } current && current.IncludePrereleases == previews ? current.Result : null;
        UpdateCheckResult? result = null;
        try
        {
            result = await Checker.CheckAsync(GitHubUpdateChecker.InstalledVersion, previews, lifetime);
            SetStatus(previews == preferences().IncludePrereleases ? "HostUpdate" + result.Status : null);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { return; }
        catch (Exception error)
        {
            Trace.TraceWarning(error.ToString());
            SetStatus("HostUpdateFailed");
        }
        finally
        {
            busy = false;
            Changed?.Invoke();
        }
        state = new(GitHubUpdateChecker.InstalledVersion, previews, DateTimeOffset.UtcNow, result ?? previous);
        if (installed)
        {
            string temporary = stateFile + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, JsonSerializer.Serialize(state));
                File.Move(temporary, stateFile, overwrite: true);
            }
            catch (Exception error) { Trace.TraceWarning(error.ToString()); }
            finally { TryCleanup(() => File.Delete(temporary)); }
        }
        Changed?.Invoke();
    }

    internal async Task InstallAsync(bool automatic = false)
    {
        if (busy || !CanInstall || Available is not { } release) return;
        busy = true;
        SetStatus("HostUpdateDownloading");
        string stage = Path.Combine(stagingRoot, Guid.NewGuid().ToString("N"));
        bool created = false;
        try
        {
            ValidateStagingRoot();
            Directory.CreateDirectory(stage);
            created = true;
            using var lease = new FileStream(Path.Combine(stage, "lease"), FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var payload = await new UpdatePackage(Http).PrepareAsync(release, stage, lifetime);
            lifetime.ThrowIfCancellationRequested();
            if (Available != release || (automatic && (!preferences().IdleAutoUpdate || !UpdateIdleDetector.CanInstall())))
            {
                SetStatus("HostUpdateAvailable");
                return;
            }
            if (!PayloadLayout.IsInstalled(distribution))
                throw new IOException("The current installation is unavailable.");
            SetStatus("HostUpdateInstalling");
            var start = new ProcessStartInfo(Path.Combine(payload, PayloadLayout.Executable))
            {
                WorkingDirectory = stage,
                UseShellExecute = false
            };
            foreach (var argument in new[] { "--install", "--update", "--install-dir", distribution, "--profile", profile })
                start.ArgumentList.Add(argument);
            if (automatic) start.ArgumentList.Add("--background");
            using var process = Process.Start(start) ?? throw new IOException("Could not start the update installer.");
            // The replacement UIHost cleans this stage if the current UIHost exits during handoff.
            try { File.WriteAllText(Path.Combine(stage, "runner-pid"), process.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)); }
            catch (IOException error) { Trace.TraceWarning(error.ToString()); }
            await process.WaitForExitAsync();
            if (process.ExitCode != 0)
                throw new IOException($"The update installer exited with code {process.ExitCode}.");
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            retryInstallAfter = DateTimeOffset.UtcNow.AddHours(preferences().EffectiveUpdateIntervalHours);
            Trace.TraceError(error.ToString());
            SetStatus("HostUpdateInstallFailed");
        }
        finally
        {
            if (created) TryCleanup(() => Directory.Delete(stage, recursive: true));
            busy = false;
            Changed?.Invoke();
        }
    }

    private void SetStatus(string? key)
    {
        StatusKey = key;
        Changed?.Invoke();
    }

    private void ValidateStagingRoot()
    {
        string root = stagingRoot + Path.DirectorySeparatorChar;
        string install = distribution + Path.DirectorySeparatorChar;
        if (root.StartsWith(install, StringComparison.OrdinalIgnoreCase) ||
            install.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The update staging path overlaps the installation.");
        for (var directory = new DirectoryInfo(stagingRoot); directory is not null; directory = directory.Parent)
        {
            if (directory.Exists && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("The update staging path contains a reparse point.");
        }
    }

    private void CleanStaging()
    {
        if (!Directory.Exists(stagingRoot)) return;
        TryCleanup(() =>
        {
            ValidateStagingRoot();
            foreach (var stage in new DirectoryInfo(stagingRoot).EnumerateDirectories())
            {
                if (!Guid.TryParseExact(stage.Name, "N", out _) ||
                    (stage.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                TryCleanup(() => CleanStage(stage));
            }
        });
    }

    private static void CleanStage(DirectoryInfo stage)
    {
        string receipt = Path.Combine(stage.FullName, "runner-pid");
        if (File.Exists(receipt) && int.TryParse(File.ReadAllText(receipt), out int pid))
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                if (!process.HasExited && process.StartTime.ToUniversalTime() >= stage.CreationTimeUtc) return;
            }
            catch (ArgumentException) { }
        }
        else if (stage.CreationTimeUtc > DateTime.UtcNow.AddHours(-1)) return;

        string lease = Path.Combine(stage.FullName, "lease");
        if (File.Exists(lease))
        {
            using var available = File.Open(lease, FileMode.Open, FileAccess.Read, FileShare.None);
        }
        stage.Delete(recursive: true);
    }

    private static void TryCleanup(Action action)
    {
        try { action(); }
        catch (IOException error) { Trace.TraceWarning(error.Message); }
        catch (UnauthorizedAccessException error) { Trace.TraceWarning(error.Message); }
        catch (System.ComponentModel.Win32Exception error) { Trace.TraceWarning(error.Message); }
    }

    private sealed record CheckState(string InstalledVersion, bool IncludePrereleases,
        DateTimeOffset CheckedAt, UpdateCheckResult? Result);
}
