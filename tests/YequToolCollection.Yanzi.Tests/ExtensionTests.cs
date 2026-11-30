using System.Text.Json;
using Xunit;
using YequToolCollection.Features.Yanzi.Extensions;

namespace YequToolCollection.Yanzi.Tests;

public sealed class ExtensionTests
{
    [Fact]
    public async Task ImportsFenceAndUpdatesInPlaceWithoutDuplicatingOrDroppingAssets()
    {
        using var profile = new TestProfile();
        var importer = new ExtensionImporter(profile.Root);
        var catalog = new ExtensionCatalog(profile.Root);
        var extension = await importer.ImportJsonAsync("```json\n" + OpenManifest("sample", "Initial") + "\n```");
        Assert.Equal(Path.Combine(profile.Root, "yanzi", "Extensions", "sample"), extension.DirectoryPath);

        var asset = Path.Combine(extension.DirectoryPath, "data.txt");
        await File.WriteAllTextAsync(asset, "preserve");
        await importer.UpdateManifestAsync("sample", OpenManifest("sample", "Edited"));
        var snapshot = await catalog.LoadAsync();
        Assert.Empty(snapshot.Errors);
        Assert.Equal("Edited", Assert.Single(snapshot.Extensions).Manifest.Name);
        Assert.Equal("preserve", await File.ReadAllTextAsync(asset));
        await Assert.ThrowsAsync<IOException>(() => importer.ImportJsonAsync(OpenManifest("SAMPLE", "Duplicate")));
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.UpdateManifestAsync("sample", OpenManifest("other", "New ID")));
        Assert.Single(Directory.EnumerateFileSystemEntries(catalog.RootDirectory));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData(@"..\escape")]
    [InlineData("foo/bar")]
    [InlineData("C:drive")]
    [InlineData("NUL")]
    [InlineData("COM1")]
    [InlineData(".import")]
    [InlineData("abc.")]
    public async Task RejectsUnsafeManifestIds(string id)
    {
        using var profile = new TestProfile();
        await Assert.ThrowsAsync<InvalidDataException>(() => new ExtensionImporter(profile.Root).ImportJsonAsync(OpenManifest(id, "Invalid")));
        Assert.False(Directory.Exists(Path.Combine(profile.Root, "yanzi")));
    }

    [Theory]
    [InlineData("../escape.cs")]
    [InlineData(@"scripts\..\escape.ps1")]
    [InlineData(@"\absolute.cs")]
    [InlineData(@"C:\absolute.cs")]
    [InlineData("source.ps1:stream")]
    [InlineData("dir//source.ps1")]
    [InlineData("dir/device./source.ps1")]
    [InlineData("aux.ps1")]
    public async Task RejectsUnsafeScriptEntries(string entry)
    {
        using var profile = new TestProfile();
        var json = JsonSerializer.Serialize(new { id = "entry", name = "Entry", runtime = "powershell", entryPoint = entry });
        await Assert.ThrowsAsync<InvalidDataException>(() => new ExtensionImporter(profile.Root).ImportJsonAsync(json));
    }

    [Fact]
    public async Task LinkedAssetAbortsAtomicDirectoryInstall()
    {
        using var profile = new TestProfile();
        var source = Directory.CreateDirectory(Path.Combine(profile.Root, "source")).FullName;
        var outside = Directory.CreateDirectory(Path.Combine(profile.Root, "outside")).FullName;
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"), OpenManifest("safe-id", "Source"));
        await File.WriteAllTextAsync(Path.Combine(source, "ordinary.txt"), "contents");
        profile.LinkDirectory(Path.Combine(source, "linked"), outside);

        var importer = new ExtensionImporter(profile.Root);
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportDirectoryAsync(source));
        var root = new ExtensionCatalog(profile.Root).RootDirectory;
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsReparsePointsInDestination(bool linkCatalog)
    {
        using var profile = new TestProfile();
        var root = new ExtensionCatalog(profile.Root).RootDirectory;
        var destination = linkCatalog ? root : Path.Combine(root, "sample");
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var outside = Directory.CreateDirectory(Path.Combine(profile.Root, "outside")).FullName;
        profile.LinkDirectory(destination, outside);

        await Assert.ThrowsAsync<InvalidDataException>(() =>
            new ExtensionImporter(profile.Root).ImportJsonAsync(OpenManifest("sample", "Name")));
        Assert.Empty(Directory.EnumerateFileSystemEntries(outside));
    }

    [Fact]
    public async Task DirectoryImportCopiesEntryAndCatalogReportsInvalidSiblings()
    {
        using var profile = new TestProfile();
        var source = Directory.CreateDirectory(Path.Combine(profile.Root, "source")).FullName;
        Directory.CreateDirectory(Path.Combine(source, "scripts"));
        await File.WriteAllTextAsync(Path.Combine(source, "scripts", "run.ps1"), "Write-Output 'local'");
        await File.WriteAllTextAsync(Path.Combine(source, "manifest.json"),
            """{"id":"local","name":"Local","runtime":"powershell","entryPoint":"scripts/run.ps1"}""");

        var extension = await new ExtensionImporter(profile.Root).ImportDirectoryAsync(source);
        Assert.Equal("Write-Output 'local'", await File.ReadAllTextAsync(extension.ResolveScriptEntry()!));

        var catalog = new ExtensionCatalog(profile.Root);
        var sibling = Directory.CreateDirectory(Path.Combine(catalog.RootDirectory, "broken")).FullName;
        await File.WriteAllTextAsync(Path.Combine(sibling, "manifest.json"), "{");
        var snapshot = await catalog.LoadAsync();
        Assert.Equal("local", Assert.Single(snapshot.Extensions).Manifest.Id);
        Assert.StartsWith("broken:", Assert.Single(snapshot.Errors));
    }

    [Fact]
    public async Task MissingEntryAndCancellationLeaveNoInstalledExtension()
    {
        using var profile = new TestProfile();
        var importer = new ExtensionImporter(profile.Root);
        var catalog = new ExtensionCatalog(profile.Root);
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportJsonAsync(
            """{"id":"missing","name":"Missing","runtime":"csharp","entryPoint":"absent.cs"}"""));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => importer.ImportJsonAsync(
            OpenManifest("cancelled", "Cancelled"), cancellation.Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(catalog.RootDirectory));
    }

    [Fact]
    public async Task ConcurrentImportsLeaveOneCompleteInstallation()
    {
        using var profile = new TestProfile();
        var results = await Task.WhenAll(ImportAsync("First"), ImportAsync("Second"));
        var installed = Assert.Single(results.OfType<LocalExtension>());
        var catalog = new ExtensionCatalog(profile.Root);
        Assert.Equal(installed.Manifest.Name, Assert.Single((await catalog.LoadAsync()).Extensions).Manifest.Name);
        Assert.Single(Directory.EnumerateFileSystemEntries(catalog.RootDirectory));

        async Task<LocalExtension?> ImportAsync(string name)
        {
            try { return await new ExtensionImporter(profile.Root).ImportJsonAsync(OpenManifest("one", name)); }
            catch (IOException) { return null; }
        }
    }

    [Theory]
    [InlineData("file:///C:/{query}")]
    [InlineData("https://{query}.example.test/")]
    [InlineData("https://{query}@example.test/")]
    [InlineData("https://example.test/?q=literal")]
    public void RejectsInvalidQueryTemplates(string template)
    {
        var json = JsonSerializer.Serialize(new { id = "query", name = "Query", queryTargetTemplate = template });
        Assert.Throws<InvalidDataException>(() => LocalExtensionManifest.Parse(json));
    }

    internal static string OpenManifest(string id, string name) =>
        JsonSerializer.Serialize(new { id, name, openTarget = "https://example.test/" });
}
