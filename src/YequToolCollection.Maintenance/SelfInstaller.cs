using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;
using YequToolCollection.Windows;
using YequToolCollection.Windows.Ipc;

namespace YequToolCollection.Maintenance;

internal sealed class SelfInstaller(LaunchOptions options)
{
    internal const string Product = PayloadLayout.Product;
    internal const string Executable = PayloadLayout.Executable;
    internal const string Uninstaller = PayloadLayout.Uninstaller;
    private const string InstallMetadata = ".install";
    private const string Marker = PayloadLayout.OwnerMarker;
    private const string PendingRemoval = InstallMetadata + @"\pending-removal";
    private const string LegacyMarker = PayloadLayout.LegacyMarker;
    private const string LegacyPendingRemoval = ".yequ-uninstall";
    private const string RegistrationRoot = @"Software\Microsoft\Windows\CurrentVersion";
    private readonly string source = GetPayloadRoot();

    private static string GetPayloadRoot()
    {
        var directory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        var parent = Directory.GetParent(directory);
        if (!Path.GetFileName(directory).Equals("Maintenance", StringComparison.OrdinalIgnoreCase) || parent is null)
            throw new InvalidOperationException("Run maintenance from the distribution produced by publish.ps1.");
        return parent.FullName;
    }

    internal static Mutex CreateStartupMutex()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new Mutex(false, $@"Global\{Product}.Install.{identity.User!.Value}");
    }

    internal static void EnterStartupMutex(Mutex mutex)
    {
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(45))
        {
            try { if (mutex.WaitOne(100)) return; }
            catch (AbandonedMutexException) { return; }
        }
        throw new TimeoutException("Another YequToolCollection startup or maintenance operation is still running.");
    }

    // The calling thread owns both mutexes for the duration of maintenance.
    public bool Handle()
    {
        var install = options.InstallDirectory ??
            (HasInstallMarker(source) ? source :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", Product));
        bool installed = SamePath(source, install);
        if (!options.Uninstall && !installed && !options.ShouldInstall) return false;

        var shortcut = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), Product + ".lnk");
        using var registry = Registry.CurrentUser.OpenSubKey(RegistrationRoot, writable: true)
            ?? throw new InvalidOperationException("Windows application registration is unavailable.");
        if (File.Exists(Path.Combine(install, PendingRemoval)) || File.Exists(Path.Combine(install, LegacyPendingRemoval)))
            throw new InvalidOperationException("YequToolCollection uninstall cleanup is still running.");

        if (options.Uninstall)
        {
            ValidateDestination(install, options.Profile, allowExisting: false, requireMarker: true);
            using (var entry = registry.OpenSubKey(UninstallKey))
            {
                if (entry?.GetValue("InstallLocation") is string registered && !SamePath(registered, install))
                    throw new InvalidOperationException($"The registered installation is at {registered}.");
            }
            using var lease = StopPrimary();
            Autostart.Remove();
            RemoveRegistration(registry, shortcut);
            if (installed)
            {
                Directory.CreateDirectory(Path.Combine(install, InstallMetadata));
                var pending = Path.Combine(install, PendingRemoval);
                File.WriteAllText(pending, "");
                try { StartCleanup(install); }
                catch { File.Delete(pending); throw; }
            }
            else
            {
                if (Directory.Exists(install)) RetryAsync(() => Directory.Delete(install, true)).GetAwaiter().GetResult();
                if (options.PurgeProfile && Directory.Exists(LaunchOptions.DefaultProfile))
                    Directory.Delete(LaunchOptions.DefaultProfile, true);
                if (!options.Quiet) Program.ShowMessage("YequToolCollection was uninstalled.");
            }
            return true;
        }

        if (installed)
        {
            ValidateDestination(install, options.Profile, allowExisting: true, requireMarker: false);
            Register(registry, shortcut, install);
            WriteInstallMarker(install);
            Autostart.Repair(Path.Combine(install, Executable));
            return false;
        }

        ValidateDestination(install, options.Profile, allowExisting: false, requireMarker: false);
        if (Overlaps(source, install))
            throw new InvalidOperationException("The application payload and install directory must be separate.");
        ValidatePayload(source);
        string staging = StagePayload(source, install);
        bool stopped = false;
        try
        {
            using (StopPrimary())
            {
                stopped = true;
                CommitPayload(staging, install, () =>
                {
                    Register(registry, shortcut, install);
                    Autostart.Repair(Path.Combine(install, Executable));
                });
            }
        }
        catch
        {
            if (stopped && HasInstallMarker(install))
            {
                try
                {
                    Register(registry, shortcut, install);
                    Autostart.Repair(Path.Combine(install, Executable));
                    LaunchInstalled(install);
                }
                catch (Exception recovery) { Trace.TraceError(recovery.ToString()); }
            }
            throw;
        }
        finally { CleanDirectory(staging); }
        LaunchInstalled(install);
        return true;
    }

    internal static void ValidateDestination(string install, string profile, bool allowExisting, bool requireMarker)
    {
        if (Path.GetDirectoryName(install) is null || Overlaps(install, LaunchOptions.DefaultProfile) ||
            Overlaps(install, profile))
            throw new InvalidOperationException("Choose a dedicated install directory separate from the user profile.");
        for (var directory = new DirectoryInfo(install); directory != null; directory = directory.Parent)
        {
            if ((File.Exists(directory.FullName) || directory.Exists) &&
                (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Install path contains a reparse point: {directory.FullName}");
        }
        if (!HasInstallMarker(install) &&
            (requireMarker || (!allowExisting && Directory.Exists(install) && Directory.EnumerateFileSystemEntries(install).Any())))
            throw new IOException($"The directory is not a YequToolCollection installation: {install}");
    }

    private static bool HasInstallMarker(string path) => PayloadLayout.IsInstalled(path);

    private static void WriteInstallMarker(string path)
    {
        Directory.CreateDirectory(Path.Combine(path, InstallMetadata));
        var marker = Path.Combine(path, Marker);
        if (!File.Exists(marker)) File.WriteAllText(marker, Product);
    }

    private static bool SamePath(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right),
            StringComparison.OrdinalIgnoreCase);

    private static bool Overlaps(string left, string right) => SamePath(left, right) ||
        left.StartsWith(Path.TrimEndingDirectorySeparator(right) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
        right.StartsWith(Path.TrimEndingDirectorySeparator(left) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    private static InstanceLease StopPrimary()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        string pipeName = $"{Product}.{identity.User!.Value}.{process.SessionId}";
        var mutex = new Mutex(false, @"Local\" + pipeName);
        var timer = Stopwatch.StartNew();
        bool shutdownSent = false;
        try
        {
            while (timer.Elapsed < TimeSpan.FromSeconds(25))
            {
                try { if (mutex.WaitOne(100)) return new(mutex); }
                catch (AbandonedMutexException) { return new(mutex); }
                if (!shutdownSent)
                    shutdownSent = LegacyActivationClient.SendAsync(pipeName, new("Shutdown"), TimeSpan.FromSeconds(1))
                        .GetAwaiter().GetResult();
            }
            throw new TimeoutException("The running YequToolCollection instance did not shut down.");
        }
        catch { mutex.Dispose(); throw; }
    }

    private sealed class InstanceLease(Mutex mutex) : IDisposable
    {
        public void Dispose()
        {
            mutex.ReleaseMutex();
            mutex.Dispose();
        }
    }

    internal static void ValidatePayload(string payload) => PayloadLayout.Validate(payload);

    internal static Task ReplacePayloadAsync(string payload, string install)
    {
        var staging = StagePayload(payload, install);
        try { CommitPayload(staging, install); }
        finally { CleanDirectory(staging); }
        return Task.CompletedTask;
    }

    private static string StagePayload(string payload, string install)
    {
        var staging = install + ".stage-" + Guid.NewGuid().ToString("N");
        try
        {
            CopyDirectory(payload, staging);
            WriteInstallMarker(staging);
            return staging;
        }
        catch
        {
            CleanDirectory(staging);
            throw;
        }
    }

    internal static void CommitPayload(string staging, string install, Action? register = null)
    {
        var backup = install + ".old-" + Guid.NewGuid().ToString("N");
        if (Directory.Exists(install)) RetryAsync(() => Directory.Move(install, backup)).GetAwaiter().GetResult();
        bool moved = false;
        try
        {
            Directory.Move(staging, install);
            moved = true;
            register?.Invoke();
        }
        catch
        {
            if (moved) Directory.Move(install, staging);
            if (Directory.Exists(backup)) Directory.Move(backup, install);
            throw;
        }
        try { if (Directory.Exists(backup)) RetryAsync(() => Directory.Delete(backup, true)).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning(error.ToString()); }
    }

    private static void CleanDirectory(string directory)
    {
        try { if (Directory.Exists(directory)) Directory.Delete(directory, true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning(error.ToString());
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"The application payload contains a reparse point: {entry.FullName}");
            if (entry.Name is InstallMetadata or LegacyMarker or LegacyPendingRemoval) continue;
            var destination = Path.Combine(target, entry.Name);
            if (entry is DirectoryInfo) CopyDirectory(entry.FullName, destination);
            else File.Copy(entry.FullName, destination);
        }
    }

    private const string UninstallKey = @"Uninstall\" + Product;
    private const string AppPathKey = @"App Paths\" + Executable;
    private const string LegacyAppPathKey = @"App Paths\YequToolCollection.Host.exe";

    internal static void Register(RegistryKey root, string shortcutPath, string install)
    {
        var exe = Path.Combine(install, Executable);
        var uninstaller = Path.Combine(install, Uninstaller);
        var uninstallCommand = File.Exists(uninstaller) ? $"\"{uninstaller}\"" : $"\"{exe}\" --uninstall";
        var info = FileVersionInfo.GetVersionInfo(exe);
        using var uninstall = root.CreateSubKey(UninstallKey);
        uninstall.SetValue("DisplayName", Product);
        uninstall.SetValue("DisplayVersion", info.ProductVersion ?? info.FileVersion ?? "1.0.0");
        uninstall.SetValue("Publisher", "Yequ");
        uninstall.SetValue("InstallLocation", install);
        uninstall.SetValue("DisplayIcon", $"\"{exe}\",0");
        uninstall.SetValue("UninstallString", uninstallCommand);
        uninstall.SetValue("QuietUninstallString", uninstallCommand + " --quiet");
        uninstall.SetValue("NoModify", 1);
        uninstall.SetValue("NoRepair", 1);
        var bytes = new DirectoryInfo(install).EnumerateFiles("*", new EnumerationOptions
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        }).Sum(file => file.Length);
        uninstall.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, (bytes + 1023) / 1024));
        using var appPath = root.CreateSubKey(AppPathKey);
        appPath.SetValue("", exe);
        appPath.SetValue("Path", install);
        root.DeleteSubKeyTree(LegacyAppPathKey, throwOnMissingSubKey: false);

        Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        dynamic shortcut = shell.CreateShortcut(shortcutPath);
        if (File.Exists(shortcutPath) && SamePath((string)shortcut.TargetPath, exe) &&
            SamePath((string)shortcut.WorkingDirectory, install) &&
            string.Equals((string)shortcut.IconLocation, exe + ",0", StringComparison.OrdinalIgnoreCase) &&
            (string)shortcut.Arguments == "") return;
        shortcut.TargetPath = exe;
        shortcut.WorkingDirectory = install;
        shortcut.IconLocation = exe + ",0";
        shortcut.Arguments = "";
        shortcut.Save();
    }

    internal static void RemoveRegistration(RegistryKey root, string shortcutPath)
    {
        try { File.Delete(shortcutPath); }
        catch (DirectoryNotFoundException) { }
        root.DeleteSubKeyTree(AppPathKey, throwOnMissingSubKey: false);
        root.DeleteSubKeyTree(LegacyAppPathKey, throwOnMissingSubKey: false);
        root.DeleteSubKeyTree(UninstallKey, throwOnMissingSubKey: false);
    }

    private void LaunchInstalled(string install)
    {
        var start = new ProcessStartInfo(Path.Combine(install, Executable)) { WorkingDirectory = install };
        if (options.Background) start.ArgumentList.Add("--background");
        if (options.ExplicitProfile)
        {
            start.ArgumentList.Add("--profile");
            start.ArgumentList.Add(options.Profile);
        }
        if (options.Request.Kind == "ActivateModule")
        {
            start.ArgumentList.Add("--activate");
            start.ArgumentList.Add(options.Request.ModuleId!);
            start.ArgumentList.Add(options.Request.Command!);
        }
        else if (options.Request.Command == "about") start.ArgumentList.Add("--about");
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start the installed Host.");
    }

    private static async Task RetryAsync(Action operation)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { operation(); return; }
            catch (Exception ex) when (attempt < 20 && ex is IOException or UnauthorizedAccessException)
            { await Task.Delay(250); }
        }
    }

    private void StartCleanup(string install)
    {
        static string Literal(string value) => "'" + value.Replace("'", "''") + "'";
        var retired = install + ".removed-" + Guid.NewGuid().ToString("N");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $install = {{Literal(install)}}
            $retired = {{Literal(retired)}}
            $pending = [IO.Path]::Combine($install, {{Literal(PendingRemoval)}})
            $quiet = {{(options.Quiet ? "$true" : "$false")}}
            function Show-Result($message) {
                if (!$quiet) {
                    Add-Type -AssemblyName System.Windows.Forms
                    [void][Windows.Forms.MessageBox]::Show($message, '{{Product}}')
                }
            }
            function Invoke-WithRetry([scriptblock]$operation) {
                for ($attempt = 0; ; $attempt++) {
                    try { & $operation; return }
                    catch {
                        if ($attempt -ge 40) { throw }
                        Start-Sleep -Milliseconds 250
                    }
                }
            }
            try {
                $hostProcess = Get-Process -Id {{Environment.ProcessId}} -ErrorAction SilentlyContinue
                if ($null -ne $hostProcess) { $hostProcess.WaitForExit() }
                Invoke-WithRetry { [IO.Directory]::Move($install, $retired) }
                Invoke-WithRetry { [IO.Directory]::Delete($retired, $true) }
                {{(options.PurgeProfile ? $"$profileDir = {Literal(LaunchOptions.DefaultProfile)}; if ([IO.Directory]::Exists($profileDir)) {{ [IO.Directory]::Delete($profileDir, $true) }}" : "")}}
                Show-Result 'YequToolCollection was uninstalled.'
            }
            catch {
                if ([IO.File]::Exists($pending)) { [IO.File]::Delete($pending) }
                Show-Result "YequToolCollection cleanup failed: $_"
                exit 1
            }
            """;
        var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            WorkingDirectory = Path.GetTempPath(),
            CreateNoWindow = true,
            UseShellExecute = false
        };
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand",
            Convert.ToBase64String(Encoding.Unicode.GetBytes(script)) })
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start uninstall cleanup.");
    }
}
