using System.IO;

namespace YequToolCollection.StartMenu.Tests;

public sealed class AppCatalogTests
{
    [Fact]
    public void CatalogRetainsNestedFoldersAndDeduplicatesVisibleLaunchTargets()
    {
        var visible = AppEntry.Application("Editor", "shell:AppsFolder\\Editor", DateTime.MinValue, catalogIdentity: "AUMID:Editor");
        var hidden = AppEntry.Application("Hidden", "shell:AppsFolder\\Hidden", DateTime.MinValue, catalogIdentity: "AUMID:Hidden");
        var duplicate = AppEntry.Application("Duplicate editor", "shell:AppsFolder\\Editor", DateTime.MinValue, catalogIdentity: "aumid:editor");
        var entries = new[] { AppEntry.Folder("Tools", [AppEntry.Folder("Editors", [visible, hidden])]),
            duplicate, AppEntry.Folder("Hidden only", [hidden]) };

        var catalog = AppEntry.VisibleCatalog(entries, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "aumid:hidden" });
        var outer = Assert.Single(catalog);
        Assert.Equal("Tools", outer.Name);
        var inner = Assert.Single(outer.Children);
        Assert.Equal("Editors", inner.Name);
        Assert.Same(visible, Assert.Single(inner.Children));
        Assert.Same(visible, Assert.Single(AppEntry.FlattenApplications(catalog)));
        Assert.Equal(2, entries[0].Children[0].Children.Count);
    }

    [Fact]
    public void CustomApplicationsSupportAnyExistingFileOrDirectory()
    {
        var directory = Directory.CreateTempSubdirectory("TileStart-CustomApp-");
        var file = Path.Combine(directory.FullName, "notes.unknown-extension");
        File.WriteAllText(file, string.Empty);
        try
        {
            Assert.True(CustomAppStore.Supports(Environment.ProcessPath!));
            Assert.True(CustomAppStore.Supports(file));
            Assert.True(CustomAppStore.Supports(directory.FullName));
            Assert.False(CustomAppStore.Supports(Path.Combine(directory.FullName, "missing")));
        }
        finally { directory.Delete(true); }
    }
}
