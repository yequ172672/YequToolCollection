using YequToolCollection.Features.StartMenu;

namespace YequToolCollection.StartMenu.Tests;

public sealed class TileLayoutTests
{
    [Fact]
    public void ContainsLaunchTargetIncludesFolderChildrenAndNormalizedTargets()
    {
        const string executable = @"C:\Apps\Tool.exe";
        var child = new TileItem
        {
            Name = "工具",
            LaunchTarget = $@"shell:AppsFolder\{executable}",
        };
        var layout = new TileLayout
        {
            Groups =
            [
                new TileGroup
                {
                    Tiles =
                    [
                        new TileItem
                        {
                            Name = "文件夹",
                            IsTileFolder = true,
                            FolderTiles = [child],
                        },
                    ],
                },
            ],
        };

        Assert.True(layout.ContainsLaunchTarget(executable));
        Assert.False(layout.ContainsLaunchTarget(executable, child));
    }

    [Fact]
    public void EmptyLaunchTargetsDoNotBlockDistinctCustomTiles()
    {
        var first = new TileItem { Name = "命令一" };
        var second = new TileItem { Name = "命令二" };
        var layout = new TileLayout
        {
            Groups = [new TileGroup { Tiles = [first] }],
        };

        Assert.False(layout.ContainsLaunchTarget(string.Empty));
        Assert.NotEqual(TileLayout.GetIdentityKey(first), TileLayout.GetIdentityKey(second));
    }

    [Fact]
    public void DropOnTileCreatesFolderAndChildCanMoveWithinIt()
    {
        var first = new TileItem { Column = 0, Row = 0 };
        var second = new TileItem { Column = 2, Row = 1, BackgroundColor = "#FF123456" };
        var group = new TileGroup { Tiles = [first, second] };

        Assert.True(TileFolderLayout.MoveToTile(group, null, group, first, second, "Folder"));
        var folder = Assert.Single(group.Tiles);
        Assert.True(folder.IsTileFolder);
        Assert.Equal((2, 1), (folder.Column, folder.Row));
        Assert.Equal(second.BackgroundColor, folder.BackgroundColor);
        Assert.True(TileFolderLayout.MoveToTile(group, folder, group, first, folder, "Folder", (0, 0)));
        Assert.Equal((0, 0), (first.Column, first.Row));
        Assert.NotEqual((first.Column, first.Row), (second.Column, second.Row));
        Assert.Equal(2, folder.FolderTiles.Count);
    }

    [Fact]
    public void RejectedMoveKeepsLastChildAndSuccessfulMoveRemovesEmptyFolder()
    {
        var child = new TileItem { Column = 2, Row = 1 };
        var folder = new TileItem { IsTileFolder = true, FolderTiles = [child] };
        var group = new TileGroup { WidthUnits = 1, HeightUnits = 1, Tiles = [folder] };

        Assert.False(TileFolderLayout.MoveToGroup(group, folder, group, child, 2, 0));
        Assert.Same(folder, Assert.Single(group.Tiles));
        Assert.Same(child, Assert.Single(folder.FolderTiles));
        Assert.Equal((2, 1), (child.Column, child.Row));
        Assert.True(TileFolderLayout.MoveToGroup(group, folder, group, child, 0, 0));
        Assert.Same(child, Assert.Single(group.Tiles));
        Assert.Empty(folder.FolderTiles);
    }
}
