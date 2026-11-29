using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.StartMenu.Persistence;
using YequToolCollection.Features.StartMenu.Tiles.Models;

namespace YequToolCollection.Features.StartMenu.Backup;

[Flags]
public enum BackupComponents
{
    None = 0,
    Layout = 1,
    CustomApplications = 2,
    ApplicationVisibility = 4,
    Preferences = 8,
    ManagedIcons = 16,
    ExternalVisuals = 32,
    TaskbarShortcuts = 64,
    Default = Layout | CustomApplications | ApplicationVisibility | Preferences | ManagedIcons | ExternalVisuals,
    All = Default | TaskbarShortcuts,
}

public sealed record BackupInspection(DateTime CreatedAt, string AppVersion, BackupComponents Components);

public sealed record BackupRestoreRequest(string ArchivePath, BackupComponents Components);

public sealed class TileStartBackupService
{
    internal const int CurrentFormatVersion = 1;
    private const string BackupUriPrefix = "tilestart-backup:///";
    private const long MaximumRestoreBytes = 1024L * 1024 * 1024;
    private const int MaximumRestoreEntries = 10000;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _dataRoot;
    private readonly string _iconsRoot;
    private readonly string _shortcutRoot;

    public TileStartBackupService(string dataRoot, string? shortcutRoot = null)
    {
        _dataRoot = dataRoot;
        _iconsRoot = Path.Combine(_dataRoot, "icons");
        _shortcutRoot = shortcutRoot ?? Path.Combine(_dataRoot, "taskbar-pins");
    }

    public void Create(string destinationPath, BackupComponents components)
    {
        if (components == BackupComponents.None)
        {
            throw StartMenuPresentation.WithMessage(new InvalidOperationException("Select at least one component to back up."),
                "SelectAtLeastOneComponentToBackUp");
        }

        var fullDestination = Path.GetFullPath(destinationPath);
        Directory.CreateDirectory(Path.GetDirectoryName(fullDestination)!);
        var temporaryPath = fullDestination + ".tmp";
        if (File.Exists(temporaryPath))
        {
            File.Delete(temporaryPath);
        }

        var manifest = new BackupManifest
        {
            FormatVersion = CurrentFormatVersion,
            CreatedAtUtc = DateTime.UtcNow,
            AppVersion = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "unknown",
            Components = components,
        };
        var addedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var assetsBySource = new Dictionary<string, BackupAsset>(StringComparer.OrdinalIgnoreCase);

        try
        {
            using (var archive = ZipFile.Open(temporaryPath, ZipArchiveMode.Create))
            {
                AddLayout(archive, manifest, components, addedEntries, assetsBySource);
                AddFileComponent(archive, components, BackupComponents.CustomApplications,
                    "custom-apps.json", "data/custom-apps.json", addedEntries);
                AddFileComponent(archive, components, BackupComponents.ApplicationVisibility,
                    "hidden-apps.json", "data/hidden-apps.json", addedEntries);
                if (components.HasFlag(BackupComponents.Preferences))
                {
                    AddFile(archive, Path.Combine(_dataRoot, "window.json"), "data/window.json", addedEntries);
                    AddFile(archive, Path.Combine(_dataRoot, "navigation.json"), "data/navigation.json", addedEntries);
                    AddFile(archive, Path.Combine(_dataRoot, "appearance.json"), "data/appearance.json", addedEntries);
                }

                if (components.HasFlag(BackupComponents.ManagedIcons) && Directory.Exists(_iconsRoot))
                {
                    foreach (var file in Directory.EnumerateFiles(_iconsRoot, "*", SearchOption.AllDirectories))
                    {
                        AddAsset(archive, manifest, file, BackupComponents.ManagedIcons, "assets/icons",
                            addedEntries, assetsBySource);
                    }
                }

                if (components.HasFlag(BackupComponents.TaskbarShortcuts))
                {
                    AddDirectory(archive, _shortcutRoot, "data/taskbar-pins", addedEntries);
                }

                WriteTextEntry(archive, "manifest.json", JsonSerializer.Serialize(manifest, JsonOptions));
            }

            File.Move(temporaryPath, fullDestination, true);
        }
        catch
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }

            throw;
        }
    }

    public BackupInspection Inspect(string archivePath)
    {
        using var archive = OpenValidatedArchive(archivePath);
        var manifest = ReadManifest(archive);
        return new BackupInspection(manifest.CreatedAtUtc.ToLocalTime(), manifest.AppVersion, manifest.Components);
    }

    public string Restore(string archivePath, BackupComponents components, bool createSafetyBackup = true)
    {
        if (components == BackupComponents.None)
        {
            throw StartMenuPresentation.WithMessage(new InvalidOperationException("Select at least one component to restore."),
                "SelectAtLeastOneComponentToRestore");
        }

        using var archive = OpenValidatedArchive(archivePath);
        var manifest = ReadManifest(archive);
        components &= manifest.Components;
        if (components == BackupComponents.None)
        {
            throw StartMenuPresentation.WithMessage(new InvalidOperationException("The backup does not contain the selected components."),
                "TheBackupDoesNotContainTheSelectedComponents");
        }

        // Check the layout before overwriting any profile files.
        var layout = components.HasFlag(BackupComponents.Layout) ? ReadLayout(archive) : null;
        var safetyBackup = string.Empty;
        if (createSafetyBackup && Directory.Exists(_dataRoot))
        {
            var backupDirectory = Path.Combine(_dataRoot, "backups");
            Directory.CreateDirectory(backupDirectory);
            safetyBackup = Path.Combine(backupDirectory,
                $"before-restore-{DateTime.Now:yyyyMMdd-HHmmssfff}-{Guid.NewGuid():N}.tilestartbackup");
            Create(safetyBackup, BackupComponents.All);
        }

        Directory.CreateDirectory(_dataRoot);
        RestoreSimpleComponent(archive, components, BackupComponents.CustomApplications,
            "data/custom-apps.json", "custom-apps.json");
        RestoreSimpleComponent(archive, components, BackupComponents.ApplicationVisibility,
            "data/hidden-apps.json", "hidden-apps.json");
        if (components.HasFlag(BackupComponents.Preferences))
        {
            RestoreFile(archive, "data/window.json", Path.Combine(_dataRoot, "window.json"));
            RestoreFile(archive, "data/navigation.json", Path.Combine(_dataRoot, "navigation.json"));
            RestoreFile(archive, "data/appearance.json", Path.Combine(_dataRoot, "appearance.json"));
        }

        if (components.HasFlag(BackupComponents.ManagedIcons))
        {
            foreach (var asset in manifest.Assets.Where(asset => asset.Component == BackupComponents.ManagedIcons))
            {
                ExtractAsset(archive, asset);
            }
        }

        if (components.HasFlag(BackupComponents.TaskbarShortcuts))
        {
            RestoreDirectory(archive, "data/taskbar-pins/", _shortcutRoot);
        }

        if (components.HasFlag(BackupComponents.Layout))
        {
            RestoreLayout(archive, manifest, components, layout);
        }

        return safetyBackup;
    }

    private void AddLayout(
        ZipArchive archive,
        BackupManifest manifest,
        BackupComponents components,
        HashSet<string> addedEntries,
        Dictionary<string, BackupAsset> assetsBySource)
    {
        if (!components.HasFlag(BackupComponents.Layout))
        {
            return;
        }

        var path = Path.Combine(_dataRoot, "layout.json");
        if (!File.Exists(path))
        {
            return;
        }

        var layout = TileLayoutStore.Deserialize(File.ReadAllText(path));
        if (layout is null)
        {
            throw StartMenuPresentation.WithMessage(new InvalidDataException("The current tile layout could not be read. The backup was cancelled."),
                "TheCurrentTileLayoutCouldNotBeReadTheBackupWasCancelled");
        }

        foreach (var tile in EnumerateTiles(layout))
        {
            tile.IconPath = CaptureVisualPath(archive, manifest, components, tile.IconPath, addedEntries, assetsBySource);
            tile.BackgroundImagePath = CaptureVisualPath(archive, manifest, components, tile.BackgroundImagePath,
                addedEntries, assetsBySource);
            if (File.Exists(tile.IconSourceValue))
            {
                tile.IconSourceValue = CaptureVisualPath(archive, manifest, components, tile.IconSourceValue,
                    addedEntries, assetsBySource);
            }
        }

        WriteTextEntry(archive, "data/layout.json", TileLayoutStore.Serialize(layout));
    }

    private string CaptureVisualPath(
        ZipArchive archive,
        BackupManifest manifest,
        BackupComponents components,
        string path,
        HashSet<string> addedEntries,
        Dictionary<string, BackupAsset> assetsBySource)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return path;
        }

        var fullPath = Path.GetFullPath(path);
        var isManaged = IsInsideDirectory(fullPath, _iconsRoot);
        var component = isManaged ? BackupComponents.ManagedIcons : BackupComponents.ExternalVisuals;
        if (!components.HasFlag(component))
        {
            return path;
        }

        var asset = AddAsset(archive, manifest, fullPath, component,
            isManaged ? "assets/icons" : "assets/external", addedEntries, assetsBySource);
        return BackupUriPrefix + asset.ArchivePath;
    }

    private BackupAsset AddAsset(
        ZipArchive archive,
        BackupManifest manifest,
        string sourcePath,
        BackupComponents component,
        string archiveDirectory,
        HashSet<string> addedEntries,
        Dictionary<string, BackupAsset> assetsBySource)
    {
        var fullPath = Path.GetFullPath(sourcePath);
        if (assetsBySource.TryGetValue(fullPath, out var existing))
        {
            return existing;
        }

        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(fullPath)))
            .ToLowerInvariant()[..16];
        var safeName = Path.GetFileName(fullPath).Replace(' ', '-');
        var archivePath = $"{archiveDirectory}/{hash}-{safeName}";
        AddFile(archive, fullPath, archivePath, addedEntries);
        var asset = new BackupAsset
        {
            ArchivePath = archivePath,
            OriginalPath = fullPath,
            Component = component,
        };
        assetsBySource.Add(fullPath, asset);
        manifest.Assets.Add(asset);
        return asset;
    }

    private static TileLayout? ReadLayout(ZipArchive archive)
    {
        if (archive.GetEntry("data/layout.json") is not { } entry) return null;
        using var reader = new StreamReader(entry.Open());
        return TileLayoutStore.Deserialize(reader.ReadToEnd())
            ?? throw StartMenuPresentation.WithMessage(new InvalidDataException("The backup contains an invalid tile layout."),
                "TheBackupContainsAnInvalidTileLayout");
    }

    private void RestoreLayout(ZipArchive archive, BackupManifest manifest, BackupComponents components, TileLayout? layout)
    {
        var destination = Path.Combine(_dataRoot, "layout.json");
        if (layout is null)
        {
            DeleteFile(destination);
            return;
        }

        var assets = manifest.Assets.ToDictionary(
            asset => BackupUriPrefix + asset.ArchivePath,
            StringComparer.OrdinalIgnoreCase);
        foreach (var tile in EnumerateTiles(layout))
        {
            tile.IconPath = RestoreVisualPath(archive, components, assets, tile.IconPath);
            tile.BackgroundImagePath = RestoreVisualPath(archive, components, assets, tile.BackgroundImagePath);
            if (tile.IconSourceValue.StartsWith(BackupUriPrefix, StringComparison.OrdinalIgnoreCase))
            {
                tile.IconSourceValue = RestoreVisualPath(archive, components, assets, tile.IconSourceValue);
            }
        }

        WriteAtomic(destination, TileLayoutStore.Serialize(layout));
    }

    private string RestoreVisualPath(
        ZipArchive archive,
        BackupComponents components,
        IReadOnlyDictionary<string, BackupAsset> assets,
        string value)
    {
        if (!assets.TryGetValue(value, out var asset))
        {
            return value;
        }

        return components.HasFlag(asset.Component) ? ExtractAsset(archive, asset) : asset.OriginalPath;
    }

    private string ExtractAsset(ZipArchive archive, BackupAsset asset)
    {
        var entry = archive.GetEntry(asset.ArchivePath)
                    ?? throw StartMenuPresentation.WithMessage(new InvalidDataException($"Missing backup asset {asset.ArchivePath}."),
                "MissingBackupAsset0", asset.ArchivePath);
        Directory.CreateDirectory(_iconsRoot);
        var destination = Path.Combine(_iconsRoot, Path.GetFileName(asset.ArchivePath));
        ExtractEntry(entry, destination);
        return destination;
    }

    private void AddFileComponent(
        ZipArchive archive,
        BackupComponents selected,
        BackupComponents component,
        string sourceName,
        string archivePath,
        HashSet<string> addedEntries)
    {
        if (selected.HasFlag(component))
        {
            AddFile(archive, Path.Combine(_dataRoot, sourceName), archivePath, addedEntries);
        }
    }

    private static void AddFile(
        ZipArchive archive,
        string sourcePath,
        string archivePath,
        HashSet<string> addedEntries)
    {
        if (!File.Exists(sourcePath) || !addedEntries.Add(archivePath))
        {
            return;
        }

        archive.CreateEntryFromFile(sourcePath, archivePath, CompressionLevel.Optimal);
    }

    private static void AddDirectory(
        ZipArchive archive,
        string sourceDirectory,
        string archiveDirectory,
        HashSet<string> addedEntries)
    {
        if (!Directory.Exists(sourceDirectory))
        {
            return;
        }

        foreach (var file in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(sourceDirectory, file).Replace('\\', '/');
            AddFile(archive, file, $"{archiveDirectory}/{relative}", addedEntries);
        }
    }

    private void RestoreSimpleComponent(
        ZipArchive archive,
        BackupComponents selected,
        BackupComponents component,
        string archivePath,
        string destinationName)
    {
        if (selected.HasFlag(component))
        {
            RestoreFile(archive, archivePath, Path.Combine(_dataRoot, destinationName));
        }
    }

    private static void RestoreFile(ZipArchive archive, string archivePath, string destinationPath)
    {
        var entry = archive.GetEntry(archivePath);
        if (entry is null)
        {
            DeleteFile(destinationPath);
            return;
        }

        ExtractEntry(entry, destinationPath);
    }

    private static void RestoreDirectory(ZipArchive archive, string prefix, string destinationRoot)
    {
        if (Directory.Exists(destinationRoot))
        {
            Directory.Delete(destinationRoot, true);
        }

        foreach (var entry in archive.Entries.Where(entry => entry.FullName.StartsWith(prefix, StringComparison.Ordinal)
                                                             && !string.IsNullOrEmpty(entry.Name)))
        {
            var relative = entry.FullName[prefix.Length..];
            var destination = SafeCombine(destinationRoot, relative);
            ExtractEntry(entry, destination);
        }
    }

    private static void ExtractEntry(ZipArchiveEntry entry, string destinationPath)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var temporaryPath = destinationPath + ".restore-tmp";
        entry.ExtractToFile(temporaryPath, true);
        File.Move(temporaryPath, destinationPath, true);
    }

    private static void WriteAtomic(string destinationPath, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        var temporaryPath = destinationPath + ".restore-tmp";
        File.WriteAllText(temporaryPath, content);
        File.Move(temporaryPath, destinationPath, true);
    }

    private static void WriteTextEntry(ZipArchive archive, string path, string content)
    {
        var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
        using var writer = new StreamWriter(entry.Open());
        writer.Write(content);
    }

    private static IEnumerable<TileItem> EnumerateTiles(TileLayout layout)
    {
        foreach (var tile in layout.Groups.SelectMany(group => group.Tiles))
        {
            yield return tile;
            foreach (var child in EnumerateFolderTiles(tile))
            {
                yield return child;
            }
        }
    }

    private static IEnumerable<TileItem> EnumerateFolderTiles(TileItem tile)
    {
        foreach (var child in tile.FolderTiles)
        {
            yield return child;
            foreach (var descendant in EnumerateFolderTiles(child))
            {
                yield return descendant;
            }
        }
    }

    private static bool IsInsideDirectory(string path, string directory)
    {
        var relative = Path.GetRelativePath(directory, path);
        return relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar)
               && !Path.IsPathRooted(relative);
    }

    private static string SafeCombine(string root, string relativePath)
    {
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase))
        {
            throw StartMenuPresentation.WithMessage(new InvalidDataException("The backup contains an unsafe file path."),
                "TheBackupContainsAnUnsafeFilePath");
        }

        return fullPath;
    }

    private static ZipArchive OpenValidatedArchive(string archivePath)
    {
        var archive = ZipFile.OpenRead(Path.GetFullPath(archivePath));
        if (archive.Entries.Count > MaximumRestoreEntries
            || archive.Entries.Sum(entry => entry.Length) > MaximumRestoreBytes)
        {
            archive.Dispose();
            throw StartMenuPresentation.WithMessage(new InvalidDataException("The backup exceeds the file count or size limit."),
                "TheBackupExceedsTheFileCountOrSizeLimit");
        }

        var entries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            if (!IsValidArchivePath(entry.FullName) || !entries.Add(entry.FullName.TrimEnd('/'))
                || entry.FullName.StartsWith("data/taskbar-pins/", StringComparison.OrdinalIgnoreCase)
                    && entry.Name.Length != 0 && !entry.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            {
                archive.Dispose();
                throw StartMenuPresentation.WithMessage(new InvalidDataException("The backup contains an unsafe file path."),
                "TheBackupContainsAnUnsafeFilePath");
            }
        }

        return archive;
    }

    private static bool IsValidArchivePath(string? path) =>
        !string.IsNullOrEmpty(path) && !path.Contains('\\') &&
        path.TrimEnd('/').Split('/').All(part => part.Length != 0 &&
            part is not ("." or "..") && !part.EndsWith(' ') && !part.EndsWith('.') &&
            part.IndexOfAny(Path.GetInvalidFileNameChars()) < 0);

    private static BackupManifest ReadManifest(ZipArchive archive)
    {
        var entry = archive.GetEntry("manifest.json")
                    ?? throw StartMenuPresentation.WithMessage(new InvalidDataException("This file is not a valid TileStart backup."),
                "ThisFileIsNotAValidTileStartBackup");
        using var reader = new StreamReader(entry.Open());
        var manifest = JsonSerializer.Deserialize<BackupManifest>(reader.ReadToEnd(), JsonOptions)
                       ?? throw StartMenuPresentation.WithMessage(new InvalidDataException("The backup manifest is invalid."),
                "TheBackupManifestIsInvalid");
        if (manifest.FormatVersion != CurrentFormatVersion)
        {
            throw StartMenuPresentation.WithMessage(new InvalidDataException($"Backup format version {manifest.FormatVersion} is unsupported."),
                "BackupFormatVersion0IsUnsupported", manifest.FormatVersion);
        }

        var assets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if ((manifest.Components & ~BackupComponents.All) != 0 || manifest.Assets is null ||
            manifest.Assets.Any(asset => asset is null ||
                asset.Component is not (BackupComponents.ManagedIcons or BackupComponents.ExternalVisuals) ||
                string.IsNullOrWhiteSpace(asset.OriginalPath) ||
                !IsValidArchivePath(asset.ArchivePath) || !assets.Add(asset.ArchivePath) ||
                !asset.ArchivePath.StartsWith(asset.Component == BackupComponents.ManagedIcons
                    ? "assets/icons/" : "assets/external/", StringComparison.Ordinal) ||
                archive.GetEntry(asset.ArchivePath) is not { Name.Length: > 0 }))
            throw StartMenuPresentation.WithMessage(new InvalidDataException("The backup manifest is invalid."),
                "TheBackupManifestIsInvalid");
        return manifest;
    }

    private static void DeleteFile(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private sealed class BackupManifest
    {
        public int FormatVersion { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public string AppVersion { get; set; } = string.Empty;
        public BackupComponents Components { get; set; }
        public List<BackupAsset> Assets { get; set; } = [];
    }

    private sealed class BackupAsset
    {
        public string ArchivePath { get; set; } = string.Empty;
        public string OriginalPath { get; set; } = string.Empty;
        public BackupComponents Component { get; set; }
    }
}
