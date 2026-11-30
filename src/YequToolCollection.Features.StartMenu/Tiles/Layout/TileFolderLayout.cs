using YequToolCollection.Features.StartMenu.Tiles.Models;

namespace YequToolCollection.Features.StartMenu.Tiles.Layout;

public static class TileFolderLayout
{
    public static bool MoveToGroup(TileGroup source, TileItem sourceFolder, TileGroup target,
        TileItem tile, int column, int row)
    {
        if (!source.Tiles.Contains(sourceFolder) || !sourceFolder.FolderTiles.Contains(tile)) return false;

        int folderIndex = source.Tiles.IndexOf(sourceFolder);
        bool removeFolder = sourceFolder.FolderTiles.Count == 1;
        var position = (tile.Column, tile.Row);
        if (removeFolder) source.Tiles.RemoveAt(folderIndex);
        if (!Win10GroupLayout.Add(target, tile, column, row))
        {
            (tile.Column, tile.Row) = position;
            if (removeFolder) source.Tiles.Insert(folderIndex, sourceFolder);
            return false;
        }

        sourceFolder.FolderTiles.Remove(tile);
        source.RefreshLayout();
        return true;
    }

    public static bool MoveToTile(TileGroup source, TileItem? sourceFolder, TileGroup target,
        TileItem tile, TileItem destination, string folderName, (int Column, int Row)? cell = null)
    {
        var sourceTiles = sourceFolder?.FolderTiles ?? source.Tiles;
        if (tile.IsTileFolder || tile == destination || !sourceTiles.Contains(tile) ||
            !target.Tiles.Contains(destination) ||
            (sourceFolder != null && !source.Tiles.Contains(sourceFolder)) ||
            (cell.HasValue && !destination.IsTileFolder)) return false;

        int width = Math.Min(target.ContentColumns, Win10TileMetrics.GroupColumns);
        if (tile.Size.ColumnSpan() > width ||
            (cell is { } requested && (requested.Column < 0 || requested.Row < 0 ||
                requested.Column > width - tile.Size.ColumnSpan()))) return false;

        var folder = destination;
        if (!destination.IsTileFolder)
        {
            folder = new TileItem
            {
                Name = folderName, IsTileFolder = true, Size = destination.Size,
                Column = destination.Column, Row = destination.Row,
                ForegroundColor = destination.ForegroundColor
            };
            if (destination.HasCustomBackgroundColor) folder.BackgroundColor = destination.BackgroundColor;
            target.Tiles[target.Tiles.IndexOf(destination)] = folder;
            AddOrMove(folder, destination, 0, 0);
        }

        var (column, row) = cell ?? FindFirstAvailable(folder, tile, width);
        AddOrMove(folder, tile, column, row, width);
        if (sourceFolder != folder) sourceTiles.Remove(tile);
        if (sourceFolder?.FolderTiles.Count == 0) source.Tiles.Remove(sourceFolder);
        source.RefreshLayout();
        if (source != target) target.RefreshLayout();
        return true;
    }

    public static double ContentHeight(TileItem folder)
    {
        if (folder.FolderTiles.Count == 0)
        {
            return Win10TileMetrics.CellSize;
        }

        var rows = folder.FolderTiles.Max(tile => tile.Row + tile.Size.RowSpan());
        return rows * Win10TileMetrics.CellPitch - Win10TileMetrics.Gap;
    }

    public static double RegionHeight(TileItem folder) =>
        ContentHeight(folder)
        + Win10TileMetrics.TileFolderBottomMargin;

    public static double ToLogicalY(TileGroup group, double displayY)
    {
        var logicalY = displayY;
        foreach (var folder in group.Tiles
                     .Where(tile => tile.IsTileFolder && tile.IsFolderExpanded)
                     .OrderBy(tile => tile.FolderRegionTop))
        {
            if (displayY >= folder.FolderRegionTop + folder.FolderRegionHeight)
            {
                logicalY -= folder.FolderRegionHeight;
            }
        }

        return logicalY;
    }

    public static (int Column, int Row) FindFirstAvailable(TileItem folder, TileItem tile) =>
        FindFirstAvailable(folder, tile, Win10TileMetrics.GroupColumns);

    private static (int Column, int Row) FindFirstAvailable(TileItem folder, TileItem tile, int width)
    {
        var occupied = new HashSet<(int Column, int Row)>();
        foreach (var other in folder.FolderTiles.Where(other => other != tile))
        {
            Occupy(other, other.Column, other.Row, occupied);
        }

        return FindFirstAvailable(tile, occupied, width);
    }

    public static void Normalize(TileItem folder) => Normalize(folder, Win10TileMetrics.GroupColumns);

    private static void Normalize(TileItem folder, int width)
    {
        // A profile can contain a wider child from before its group was resized.
        width = Math.Max(width, folder.FolderTiles.Select(tile => tile.Size.ColumnSpan()).DefaultIfEmpty().Max());
        var occupied = new HashSet<(int Column, int Row)>();
        foreach (var tile in folder.FolderTiles)
        {
            var column = tile.Column;
            var row = tile.Row;
            if (!CanFit(tile, column, row, occupied, width))
            {
                (column, row) = FindFirstAvailable(tile, occupied, width);
                tile.Column = column;
                tile.Row = row;
            }

            Occupy(tile, column, row, occupied);
        }
    }

    public static bool AddOrMove(TileItem folder, TileItem tile, int column, int row) =>
        AddOrMove(folder, tile, column, row, Win10TileMetrics.GroupColumns);

    private static bool AddOrMove(TileItem folder, TileItem tile, int column, int row, int width)
    {
        if (tile.IsTileFolder
            || column < 0
            || row < 0
            || column > width - tile.Size.ColumnSpan())
        {
            return false;
        }

        folder.FolderTiles.Remove(tile);
        tile.Column = column;
        tile.Row = row;
        folder.FolderTiles.Insert(0, tile);
        Normalize(folder, width);
        return true;
    }

    private static (int Column, int Row) FindFirstAvailable(
        TileItem tile,
        HashSet<(int Column, int Row)> occupied, int width)
    {
        for (var row = 0;; row++)
        {
            for (var column = 0; column <= width - tile.Size.ColumnSpan(); column++)
            {
                if (CanFit(tile, column, row, occupied, width))
                {
                    return (column, row);
                }
            }
        }
    }

    private static bool CanFit(
        TileItem tile,
        int column,
        int row,
        HashSet<(int Column, int Row)> occupied, int width)
    {
        if (column < 0 || row < 0 || column > width - tile.Size.ColumnSpan())
        {
            return false;
        }

        for (var y = row; y < row + tile.Size.RowSpan(); y++)
        {
            for (var x = column; x < column + tile.Size.ColumnSpan(); x++)
            {
                if (occupied.Contains((x, y)))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void Occupy(
        TileItem tile,
        int column,
        int row,
        HashSet<(int Column, int Row)> occupied)
    {
        for (var y = row; y < row + tile.Size.RowSpan(); y++)
        {
            for (var x = column; x < column + tile.Size.ColumnSpan(); x++)
            {
                occupied.Add((x, y));
            }
        }
    }
}
