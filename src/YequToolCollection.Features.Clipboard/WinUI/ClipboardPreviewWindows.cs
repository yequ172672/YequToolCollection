using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal static class ClipboardPreview
{
    internal static async Task<FrameworkElement> CreateAsync(ClipboardEntry entry, int decodeWidth, Presentation presentation)
    {
        if (entry.ContentType == ClipboardContentType.RichText)
            return RichClipboardPreview.Create(entry);
        if (entry.ContentType == ClipboardContentType.Image)
        {
            using var input = await OpenImageAsync(entry.Content);
            if (input is not null)
            {
                var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth, AutoPlay = false };
                await bitmap.SetSourceAsync(input);
                return new Image { Source = bitmap };
            }
            return new TextBlock { Text = presentation.Text("Missing") };
        }
        if (entry.ContentType is ClipboardContentType.File or ClipboardContentType.Video)
        {
            var paths = ContentPolicy.NormalizeLineEndings(entry.Content)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var items = await Task.Run(() => paths.Select(path => (Path: path, Exists: File.Exists(path) || Directory.Exists(path))).ToArray());
            var panel = new StackPanel { Spacing = 8 };
            foreach (var item in items)
            {
                var row = new StackPanel { Spacing = 2 };
                row.Children.Add(new TextBlock { Text = item.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                if (!item.Exists) row.Children.Add(new TextBlock { Text = presentation.Text("Missing") });
                panel.Children.Add(row);
            }
            return panel;
        }
        var text = new TextBox { IsReadOnly = true, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Text = entry.Content };
        if (entry.ContentType == ClipboardContentType.Code)
        {
            text.FontFamily = new Microsoft.UI.Xaml.Media.FontFamily("Consolas");
            text.TextWrapping = TextWrapping.NoWrap;
            ScrollViewer.SetHorizontalScrollBarVisibility(text, ScrollBarVisibility.Auto);
        }
        return text;
    }

    private static async Task<IRandomAccessStream?> OpenImageAsync(string content)
    {
        if (content.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
        {
            if (content.Length > ClipboardImages.MaximumBytes * 4L / 3 + 1024 ||
                !TierHash.TryImageData(content, out var bytes) || bytes.Length > ClipboardImages.MaximumBytes)
                return null;
            var input = new InMemoryRandomAccessStream();
            try
            {
                using var writer = new DataWriter(input);
                writer.WriteBytes(bytes);
                await writer.StoreAsync();
                writer.DetachStream();
                input.Seek(0);
                return input;
            }
            catch { input.Dispose(); throw; }
        }
        if (!File.Exists(content) || new FileInfo(content).Length > ClipboardImages.MaximumBytes) return null;
        var file = await StorageFile.GetFileFromPathAsync(content);
        return await file.OpenReadAsync();
    }
}

internal class CompactPreviewWindow : Window
{
    private readonly Presentation presentation;
    private readonly string title;
    protected readonly Grid root = new() { Padding = new Thickness(12), RowSpacing = 8 };
    private readonly TextBlock heading = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly Button close = new() { Content = new SymbolIcon(Symbol.Cancel) };

    internal CompactPreviewWindow(Presentation presentation, string title, FrameworkElement preview, Func<Task>? copy = null)
    {
        this.presentation = presentation;
        this.title = title;
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new());
        var toolbar = new Grid { ColumnSpacing = 8 };
        toolbar.ColumnDefinitions.Add(new());
        toolbar.ColumnDefinitions.Add(new() { Width = GridLength.Auto });
        toolbar.Children.Add(heading);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        Grid.SetColumn(actions, 1);
        toolbar.Children.Add(actions);
        if (copy != null)
        {
            var button = new Button { Content = new SymbolIcon(Symbol.Copy) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, presentation.Text("Copy"));
            button.Click += async (_, _) =>
            {
                try { await copy(); }
                catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
            };
            actions.Children.Add(button);
        }
        close.Click += (_, _) => Close();
        actions.Children.Add(close);
        root.Children.Add(toolbar);
        var scroller = new ScrollViewer { Content = preview, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Grid.SetRow(scroller, 1);
        root.Children.Add(scroller);
        Content = root;
        WindowChrome.UsePanel(this, root);
        AppWindow.TitleBar.ExtendsContentIntoTitleBar = true;
        void UpdateHeader()
        {
            if (heading.XamlRoot == null || heading.ActualWidth <= 0) return;
            var origin = heading.TransformToVisual(root).TransformPoint(default);
            double scale = heading.XamlRoot.RasterizationScale;
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id).SetRegionRects(
                Microsoft.UI.Input.NonClientRegionKind.Caption, [new global::Windows.Graphics.RectInt32(0, 0,
                    (int)((origin.X + heading.ActualWidth) * scale), (int)((origin.Y + heading.ActualHeight) * scale))]);
        }
        heading.Loaded += (_, _) => UpdateHeader();
        heading.SizeChanged += (_, _) => UpdateHeader();
        AppWindow.Resize(WindowChrome.ToPhysicalSize(this, 420, 320));
        root.KeyDown += (_, args) => { if (args.Key == global::Windows.System.VirtualKey.Escape) Close(); };
        presentation.LanguageChanged += Refresh;
        presentation.ThemeChanged += Refresh;
        Closed += (_, _) =>
        {
            presentation.LanguageChanged -= Refresh;
            presentation.ThemeChanged -= Refresh;
        };
        Refresh();
    }

    private void Refresh()
    {
        presentation.ApplyTo(root);
        Title = heading.Text = presentation.Text(title);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(close, presentation.Text("Close"));
    }
}

internal sealed class StickerWindow : CompactPreviewWindow
{
    internal bool Sensitive { get; }

    internal StickerWindow(Presentation presentation, FrameworkElement preview, Func<Task> copy, Func<Window, Task> save, bool sensitive)
        : base(presentation, "StickerTitle", preview, copy)
    {
        Sensitive = sensitive;
        var presenter = (Microsoft.UI.Windowing.OverlappedPresenter)AppWindow.Presenter;
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = true;
        var toolbar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        var pin = new Button();
        void UpdatePin() => pin.Content = presentation.Text(presenter.IsAlwaysOnTop ? "StickerUnpin" : "StickerPin");
        void TogglePin() { presenter.IsAlwaysOnTop = !presenter.IsAlwaysOnTop; UpdatePin(); }
        pin.Click += (_, _) => TogglePin();
        UpdatePin();
        toolbar.Children.Add(pin);
        var scroller = root.Children.OfType<ScrollViewer>().Single();
        scroller.ZoomMode = ZoomMode.Enabled;
        scroller.MinZoomFactor = 0.2f;
        scroller.MaxZoomFactor = 6;
        scroller.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        var image = preview as Image;
        double rotation = 0;
        bool flip = false;
        void Transform()
        {
            if (image == null) return;
            image.RenderTransformOrigin = new(0.5, 0.5);
            image.RenderTransform = new Microsoft.UI.Xaml.Media.CompositeTransform { Rotation = rotation, ScaleX = flip ? -1 : 1 };
        }
        void Rotate() { rotation = (rotation + 90) % 360; Transform(); }
        void Add(string key, Action execute)
        {
            var button = new Button { Content = presentation.Text(key) };
            button.Click += (_, _) => execute();
            toolbar.Children.Add(button);
        }
        if (image != null)
        {
            Add("StickerRotate", Rotate);
            Add("StickerFlip", () => { flip = !flip; Transform(); });
            var export = new Button { Content = presentation.Text("SaveAs") };
            export.Click += async (_, _) => await SaveAsync();
            toolbar.Children.Add(export);
        }
        Add("StickerResetZoom", () => { rotation = 0; flip = false; Transform(); scroller.ChangeView(0, 0, 1); });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        Grid.SetRow(toolbar, 2);
        root.Children.Add(toolbar);
        preview.DoubleTapped += (_, _) => Close();
        scroller.PointerWheelChanged += (_, args) =>
        {
            var point = args.GetCurrentPoint(scroller);
            int step = Math.Sign(point.Properties.MouseWheelDelta);
            if (args.KeyModifiers.HasFlag(global::Windows.System.VirtualKeyModifiers.Shift)) root.Opacity = Math.Clamp(root.Opacity + step * 0.05, 0.2, 1);
            else scroller.ChangeView(null, null, Math.Clamp(scroller.ZoomFactor + step * 0.1f, 0.2f, 6));
            args.Handled = true;
        };
        root.PreviewKeyDown += async (_, args) =>
        {
            var key = args.Key;
            bool ctrl = Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Control)
                .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down);
            switch (key)
            {
                case global::Windows.System.VirtualKey.Space: TogglePin(); break;
                case global::Windows.System.VirtualKey.R when image != null: Rotate(); break;
                case global::Windows.System.VirtualKey.S when ctrl && image != null: await SaveAsync(); break;
                case global::Windows.System.VirtualKey.C when ctrl: await copy(); break;
                case >= global::Windows.System.VirtualKey.Number1 and <= global::Windows.System.VirtualKey.Number4:
                    root.Opacity = (key - global::Windows.System.VirtualKey.Number1 + 1) * 0.25; break;
                case >= global::Windows.System.VirtualKey.NumberPad1 and <= global::Windows.System.VirtualKey.NumberPad4:
                    root.Opacity = (key - global::Windows.System.VirtualKey.NumberPad1 + 1) * 0.25; break;
                default: return;
            }
            args.Handled = true;
        };
        async Task SaveAsync()
        {
            try { await save(this); }
            catch (Exception error) { System.Diagnostics.Trace.TraceWarning("Sticker export: {0}", error.GetType().Name); }
        }
    }
}
