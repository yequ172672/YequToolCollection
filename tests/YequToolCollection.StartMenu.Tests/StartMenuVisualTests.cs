using YequToolCollection.Features.StartMenu;
using YequToolCollection.Features.StartMenu.Icons;
using YequToolCollection.Features.StartMenu.Windowing;

namespace YequToolCollection.StartMenu.Tests;

public sealed class StartMenuVisualTests
{
    [Fact]
    public void SelectsDifferentPackageAssetsForRowsAndWideTiles()
    {
        var folder = Directory.CreateTempSubdirectory("menu-manifest-");
        try
        {
            File.WriteAllText(Path.Combine(folder.FullName, "AppxManifest.xml"), """
                <Package><Applications>
                  <Application Id="Editor"><VisualElements Square44x44Logo="row.png" Square150x150Logo="medium.png">
                    <DefaultTile Wide310x150Logo="wide.png"/>
                  </VisualElements></Application>
                </Applications></Package>
                """);
            foreach (var name in new[] { "row.png", "medium.png", "wide.scale-200.png" })
                File.WriteAllBytes(Path.Combine(folder.FullName, name), []);
            Assert.Equal("row.png", Path.GetFileName(PackagedTileAssetLoader.ResolveApplicationIconAssetPath(folder.FullName, "Package!Editor")));
            Assert.Equal("wide.scale-200.png", Path.GetFileName(PackagedTileAssetLoader.ResolveAssetPath(folder.FullName, "Package!Editor", TileSize.Wide)));
        }
        finally { folder.Delete(true); }
    }

    [Fact]
    public void NativeBoundsExpandFromButtonAndReturnToResizedMenuOnSecondaryMonitor()
    {
        var menu = new PixelRect(-1920, 317, -807, 1039);
        var button = new PixelRect(-1190, 1040, -1140, 1080);
        var first = StartWindowPlacement.TransitionBounds(menu, button, 0);
        Assert.InRange(first.Width, 1, button.Width);
        Assert.InRange(first.Height, 1, button.Height);
        Assert.True(first.Top > menu.Top && first.Right < menu.Right);
        var previous = first;
        for (int frame = 1; frame <= 100; frame++)
        {
            var next = StartWindowPlacement.TransitionBounds(menu, button, frame / 100d);
            Assert.True(next.Width >= previous.Width && next.Height >= previous.Height);
            Assert.True(next.Top <= previous.Top && next.Left <= previous.Left);
            previous = next;
        }
        Assert.Equal(menu, previous);
        Assert.Equal(1, StartWindowPlacement.TransitionBounds(menu, new(0, 0, 1, 1), 0).Height);
    }

    [Fact]
    public void WindowSizeAndCompactTileDimensionsRoundTrip()
    {
        var size = new WindowSizePreference(865, 512, 260, false);
        Assert.Equal(size, WindowSizeStore.Deserialize(WindowSizeStore.Serialize(size)));
        Assert.Equal(100, Win10TileMetrics.Width(TileSize.CompactWide));
        Assert.Equal(48, Win10TileMetrics.Height(TileSize.CompactWide));
    }
}
