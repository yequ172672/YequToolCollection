using System.Diagnostics;
using System.Text;
using Microsoft.Win32;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record ProfileCandidate(string Directory, bool Exists)
{
    public string DatabasePath => Path.Combine(Directory, "clipboard.db");
}

public sealed record ProfileDiscovery(ProfileCandidate? Tier, IReadOnlyList<ProfileCandidate> Legacy, ProfileCandidate ClipboardPlus,
    ProfileCandidate? TestOverride);

public sealed class TierProfileLocator
{
    private readonly string roaming;
    private readonly string local;

    public TierProfileLocator(string? roamingDirectory = null, string? localDirectory = null)
    {
        roaming = roamingDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        local = localDirectory ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
    }

    /// <summary>Discover the active TieZ source and ClipboardPlus profile candidates.</summary>
    public ProfileDiscovery Discover(string? tierExecutablePath = null, string? testProfileDirectory = null)
    {
        ProfileCandidate own = Candidate(Path.Combine(roaming, "ClipboardPlus"));
        if (testProfileDirectory is not null)
        {
            var isolated = Candidate(testProfileDirectory);
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (isolated.Directory.Equals(Path.GetFullPath(Path.Combine(appData, "com.tiez.app")), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The test override must identify a disposable profile directory.", nameof(testProfileDirectory));
            return new(null, [], own, isolated);
        }

        string tierRoaming = Path.Combine(roaming, "com.tiez.app");
        var executable = tierExecutablePath ?? FindRunningTier() ?? FindInstalledTier();
        string? exeDirectory = executable is null ? null : Path.GetDirectoryName(Path.GetFullPath(executable));
        string? portable = exeDirectory is null ? null : Path.Combine(exeDirectory, "data");
        string selected = portable is not null && Directory.Exists(portable)
            ? portable : ReadRedirect(tierRoaming) ?? tierRoaming;

        var legacy = new[] { Path.Combine(roaming, "贴汁"), Path.Combine(local, "贴汁") }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(Directory.Exists)
            .SelectMany(directory => new[] { ReadRedirect(directory), directory })
            .OfType<string>()
            .Select(Candidate)
            .Where(candidate => candidate.Exists)
            .DistinctBy(candidate => candidate.Directory, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return new(Candidate(selected), legacy, own, null);
    }

    public ProfileCandidate? ReadSelection(ProfileDiscovery discovery)
    {
        if (discovery.TestOverride is { } test)
            return test;
        try
        {
            string value = File.ReadAllText(SelectionPath, new UTF8Encoding(false, true)).Trim();
            if (Path.IsPathFullyQualified(value))
            {
                var saved = Candidate(value);
                if (!IsTierProfile(discovery, saved.Directory))
                    return saved;
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
        {
        }
        return discovery.ClipboardPlus;
    }

    internal static bool IsTierProfile(ProfileDiscovery discovery, string directory) =>
        discovery.Tier?.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase) == true ||
        discovery.Legacy.Any(candidate => candidate.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase));

    internal IEnumerable<ProfileCandidate> MigrationSources(ProfileDiscovery discovery)
    {
        yield return discovery.ClipboardPlus;
        yield return Candidate(Path.Combine(local, "ClipboardPlus"));
        if (discovery.Tier is { } tier) yield return tier;
        yield return Candidate(Path.Combine(roaming, "com.tiez.app"));
        yield return Candidate(Path.Combine(local, "com.tiez.app"));
        foreach (var legacy in discovery.Legacy) yield return legacy;
    }

    internal string DefaultDirectory => Candidate(Path.Combine(roaming, "ClipboardPlus")).Directory;

    internal ProfileCandidate? FindImportSource(ProfileDiscovery discovery) =>
        discovery.Tier is { Exists: true } tier ? tier :
        discovery.Legacy.Count == 1 ? discovery.Legacy[0] : null;

    public Task<TierStorage> OpenActiveAsync(string? tierExecutablePath = null, string? testProfileDirectory = null,
        CancellationToken cancellationToken = default)
    {
        var discovery = Discover(tierExecutablePath, testProfileDirectory);
        var selected = ReadSelection(discovery)!;
        bool isDefault = selected.Directory.Equals(DefaultDirectory, StringComparison.OrdinalIgnoreCase);
        return TierStorage.OpenProfileAsync(selected.Directory, isDefault || discovery.TestOverride is not null,
            portable: false, clock: null,
            isDefault && !selected.Exists ? FindImportSource(discovery) : null, cancellationToken);
    }

    public async Task MigrateAsync(TierStorage current, string destination, CancellationToken cancellationToken = default)
    {
        string target = Candidate(destination).Directory;
        if (IsTierProfile(Discover(), target))
            throw new IOException("Choose a directory outside the TieZ profile.");
        await current.BackupAsync(target, cancellationToken).ConfigureAwait(false);
        SaveSelection(target);
    }

    public async Task RestoreAsync(string backup, string destination, CancellationToken cancellationToken = default)
    {
        string target = Candidate(destination).Directory;
        if (IsTierProfile(Discover(), target))
            throw new IOException("Choose a directory outside the TieZ profile.");
        await ProfileSnapshot.RestoreAsync(backup, target, cancellationToken).ConfigureAwait(false);
        SaveSelection(target);
    }

    public void SaveSelection(string directory)
    {
        string selected = Candidate(directory).Directory;
        string path = SelectionPath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, selected, new UTF8Encoding(false, true));
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string SelectionPath => Path.Combine(roaming, "ClipboardPlus", "profile-path.txt");

    private static ProfileCandidate Candidate(string path)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        return new(directory, File.Exists(Path.Combine(directory, "clipboard.db")));
    }

    private static string? ReadRedirect(string directory)
    {
        try
        {
            string redirect = Path.TrimEndingDirectorySeparator(
                File.ReadAllText(Path.Combine(directory, "datapath.txt"), new UTF8Encoding(false, true)).Trim());
            return redirect.Length > 0 && Directory.Exists(redirect) &&
                !redirect.EndsWith(".app", StringComparison.OrdinalIgnoreCase) ? Path.GetFullPath(redirect) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool IsInUseByTier(string directory)
    {
        string? executable = FindRunningTier();
        return executable is not null && new TierProfileLocator().Discover(executable).Tier is { } live &&
            string.Equals(Path.TrimEndingDirectorySeparator(directory), live.Directory, StringComparison.OrdinalIgnoreCase);
    }

    private static string? FindRunningTier()
    {
        string? result = null;
        foreach (var process in Process.GetProcessesByName("tiez-app"))
        {
            using (process)
            {
                try { result ??= process.MainModule?.FileName; }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException) { }
            }
        }
        return result;
    }

    private static string? FindInstalledTier()
    {
        const string appPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\tiez-app.exe";
        const string uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (RegistryHive hive in new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine })
        {
            foreach (RegistryView view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                try
                {
                    using var registry = RegistryKey.OpenBaseKey(hive, view);
                    using var app = registry.OpenSubKey(appPaths);
                    Add(app?.GetValue(null) as string);
                    using var apps = registry.OpenSubKey(uninstall);
                    foreach (string key in apps?.GetSubKeyNames() ?? [])
                    {
                        using var entry = apps!.OpenSubKey(key);
                        if (entry?.GetValue("DisplayName") is not string product ||
                            (!product.Equals("TieZ", StringComparison.OrdinalIgnoreCase) && product != "贴汁"))
                            continue;
                        if (entry.GetValue("InstallLocation") is string install && Path.IsPathFullyQualified(install))
                            Add(Path.Combine(install, "tiez-app.exe"));
                        Add(entry.GetValue("DisplayIcon") as string);
                    }
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException) { }
            }
        }
        return candidates.Count == 1 ? candidates.Single() : null;

        void Add(string? value)
        {
            if (value is null)
                return;
            string path = value.Trim();
            int iconIndex = path.LastIndexOf(',');
            if (iconIndex >= 0 && int.TryParse(path.AsSpan(iconIndex + 1), out _))
                path = path[..iconIndex];
            path = path.Trim().Trim('"');
            if (Path.IsPathFullyQualified(path) &&
                string.Equals(Path.GetFileName(path), "tiez-app.exe", StringComparison.OrdinalIgnoreCase) && File.Exists(path))
                candidates.Add(Path.GetFullPath(path));
        }
    }
}
