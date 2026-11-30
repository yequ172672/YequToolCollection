namespace YequToolCollection.Features.StartMenu.Tiles.Models;

public enum TileSize
{
    Small,
    Medium,
    Wide,
    Large,
    CompactWide,
}

public static class TileSizeExtensions
{
    public static int ColumnSpan(this TileSize size) => size switch
    {
        TileSize.Small => 1,
        TileSize.CompactWide => 2,
        TileSize.Medium => 2,
        TileSize.Wide => 4,
        TileSize.Large => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(size)),
    };

    public static int RowSpan(this TileSize size) => size switch
    {
        TileSize.CompactWide => 1,
        TileSize.Small => 1,
        TileSize.Medium => 2,
        TileSize.Wide => 2,
        TileSize.Large => 4,
        _ => throw new ArgumentOutOfRangeException(nameof(size)),
    };
}
