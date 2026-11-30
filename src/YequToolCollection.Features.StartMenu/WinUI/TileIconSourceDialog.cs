using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.StartMenu.Icons;

namespace YequToolCollection.Features.StartMenu.WinUI;

internal static class TileIconSourceDialog
{
    internal sealed record Selection(CustomIconSourceKind Kind, string Source, string Path);

    internal static async Task<Selection?> ShowAsync(XamlRoot root, CustomIconStore store,
        CustomIconSourceKind kind, Selection? previous, Func<string, string> text)
    {
        bool svg = kind == CustomIconSourceKind.Svg;
        var input = new TextBox { Header = text(svg ? "SVGCode" : "ImageURL"), AcceptsReturn = svg,
            TextWrapping = TextWrapping.Wrap, MinHeight = svg ? 100 : 32, MaxHeight = 220,
            Text = previous?.Kind == kind ? previous.Source : "" };
        var preview = new Image { Width = 80, Height = 80 };
        var status = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var check = new Button { Content = text(svg ? "ValidateAndPreview" : "DownloadAndPreview") };
        var panel = new StackPanel { Spacing = 8, Children = { input, check, preview, status } };
        var dialog = new ContentDialog { XamlRoot = root, Title = text(svg ? "SVGIcon" : "Network"),
            Content = panel, PrimaryButtonText = text("Apply"), CloseButtonText = text("Cancel") };
        Selection? selected = previous?.Kind == kind && File.Exists(previous.Path) ? previous : null;
        if (selected != null) preview.Source = StartMenuTileVisuals.ReadImage(selected.Path);
        async Task<bool> PrepareAsync()
        {
            string value = input.Text.Trim();
            if (selected?.Source == value) return true;
            check.IsEnabled = input.IsEnabled = dialog.IsPrimaryButtonEnabled = false;
            try
            {
                string path = svg ? await store.SaveSvgAsync(value) : await store.DownloadAsync(value);
                selected = new(kind, value, path);
                preview.Source = StartMenuTileVisuals.ReadImage(path);
                status.Text = "";
                return true;
            }
            catch (Exception error) { status.Text = StartMenuErrors.Describe(error, text); return false; }
            finally { check.IsEnabled = input.IsEnabled = dialog.IsPrimaryButtonEnabled = true; }
        }
        check.Click += async (_, _) => await PrepareAsync();
        dialog.PrimaryButtonClick += async (_, args) =>
        {
            var deferral = args.GetDeferral();
            try { args.Cancel = !await PrepareAsync(); }
            finally { deferral.Complete(); }
        };
        return await dialog.ShowAsync() == ContentDialogResult.Primary ? selected : null;
    }
}
