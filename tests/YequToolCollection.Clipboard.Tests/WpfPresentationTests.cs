using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using Xunit;
using YequToolCollection.Contracts;
using ThemeMode = YequToolCollection.Contracts.ThemeMode;
using YequToolCollection.UI;
using YequToolCollection.Features.Clipboard;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Clipboard.Tests;

[Collection(WindowsDesktopCollection.Name)]
public sealed class WpfPresentationTests
{
    [Fact]
    public async Task HistorySettingsAndStickersLoadAndApplyLanguageAndThemeLive()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var tags = new[] { "work", "客户" };
        long id = await storage.History.SaveAsync(new ClipboardEntry
        {
            Content = "ClipboardPlus verification sample", SourceApp = "Test editor", Tags = tags, IsPinned = true,
            Note = "Initial card note"
        });
        long richId = await storage.History.SaveAsync(new ClipboardEntry
        {
            ContentType = ClipboardContentType.RichText, Content = "Formatted sample", SourceApp = "Test editor",
            HtmlContent = "<b>Formatted</b> sample<script>ignored script</script><img src='https://example.invalid/beacon'>"
        });
        long secretId = await storage.History.SaveAsync(new ClipboardEntry
        {
            Content = "Synthetic confidential text", SourceApp = "Test editor", Tags = ["password"],
            Note = "Protected card note"
        });

        long fileId = await storage.History.SaveAsync(new ClipboardEntry
        {
            ContentType = ClipboardContentType.File,
            Content = Path.Combine(profile.DirectoryPath, "missing-file.txt"),
            SourceApp = "Test editor"
        });
        await RunStaAsync(async () =>
        {
            var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            app.Resources["ProductIcon"] = new DrawingImage();
            using var theme = new ThemeAndLocalizationService(app.Resources, () => (SystemParameters.HighContrast, false));
            theme.Apply(ThemeMode.Light, "en");
            var presentation = new Presentation(theme, theme);

            var session = new SessionClipboardHistory(storage.Settings, profile.Clock);
            var workspace = new HistoryWorkspace(storage.History, session);
            var model = new HistoryViewModel(workspace.BrowseAsync, workspace.GetAsync);
            var media = new PreviewMedia(workspace.GetAsync);
            var fakeClipboard = new UnusedClipboard();
            var queue = new PasteQueueService(storage.History, storage.Settings, fakeClipboard, fakeClipboard, fakeClipboard);
            var window = new HistoryWindow(model, workspace, media, queue, () => { }, (_, _, _) => Task.CompletedTask,
                _ => { }, presentation);
            var settingsModel = new SettingsViewModel(storage.Settings, await storage.Settings.LoadAsync(), false,
                _ => Task.FromResult<Func<Task>>(() => Task.CompletedTask));
            var preferences = new ClipboardSettingsPage(settingsModel, profile.DatabasePath, () => Task.CompletedTask,
                () => Task.CompletedTask, presentation);
            var settingsShell = new ShellWindow { Content = preferences, Width = 940, Height = 680, ShowActivated = false };
            var sticker = new StickerWindow((await storage.History.GetAsync(id))!, media) { ShowActivated = false };
            try
            {
                using var guard = window.HoldOpen();
                new PopupPlacement(null).Arrange(window, "right");
                window.ApplySettings(new AppSettings());
                await window.PresentAsync(focusSearch: true);
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
                Assert.True(window.IsVisible);
                Assert.Equal("YequToolCollection", window.Title);
                Assert.NotNull(window.Icon);
                Assert.NotNull(sticker.Icon);
                VerifyHistoryBackdrop(window, theme);

                var list = Assert.IsType<ListBox>(window.FindName("Clips"));
                Assert.True(ScrollViewer.GetCanContentScroll(list));
                Assert.True(VirtualizingPanel.GetIsVirtualizing(list));
                Assert.Equal(VirtualizationMode.Recycling, VirtualizingPanel.GetVirtualizationMode(list));
                Assert.Equal(id, Assert.IsType<ClipboardEntry>(list.SelectedItem).Id);
                await VerifyCardNotes(window, list, model, id, richId, secretId);

                var preview = Assert.IsType<ContentControl>(window.FindName("PreviewHost"));
                Assert.Equal("ClipboardPlus verification sample", Assert.IsType<TextBox>(preview.Content).Text);
                await model.SelectAsync(model.Items.Single(item => item.Id == richId));
                var rich = Assert.IsType<RichTextBox>(preview.Content);
                string rendered = new TextRange(rich.Document.ContentStart, rich.Document.ContentEnd).Text;
                Assert.Contains("Formatted sample", rendered);
                Assert.DoesNotContain("ignored script", rendered);
                Assert.DoesNotContain("example.invalid", rendered);
                Assert.False(rich.IsDocumentEnabled);

                await model.SelectAsync(model.Items.Single(item => item.Id == fileId));
                var files = Assert.IsType<StackPanel>(Assert.IsType<ScrollViewer>(preview.Content).Content);
                var file = Assert.IsType<StackPanel>(files.Children[0]);
                Assert.Equal("Missing", Assert.IsType<TextBlock>(file.Children[1]).Text);

                window.ApplySettings(new AppSettings(new Dictionary<string, string> { ["app.privacy_protection"] = "true" }));
                await model.SelectAsync(model.Items.Single(item => item.Id == secretId));
                var masked = Assert.IsType<StackPanel>(preview.Content);
                Assert.Equal("Sensitive clip", Assert.IsType<TextBlock>(masked.Children[0]).Text);
                model.Reveal();
                Assert.Equal("Synthetic confidential text", Assert.IsType<TextBox>(preview.Content).Text);
                window.Dismiss();
                await window.PresentAsync(focusSearch: true);
                Assert.IsType<StackPanel>(preview.Content);

                settingsShell.Owner = window;
                settingsShell.Show();
                Assert.NotNull(settingsShell.Icon);
                await VerifyHotkeyRows(preferences, settingsModel);
                Assert.Equal("", (await storage.Settings.LoadAsync()).Get(SettingsViewModel.Open));
                sticker.Show();
                Assert.Equal("ClipboardPlus · Clipboard sticker", sticker.Title);
                var light = Assert.IsType<SolidColorBrush>(window.Background).Color;
                theme.Apply(ThemeMode.Dark, "tw");
                Assert.Equal("YequToolCollection", window.Title);
                Assert.Equal("剪貼簿++ · 剪貼簿便箋", sticker.Title);
                if (!SystemParameters.HighContrast)
                    Assert.NotEqual(light, Assert.IsType<SolidColorBrush>(window.Background).Color);

                theme.Apply(ThemeMode.Light, "zh");
                Assert.Equal("YequToolCollection", window.Title);
                Assert.Equal("剪贴板++ · 剪贴板贴纸", sticker.Title);
                await model.SelectAsync(model.Items.Single(item => item.Id == id));
                await VerifyTagManagerAndClearAsync(window, model, workspace, theme, id);
                Render(window, "history.png");
                Render(settingsShell, "settings.png");
                settingsShell.Close();
                sticker.Close();
                window.Close();
                Assert.False(window.IsVisible);
                await window.PresentAsync(focusSearch: true);
                Assert.True(window.IsVisible);
                window.Dismiss();
                await VerifyModuleLifecycleAsync(app, theme, profile.DirectoryPath);
            }
            finally
            {
                foreach (Window owned in window.OwnedWindows.Cast<Window>().ToArray())
                    owned.Close();
                sticker.Close();
                window.ClosePermanently();
                await window.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
            }
        }).WaitAsync(TimeSpan.FromSeconds(30));
    }

    private static async Task VerifyModuleLifecycleAsync(Application app, ThemeAndLocalizationService theme, string root)
    {
        string hostPath = Path.Combine(root, "host");
        string clipboardPath = Path.Combine(hostPath, "clipboard");
        await using (var seed = await TierStorage.OpenAsync(clipboardPath, createIfMissing: true))
        {
            await seed.Settings.SaveAsync(new Dictionary<string, string>
            {
                [SettingsViewModel.WinV] = "true",
                [SettingsViewModel.Open] = "Ctrl+Alt+F23"
            });
        }

        theme.Apply(ThemeMode.Light, "en");
        var host = new ModuleTestHost();
        await using var registry = new ModuleRegistry();
        var module = new ClipboardModule();
        registry.Register(module);
        int historyWindows = app.Windows.OfType<HistoryWindow>().Count();
        await registry.StartAsync(host.Context(hostPath, theme, theme));
        Assert.Equal("clipboard", module.Id);
        Assert.Equal("Clipboard", module.DisplayName);
        theme.Apply(ThemeMode.Light, "zh");
        Assert.Equal("剪贴板", module.DisplayName);
        theme.Apply(ThemeMode.Light, "en");
        Assert.Equal(historyWindows, app.Windows.OfType<HistoryWindow>().Count());
        Assert.Equal(1, host.ClipboardSubscribers);
        Assert.Contains(ShellGesture.WinV, host.Shell.Keys);
        Assert.DoesNotContain(new(HotkeyModifiers.Win, 'V'), host.Hotkeys.Keys);
        await module.ActivateAsync("settings", CancellationToken.None);
        Assert.Equal("clipboard", host.Section);
        Assert.Equal(historyWindows, app.Windows.OfType<HistoryWindow>().Count());

        var descriptor = Assert.Single(module.GetSettingsPages());
        var view = Assert.IsType<ContentControl>(descriptor.CreateView());
        var shell = new ShellWindow { Content = view, Width = 700, Height = 530, ShowActivated = false };
        shell.Show();
        try
        {
            var page = Assert.IsType<ClipboardSettingsPage>(view.Content);
            var tabs = Assert.IsType<TabControl>(page.FindName("Pages"));
            tabs.SelectedItem = tabs.Items.OfType<TabItem>().Single(item => Equals(item.Tag, "Hotkeys"));
            shell.UpdateLayout();
            var winV = Assert.Single(Descendants<CheckBox>(tabs),
                field => System.Windows.Automation.AutomationProperties.GetName(field) == theme.Text("WinVTakeover"));
            winV.IsChecked = false;
            await descriptor.ApplyAsync!(CancellationToken.None);
            Assert.Empty(host.Shell);
            Assert.Contains(new(HotkeyModifiers.Control | HotkeyModifiers.Alt, 0x86), host.Hotkeys.Keys);

            await module.ActivateAsync("show", CancellationToken.None);
            Assert.Equal(historyWindows + 1, app.Windows.OfType<HistoryWindow>().Count());
            Assert.True(host.Freezes >= 1);

            var pause = Assert.Single(module.GetTrayActions(), item => item.Command.Command == "toggle-capture");
            Assert.False(pause.Checked);
            await registry.ActivateAsync(pause.Command);
            Assert.True(Assert.Single(module.GetTrayActions(), item => item.Command == pause.Command).Checked);
            Assert.Equal(1, host.ClipboardSubscribers);

            await registry.SetPausedAsync(module.Id, true);
            Assert.Equal(0, host.ClipboardSubscribers);
            Assert.Empty(host.Hotkeys);
            Assert.Equal(historyWindows, app.Windows.OfType<HistoryWindow>().Count());
            Assert.IsType<TextBlock>(view.Content);

            await registry.SetPausedAsync(module.Id, false);
            Assert.Equal(1, host.ClipboardSubscribers);
            Assert.Equal(historyWindows, app.Windows.OfType<HistoryWindow>().Count());
            Assert.IsType<ClipboardSettingsPage>(view.Content);
            Assert.True(Assert.Single(module.GetTrayActions(), item => item.Command == pause.Command).Checked);
        }
        finally { shell.Close(); }
        await registry.DisposeAsync();
        Assert.Equal(0, host.ClipboardSubscribers);
        Assert.Empty(host.Hotkeys);
    }

    private static async Task VerifyTagManagerAndClearAsync(HistoryWindow window, HistoryViewModel model,
        HistoryWorkspace workspace, ThemeAndLocalizationService theme, long pinnedId)
    {
        long tagged = await workspace.AddTaggedClipAsync(new ClipboardEntry
        {
            Content = "disposable forced-clear item", Note = "force deletes this note"
        }, "work");
        await workspace.SaveTagAsync(new("empty"));
        var manager = new TagManagerWindow(workspace, "work") { Owner = window, ShowActivated = false };
        manager.Show();
        var editor = Assert.IsType<Grid>(manager.FindName("Editor"));
        await WaitAsync(() => editor.IsEnabled);
        Assert.Equal("#work · 2", Assert.IsType<TextBlock>(manager.FindName("Heading")).Text);
        var tags = Assert.IsType<ListBox>(manager.FindName("Tags"));
        Assert.True(tags.Items.Count >= 5);
        var swatches = Assert.IsType<WrapPanel>(manager.FindName("Swatches"));
        Assert.Equal(10, swatches.Children.Count);
        var pink = Assert.IsType<Button>(swatches.Children[0]);
        pink.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitAsync(() => editor.IsEnabled);
        Assert.Contains(new TagUsage("work", "#E75B8E", 2), await workspace.TagUsagesAsync());
        Assert.Equal("管理标签", manager.Title);
        Assert.Equal("重置颜色", Assert.IsType<Button>(swatches.Children[9]).Content);
        Render(manager, "tag-manager.png");
        theme.Apply(ThemeMode.Light, "tw");
        Assert.Equal("管理標籤", manager.Title);
        Assert.Equal("重設顏色", Assert.IsType<Button>(swatches.Children[9]).Content);
        theme.Apply(ThemeMode.Light, "en");
        Assert.Equal("Reset color", Assert.IsType<Button>(swatches.Children[9]).Content);
        Assert.IsType<Button>(swatches.Children[9]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitAsync(() => editor.IsEnabled);
        Assert.Contains(new TagUsage("work", null, 2), await workspace.TagUsagesAsync());
        manager.Close();

        await model.FilterAsync(ClipboardContentType.Text, "work");
        var trash = Assert.IsType<Button>(window.FindName("ClearHistoryButton"));
        Assert.Contains("work", Assert.IsType<string>(trash.ToolTip));
        await ClickClearAsync(confirm: false);
        Assert.NotNull(await workspace.GetAsync(tagged));
        await ClickClearAsync(confirm: true);
        await WaitAsync(() => model.Items.All(item => item.Id != tagged));
        Assert.Null(await workspace.GetAsync(tagged));
        Assert.NotNull(await workspace.GetAsync(pinnedId));
        await model.FilterAsync(null, null);
        await model.SelectAsync(model.Items.Single(item => item.Id == pinnedId));
        theme.Apply(ThemeMode.Light, "zh");

        async Task ClickClearAsync(bool confirm)
        {
            var respond = window.Dispatcher.InvokeAsync(() =>
            {
                var dialog = window.OwnedWindows.OfType<ChoiceDialog>().Single();
                try
                {
                    Assert.Equal("Force delete tagged clips", dialog.Title);
                    Assert.Contains(Descendants<TextBlock>(dialog), block => block.Text.Contains("notes or other tags"));
                    Assert.Contains(Descendants<TextBlock>(dialog), block => block.Text.Contains("work"));
                    if (confirm)
                        Descendants<Button>(dialog).Single(button => Equals(button.Content, dialog.Title))
                            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                }
                finally
                {
                    if (dialog.IsVisible)
                        dialog.Close();
                }
            }, DispatcherPriority.ApplicationIdle);
            trash.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await respond;
        }

        static async Task WaitAsync(Func<bool> condition)
        {
            for (int i = 0; i < 100 && !condition(); i++)
                await Task.Delay(20);
            Assert.True(condition());
        }
    }

    private static async Task VerifyCardNotes(HistoryWindow window, ListBox list, HistoryViewModel model,
        long notedId, long emptyId, long protectedId)
    {
        Assert.Equal((Visibility.Visible, "Initial card note"), CardNote(notedId));
        Assert.Equal((Visibility.Collapsed, ""), CardNote(emptyId));
        Assert.Equal((Visibility.Visible, "Protected card note"), CardNote(protectedId));

        var editor = Assert.IsType<TextBox>(window.FindName("NoteBox"));
        var save = Assert.IsType<Button>(window.FindName("SaveAnnotation"));
        editor.Text = "Saved card note\nSecond line";
        Assert.True(save.IsEnabled);
        save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int attempt = 0; attempt < 100 && model.Items.SingleOrDefault(item => item.Id == notedId)?.Note != editor.Text; attempt++)
            await Task.Delay(10);
        Assert.Equal("Saved card note\nSecond line", model.Items.Single(item => item.Id == notedId).Note);
        Assert.Equal((Visibility.Visible, "Saved card note Second line"), CardNote(notedId));

        (Visibility, string) CardNote(long id)
        {
            var item = model.Items.Single(item => item.Id == id);
            list.ScrollIntoView(item);
            list.UpdateLayout();
            var card = Assert.IsType<ListBoxItem>(list.ItemContainerGenerator.ContainerFromItem(item));
            var text = Assert.Single(Descendants<TextBlock>(card), block => block.Name == "CardNoteText");
            var row = Assert.IsType<DockPanel>(VisualTreeHelper.GetParent(text));
            Assert.Equal(TextTrimming.CharacterEllipsis, text.TextTrimming);
            return (row.Visibility, text.Text);
        }
    }

    private static async Task VerifyHotkeyRows(ClipboardSettingsPage preferences, SettingsViewModel model)
    {
        var pages = Assert.IsType<TabControl>(preferences.FindName("Pages"));
        pages.SelectedItem = pages.Items.OfType<TabItem>().Single(tab => Equals(tab.Header, "Hotkeys"));
        preferences.UpdateLayout();
        var recorders = Descendants<HotkeyRecorder>(pages).ToArray();
        Assert.Equal(4, recorders.Length);
        Assert.Equal("Alt+C", recorders[0].Content);
        var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(recorders[0]), 0, Key.Escape)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent
        };
        recorders[0].RaiseEvent(escape);
        Assert.True(escape.Handled);
        Assert.Equal("Alt+C", model.Groups["Hotkeys"][0].Value);
        var row = Assert.IsType<StackPanel>(VisualTreeHelper.GetParent(recorders[0]));
        var clear = Assert.IsType<Button>(row.Children[1]);
        Assert.Equal("×", clear.Content);
        clear.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("Unassigned", recorders[0].Content);
        Assert.Equal("Alt+Shift+V", recorders[1].Content);
        await preferences.ApplyAsync(CancellationToken.None);
        Assert.Equal("", model.Groups["Hotkeys"][0].Value);
        pages.SelectedIndex = 0;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
                yield return match;
            foreach (var descendant in Descendants<T>(child))
                yield return descendant;
        }
    }

    private static void VerifyHistoryBackdrop(HistoryWindow window, ThemeAndLocalizationService theme)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        var target = HwndSource.FromHwnd(hwnd)!.CompositionTarget!;
        var canvas = Assert.IsType<SolidColorBrush>(window.FindResource("Canvas"));
        Assert.Same(canvas, window.Background);
        Assert.Equal(1d, window.Opacity);
        Assert.False(window.AllowsTransparency);
        Assert.Equal("Frosted translucency", Presentation.Text("Translucency"));

        bool supported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621);
        if (supported)
            Assert.Equal(1, ReadDwmAttribute(hwnd, 38));

        window.ApplySettings(new AppSettings(new Dictionary<string, string>
        {
            [SettingsViewModel.Translucency] = "true",
            [SettingsViewModel.SurfaceOpacity] = "35"
        }));
        Assert.Equal(1d, window.Opacity);
        if (supported && !SystemParameters.HighContrast && ReadDwmAttribute(hwnd, 38) == 3)
        {
            Assert.Equal(3, ReadDwmAttribute(hwnd, 38));
            Assert.Equal(0, ReadDwmAttribute(hwnd, 20));
            Assert.Equal(Colors.Transparent, target.BackgroundColor);
            var tint = Assert.IsType<SolidColorBrush>(window.Background);
            Assert.Equal(canvas.Color, tint.Color);
            Assert.Equal(0.35, tint.Opacity);
            Assert.Equal(1d, canvas.Opacity);

            theme.Apply(ThemeMode.Dark, "tw");
            Assert.Equal("毛玻璃半透明", Presentation.Text("Translucency"));
            Assert.Equal(3, ReadDwmAttribute(hwnd, 38));
            Assert.Equal(1, ReadDwmAttribute(hwnd, 20));
            Assert.Equal(((SolidColorBrush)window.FindResource("Canvas")).Color,
                Assert.IsType<SolidColorBrush>(window.Background).Color);
            Assert.Equal(0.35, window.Background.Opacity);
            Assert.Equal(1d, window.Opacity);
        }
        else
        {
            Assert.Same(canvas, window.Background);
            Assert.Equal(Assert.IsType<SolidColorBrush>(window.Background).Color, target.BackgroundColor);
        }

        window.ApplySettings(new AppSettings());
        if (supported)
            Assert.Equal(1, ReadDwmAttribute(hwnd, 38));
        Assert.Same(window.FindResource("Canvas"), window.Background);
        Assert.Equal(Assert.IsType<SolidColorBrush>(window.Background).Color, target.BackgroundColor);
        Assert.Equal(1d, window.Opacity);
        theme.Apply(ThemeMode.Light, "zh");
        Assert.Equal("毛玻璃半透明", Presentation.Text("Translucency"));
        theme.Apply(ThemeMode.Light, "en");
    }

    private static int ReadDwmAttribute(nint hwnd, int attribute)
    {
        Assert.Equal(0, DwmGetWindowAttribute(hwnd, attribute, out int value, sizeof(int)));
        return value;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out int value, int size);

    private static void Render(Window window, string name)
    {
        window.UpdateLayout();
        var visual = Assert.IsAssignableFrom<FrameworkElement>(window.Content);
        int width = (int)Math.Ceiling(visual.ActualWidth + visual.Margin.Left + visual.Margin.Right);
        int height = (int)Math.Ceiling(visual.ActualHeight + visual.Margin.Top + visual.Margin.Bottom);
        Assert.True(width > 400 && height > 300);
        var artwork = new DrawingVisual();
        using (var context = artwork.RenderOpen())
        {
            context.DrawRectangle(window.Background, null, new Rect(0, 0, width, height));
            var content = new VisualBrush(visual)
            {
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(visual.Margin.Left, visual.Margin.Top, visual.ActualWidth, visual.ActualHeight),
                Stretch = Stretch.Fill
            };
            context.DrawRectangle(content, null, new Rect(visual.Margin.Left, visual.Margin.Top, visual.ActualWidth, visual.ActualHeight));
        }
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(artwork);
        if (Environment.GetEnvironmentVariable("CLIPBOARDPLUS_SMOKE_RENDER") is { } directory && Directory.Exists(directory))
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(directory, name));
            encoder.Save(stream);
        }
    }

    private static Task RunStaAsync(Func<Task> run) =>
        Win32ClipboardCodecTests.OnSta(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            ThreadSynchronizationContext(dispatcher);
            Task? operation = null;
            _ = dispatcher.InvokeAsync(() => operation = RunAndShutdownAsync());
            Dispatcher.Run();
            operation!.GetAwaiter().GetResult();

            async Task RunAndShutdownAsync()
            {
                try { await run(); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Background); }
            }
        });

    private static void ThreadSynchronizationContext(Dispatcher dispatcher) =>
        SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));

    private sealed class UnusedClipboard : IClipboardPort, IPastePayloadResolver, IPasteDispatcher
    {
        public Task<ClipboardSnapshot?> ReadAsync(uint sequence, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<uint> WriteAsync(ClipboardSnapshot payload, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<ClipboardSnapshot> ResolveAsync(ClipboardEntry entry, bool plain, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
        public Task<bool> PasteAsync(PasteTarget target, PasteMethod method, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
