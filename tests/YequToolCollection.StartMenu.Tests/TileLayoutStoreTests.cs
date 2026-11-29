using System.IO;

namespace YequToolCollection.StartMenu.Tests;

public sealed class TileLayoutStoreTests
{
    [Fact]
    public void RoundTripPreservesFoldersAndUserVisualsInTheModuleProfile()
    {
        var dataRoot = Path.Combine(Path.GetTempPath(), $"StartMenu-layout-{Guid.NewGuid():N}");
        try
        {
            var store = new TileLayoutStore(dataRoot);
            var tile = new TileItem
            {
                Name = "Photo editor",
                LaunchTarget = @"C:\Apps\editor.exe",
                IconPath = @"C:\Pictures\tile.gif",
                BackgroundColor = "#123456",
            };
            var folder = new TileItem { Name = "Graphics", IsTileFolder = true, FolderTiles = [tile] };
            Assert.True(store.TrySave(new TileLayout
            {
                Groups = [new TileGroup { Name = "Work", WidthUnits = 6, Tiles = [folder] }],
            }));
            Assert.True(File.Exists(Path.Combine(dataRoot, "layout.json")));
            var group = Assert.Single(Assert.IsType<TileLayout>(store.Load()).Groups);
            Assert.Equal("Work", group.Name);
            var loadedFolder = Assert.Single(group.Tiles);
            Assert.True(loadedFolder.IsTileFolder);
            var loadedTile = Assert.Single(loadedFolder.FolderTiles);
            Assert.Equal(tile.LaunchTarget, loadedTile.LaunchTarget);
            Assert.True(loadedTile.HasCustomBackgroundColor);
            Assert.Equal(tile.BackgroundColor, loadedTile.BackgroundColor);
            Assert.Equal(tile.IconPath, loadedTile.IconPath);
        }
        finally
        {
            if (Directory.Exists(dataRoot)) Directory.Delete(dataRoot, recursive: true);
        }
    }
}