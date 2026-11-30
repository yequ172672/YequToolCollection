using System.Diagnostics;
using System.IO;
using System.Text.Json;
using YequToolCollection.Features.StartMenu.Persistence;
using YequToolCollection.Features.StartMenu.Tiles.Layout;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Applications;

public readonly record struct NativeStartImportResult(int Added, int Existing, int Unavailable);

internal static class NativeStartPins
{
    internal static NativeStartImportResult Merge(TileLayoutStore store, TileLayout layout,
        IReadOnlyList<TileItem> tiles, int unavailable, string groupName, string saveError)
    {
        var group = BuildGroup(layout, tiles, groupName);
        if (group.Tiles.Count != 0)
        {
            var updated = new TileLayout { Groups = [.. layout.Groups, group] };
            if (!store.TrySave(updated)) throw new IOException(saveError);
            layout.Groups.Add(group);
        }
        return new(group.Tiles.Count, tiles.Count - group.Tiles.Count, unavailable);
    }

    public static async Task<string> ExportAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var exportPath = Path.Combine(Path.GetTempPath(), $"TileStart-pins-{Guid.NewGuid():N}.json");
        try
        {
            var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe");
            var startInfo = new ProcessStartInfo(powershell)
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-NonInteractive");
            startInfo.ArgumentList.Add("-Command");
            startInfo.ArgumentList.Add("Export-StartLayout -Path $env:TILESTART_PINS_EXPORT -ErrorAction Stop");
            startInfo.Environment["TILESTART_PINS_EXPORT"] = exportPath;

            using var export = Process.Start(startInfo)
                ?? throw StartMenuErrors.WithMessage(new InvalidOperationException("Windows could not start exporting Start pins."),
                "WindowsCouldNotStartExportingStartPins");
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var errorOutput = export.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                await export.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
                var error = await errorOutput.ConfigureAwait(false);
                if (export.ExitCode != 0)
                {
                    DiagnosticLog.Write($"Native Start pins export failed: exit={export.ExitCode}, {error.Trim()}");
                    throw StartMenuErrors.WithMessage(new InvalidOperationException("Windows could not export Start pins for this account."),
                "WindowsCouldNotExportStartPinsForThisAccount");
                }
            }
            catch (OperationCanceledException)
            {
                try
                {
                    if (!export.HasExited)
                    {
                        export.Kill();
                        await export.WaitForExitAsync().ConfigureAwait(false);
                    }
                }
                catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    DiagnosticLog.Write($"Unable to stop Native Start pins export: {exception.Message}");
                }

                cancellationToken.ThrowIfCancellationRequested();
                throw StartMenuErrors.WithMessage(new TimeoutException("Reading Windows Start pins timed out."),
                "ReadingWindowsStartPinsTimedOut");
            }

            return await File.ReadAllTextAsync(exportPath, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                File.Delete(exportPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Unable to clean up Native Start pins export: {exception.Message}");
            }
        }
    }

    public static (List<TileItem> Tiles, int Unavailable) Resolve(string json, IReadOnlyList<AppEntry> apps)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("pinnedList", out var pins)
            || pins.ValueKind != JsonValueKind.Array)
        {
            throw StartMenuErrors.WithMessage(new InvalidDataException("The Windows Start layout has no pinned list."),
                "TheWindowsStartLayoutHasNoPinnedList");
        }

        var appsByTarget = apps.ToLookup(app => app.LaunchTarget, StringComparer.OrdinalIgnoreCase);
        var appsById = apps.Where(app => !string.IsNullOrWhiteSpace(app.AppUserModelId))
            .ToLookup(app => app.AppUserModelId, StringComparer.OrdinalIgnoreCase);
        var tiles = new List<TileItem>();
        var unavailable = 0;
        using var resolver = LaunchTargetIdentity.CreateResolver();
        foreach (var pin in EnumeratePins(pins))
        {
            var link = ReadString(pin, "desktopAppLink");
            var appId = ReadString(pin, "packagedAppId") ?? ReadString(pin, "desktopAppId");
            if (link is not null)
            {
                var path = Environment.ExpandEnvironmentVariables(link);
                if (Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path)))
                {
                    var linkedApp = appsByTarget[path].FirstOrDefault();
                    var folder = ResolveFolder(path);
                    if (folder is not null)
                    {
                        tiles.Add(FolderTile(folder));
                        continue;
                    }
                    tiles.Add(new TileItem
                    {
                        Name = linkedApp?.Name ?? Path.GetFileNameWithoutExtension(path),
                        LaunchTarget = path,
                        TargetType = Path.GetExtension(path).Equals(".url", StringComparison.OrdinalIgnoreCase)
                            ? TileTargetType.Url
                            : TileTargetType.Application,
                        Size = TileSize.Medium,
                    });
                    continue;
                }
            }
            if (ResolveFolder(ReadString(pin, "folderPath") ?? appId) is { } pinnedFolder)
            {
                tiles.Add(FolderTile(pinnedFolder));
                continue;
            }

            if (appId is not null && appsById[appId].FirstOrDefault() is { } app)
            {
                tiles.Add(new TileItem
                {
                    Name = app.Name,
                    LaunchTarget = app.LaunchTarget,
                    TargetType = TileTargetType.Application,
                    Size = TileSize.Medium,
                });
                continue;
            }

            unavailable++;
        }

        return (tiles, unavailable);

        string? ResolveFolder(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return null;
            string path = Environment.ExpandEnvironmentVariables(value);
            if (Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsFile)
                path = uri.LocalPath;
            if (!Path.IsPathFullyQualified(path)) return null;
            string target = resolver.ResolveShortcutTarget(path) ?? path;
            return Directory.Exists(target) ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(target)) : null;
        }
    }

    private static TileItem FolderTile(string path) => new()
    {
        Name = Path.GetFileName(path) is { Length: > 0 } name ? name : path,
        LaunchTarget = path,
        TargetType = TileTargetType.Folder,
        Size = TileSize.Medium,
    };

    private static IEnumerable<JsonElement> EnumeratePins(JsonElement pins)
    {
        foreach (var pin in pins.EnumerateArray())
        {
            if (pin.ValueKind == JsonValueKind.Object && pin.TryGetProperty("pins", out var children) &&
                children.ValueKind == JsonValueKind.Array)
            {
                foreach (var child in EnumeratePins(children))
                    yield return child;
            }
            else
                yield return pin;
        }
    }

    public static TileGroup BuildGroup(TileLayout layout, IReadOnlyList<TileItem> pins, string groupName)
    {
        using var resolver = LaunchTargetIdentity.CreateResolver();
        var existing = layout.EnumerateTiles()
            .Where(tile => !string.IsNullOrWhiteSpace(tile.LaunchTarget))
            .Select(tile => resolver.GetKey(tile.LaunchTarget))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var group = new TileGroup
        {
            Name = groupName,
            GroupColumn = 0,
            GroupRow = layout.Groups.Select(item => item.GroupRow).DefaultIfEmpty(-1).Max() + 1,
        };
        foreach (var tile in pins)
        {
            if (existing.Add(resolver.GetKey(tile.LaunchTarget))
                && Win10GroupLayout.TryFindFirstAvailable(group, tile, out var cell))
            {
                tile.ImportedFromNativeStart = true;
                Win10GroupLayout.AddToFreeCell(group, tile, cell.Column, cell.Row);
            }
        }

        return group;
    }

    private static string? ReadString(JsonElement pin, string name)
    {
        if (pin.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in pin.EnumerateObject())
            {
                if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase)
                    && property.Value.ValueKind == JsonValueKind.String
                    && property.Value.GetString()?.Trim() is { Length: > 0 } value)
                {
                    return value;
                }
            }
        }

        return null;
    }
}
