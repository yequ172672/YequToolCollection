using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Tiles.Models;

namespace YequToolCollection.Features.StartMenu.WinUI;

internal sealed class StartMenuTileVisuals
{
    private Dictionary<TileItem, ImageSource?> icons = [];

    internal void PrepareIcons(IEnumerable<TileGroup> groups, IReadOnlyDictionary<string, AppEntry> apps)
    {
        // Keep sources for collapsed folder children as well as the nine preview slots.
        var next = new Dictionary<TileItem, ImageSource?>();
        void Prepare(TileItem tile)
        {
            next[tile] = ReadImage(tile.IconPath) ?? (tile.IsTileFolder ? null : AppIcon(tile, apps));
            foreach (var child in tile.FolderTiles) Prepare(child);
        }
        foreach (var group in groups)
            foreach (var tile in group.Tiles) Prepare(tile);
        icons = next;
    }

    internal Grid Create(TileItem tile)
    {
        var content = new Grid
        {
            Clip = new RectangleGeometry { Rect = new Rect(0, 0, tile.PixelWidth, tile.PixelHeight) },
            IsHitTestVisible = false
        };
        if (ReadImage(tile.BackgroundImagePath) is { } background)
            content.Children.Add(new Image
            {
                Source = background, Stretch = Stretch.UniformToFill,
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new ScaleTransform { ScaleX = tile.BackgroundImageScale, ScaleY = tile.BackgroundImageScale }
            });

        var (iconX, iconY) = tile.IconPosition switch
        {
            TileIconPosition.TopLeft => (HorizontalAlignment.Left, VerticalAlignment.Top),
            TileIconPosition.TopRight => (HorizontalAlignment.Right, VerticalAlignment.Top),
            TileIconPosition.BottomLeft => (HorizontalAlignment.Left, VerticalAlignment.Bottom),
            TileIconPosition.BottomRight => (HorizontalAlignment.Right, VerticalAlignment.Bottom),
            _ => (HorizontalAlignment.Center, VerticalAlignment.Center)
        };
        double iconSize = Math.Max(1, Math.Min(tile.IconSize, Math.Min(tile.PixelWidth, tile.PixelHeight) - 12));
        bool compactLabel = tile.Size == TileSize.CompactWide && tile.ShowTitle && tile.IconPosition == TileIconPosition.Center;
        if (compactLabel) iconSize = Math.Min(24, iconSize);
        FrameworkElement mark = icons[tile] is { } icon
            ? new Image { Source = icon, Width = iconSize, Height = iconSize, Stretch = Stretch.Uniform }
            : FolderPreview(tile);
        mark.Margin = tile.IsTileFolder ? new Thickness(0) : new Thickness(compactLabel ? 2 : 5);
        mark.HorizontalAlignment = iconX;
        mark.VerticalAlignment = compactLabel
            ? tile.TitlePosition is TileTitlePosition.TopLeft or TileTitlePosition.TopCenter or TileTitlePosition.TopRight
                ? VerticalAlignment.Bottom : VerticalAlignment.Top
            : iconY;
        if (mark is Image { Source: BitmapImage bitmap } logo)
        {
            void FitLogo()
            {
                if (compactLabel || !StartMenuIconLoader.IsFullTileLogo(bitmap)) return;
                logo.Width = tile.PixelWidth;
                logo.Height = tile.PixelHeight;
                logo.Margin = new Thickness(0);
            }
            logo.ImageOpened += (_, _) => FitLogo();
            FitLogo();
        }
        content.Children.Add(mark);

        if (tile.Size != TileSize.Small && tile.ShowTitle)
        {
            var title = new TextBlock
            {
                Text = tile.Name, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(5),
                VerticalAlignment = tile.TitlePosition is TileTitlePosition.TopLeft or TileTitlePosition.TopCenter or TileTitlePosition.TopRight
                    ? VerticalAlignment.Top : VerticalAlignment.Bottom,
                TextAlignment = tile.TitlePosition switch
                {
                    TileTitlePosition.TopCenter or TileTitlePosition.BottomCenter => TextAlignment.Center,
                    TileTitlePosition.TopRight or TileTitlePosition.BottomRight => TextAlignment.Right,
                    _ => TextAlignment.Left
                }
            };
            content.Children.Add(title);
        }
        return content;
    }

    private static ImageSource AppIcon(TileItem tile, IReadOnlyDictionary<string, AppEntry> apps)
    {
        apps.TryGetValue(tile.LaunchTarget, out var app);
        return StartMenuIconLoader.Load(tile.LaunchTarget, app?.AppUserModelId ?? "", app?.PackageInstallPath ?? "", tile.Size);
    }

    private FrameworkElement FolderPreview(TileItem folder)
    {
        if (folder.IsFolderExpanded) return new FontIcon { Glyph = "\uE70E", FontSize = 18 };
        if (folder.FolderPreviewTiles.Count == 0) return new SymbolIcon(Symbol.Folder);
        var grid = new Grid { Width = folder.PixelWidth, Height = folder.PixelHeight };
        for (int i = 0; i < 3; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition());
        }
        int index = 0;
        foreach (var tile in folder.FolderPreviewTiles.Take(9))
        {
            var image = new Image { Source = icons[tile], Margin = new Thickness(2) };
            Grid.SetRow(image, index / 3);
            Grid.SetColumn(image, index++ % 3);
            grid.Children.Add(image);
        }
        return grid;
    }

    internal static ImageSource? ReadImage(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || !Uri.TryCreate(path, UriKind.Absolute, out var source)) return null;
        if (Path.GetExtension(path).ToLowerInvariant() is ".exe" or ".dll" or ".lnk") return StartMenuIconLoader.Load(path);
        return Path.GetExtension(path).Equals(".svg", StringComparison.OrdinalIgnoreCase)
            ? new SvgImageSource { UriSource = source }
            : new BitmapImage(source) { AutoPlay = true };
    }
}
