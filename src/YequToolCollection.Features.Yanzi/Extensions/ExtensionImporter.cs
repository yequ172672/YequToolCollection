using System.Diagnostics;

namespace YequToolCollection.Features.Yanzi.Extensions;

public sealed class ExtensionImporter(string profileDirectory)
{
    private readonly ExtensionCatalog catalog = new(profileDirectory);

    public async Task<LocalExtension> ImportJsonAsync(string json, CancellationToken cancellationToken = default)
    {
        var manifest = LocalExtensionManifest.Parse(json);
        return await InstallAsync(manifest, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LocalExtension> ImportDirectoryAsync(string sourceDirectory, CancellationToken cancellationToken = default)
    {
        var source = await ExtensionCatalog.ReadDirectoryAsync(Path.GetFullPath(sourceDirectory), cancellationToken)
            .ConfigureAwait(false);
        return await InstallAsync(source.Manifest, source.DirectoryPath, cancellationToken).ConfigureAwait(false);
    }

    public async Task<LocalExtension> UpdateManifestAsync(string id, string json, CancellationToken cancellationToken = default)
    {
        var manifest = LocalExtensionManifest.Parse(json);
        if (!LocalExtensionManifest.IsValidId(id) || !string.Equals(id, manifest.Id, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("An installed extension ID cannot be changed.");

        var directory = GetInstalledDirectory(id);
        var extension = new LocalExtension(manifest, directory);
        extension.ResolveScriptEntry();
        await ProfilePaths.WriteAtomicAsync(Path.Combine(directory, "manifest.json"), manifest.ToJson(), cancellationToken)
            .ConfigureAwait(false);
        return extension;
    }

    public async Task<LocalExtension> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken = default)
    {
        var directory = GetInstalledDirectory(id);
        var extension = await ExtensionCatalog.ReadDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
        return await UpdateManifestAsync(id, (extension.Manifest with { Enabled = enabled }).ToJson(), cancellationToken)
            .ConfigureAwait(false);
    }

    public Task DeleteAsync(string id, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var directory = GetInstalledDirectory(id);
        // Commit the removal in one move. The catalog ignores the staging name,
        // even if an open handle temporarily prevents cleanup.
        var staging = Path.Combine(catalog.RootDirectory, $".removed-{Guid.NewGuid():N}");
        cancellationToken.ThrowIfCancellationRequested();
        Directory.Move(directory, staging);
        try { Directory.Delete(staging, recursive: true); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning(error.ToString());
        }
    }, cancellationToken);

    private string GetInstalledDirectory(string id)
    {
        if (!LocalExtensionManifest.IsValidId(id))
            throw new InvalidDataException("Invalid extension ID.");
        var directory = Path.Combine(catalog.RootDirectory, id);
        ProfilePaths.ResolveEntry(directory, "manifest.json");
        return directory;
    }

    private async Task<LocalExtension> InstallAsync(LocalExtensionManifest manifest, string? source, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var root = catalog.RootDirectory;
        ProfilePaths.RejectLinks(root);
        if (source is not null && Path.GetRelativePath(source, root) is var relative &&
            !Path.IsPathRooted(relative) && relative != ".." &&
            !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            throw new InvalidDataException("The import source contains the extension catalog.");

        Directory.CreateDirectory(root);
        var destination = Path.Combine(root, manifest.Id);
        if (ProfilePaths.RejectLinks(destination) ||
            Directory.EnumerateFileSystemEntries(root).Any(path =>
                string.Equals(Path.GetFileName(path), manifest.Id, StringComparison.OrdinalIgnoreCase)))
            throw new IOException($"Extension '{manifest.Id}' already exists.");

        var stage = Path.Combine(root, $".import-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        try
        {
            if (source is not null)
                await CopyDirectoryAsync(source, stage, token).ConfigureAwait(false);

            var candidate = new LocalExtension(manifest, stage);
            candidate.ResolveScriptEntry();
            await ProfilePaths.WriteAtomicAsync(Path.Combine(stage, "manifest.json"), manifest.ToJson(), token)
                .ConfigureAwait(false);

            token.ThrowIfCancellationRequested();
            ProfilePaths.RejectLinks(destination);
            Directory.Move(stage, destination);
            return new(manifest, destination);
        }
        finally
        {
            if (Directory.Exists(stage))
                Directory.Delete(stage, recursive: true);
        }
    }

    private static async Task CopyDirectoryAsync(string source, string destination, CancellationToken token)
    {
        ProfilePaths.RejectLinks(source);
        foreach (var path in Directory.EnumerateFileSystemEntries(source))
        {
            token.ThrowIfCancellationRequested();
            ProfilePaths.RejectLinks(path);
            var name = Path.GetFileName(path);
            if (!LocalExtensionManifest.IsSafeSegment(name))
                throw new InvalidDataException($"Invalid extension asset name '{name}'.");

            var target = Path.Combine(destination, name);
            if (Directory.Exists(path))
            {
                Directory.CreateDirectory(target);
                await CopyDirectoryAsync(path, target, token).ConfigureAwait(false);
            }
            else
            {
                await using var input = File.OpenRead(path);
                await using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                await input.CopyToAsync(output, token).ConfigureAwait(false);
            }
        }
    }
}
