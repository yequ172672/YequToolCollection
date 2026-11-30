using System.Text.Json;

namespace YequToolCollection.Features.Yanzi.Extensions;

public sealed record LocalExtension(LocalExtensionManifest Manifest, string DirectoryPath)
{
    public string? ResolveScriptEntry() => Manifest.IsInline || Manifest.EntryPoint is null
        ? null
        : ProfilePaths.ResolveEntry(DirectoryPath, Manifest.EntryPoint);
}

public sealed record ExtensionCatalogSnapshot(IReadOnlyList<LocalExtension> Extensions, IReadOnlyList<string> Errors);

public sealed class ExtensionCatalog(string profileDirectory)
{
    public string RootDirectory { get; } = Path.Combine(ProfilePaths.YanziRoot(profileDirectory), "Extensions");

    public async Task<ExtensionCatalogSnapshot> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        List<LocalExtension> extensions = [];
        List<string> errors = [];
        if (!ProfilePaths.RejectLinks(RootDirectory))
            return new(extensions, errors);

        foreach (var directory in Directory.EnumerateDirectories(RootDirectory).Order(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var id = Path.GetFileName(directory);
            if (!LocalExtensionManifest.IsValidId(id))
                continue;

            try
            {
                var extension = await ReadDirectoryAsync(directory, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(extension.Manifest.Id, id, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The ID must match the extension directory.");
                if (extensions.Any(item => string.Equals(item.Manifest.Id, id, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("The extension ID is already present.");
                extensions.Add(extension);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
            {
                errors.Add($"{id}: {exception.Message}");
            }
        }

        return new(extensions, errors);
    }

    internal static async Task<LocalExtension> ReadDirectoryAsync(string directory, CancellationToken token)
    {
        var manifestPath = ProfilePaths.ResolveEntry(directory, "manifest.json");
        await using var stream = new FileStream(manifestPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        using var reader = new StreamReader(stream);
        var json = await reader.ReadToEndAsync(token).ConfigureAwait(false);
        var extension = new LocalExtension(LocalExtensionManifest.Parse(json), directory);
        if (extension.Manifest.ScriptLanguage is not null)
            extension.ResolveScriptEntry();
        return extension;
    }
}
