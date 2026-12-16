using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Pin;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal sealed class ScreenshotPins(string profile, Presentation presentation)
{
    private readonly Lazy<PinManager> store = new(() => new(profile));
    private readonly Dictionary<Guid, Window> windows = [];
    private bool shuttingDown;

    public async Task AddAsync(CaptureResult result, CancellationToken token)
    {
        var pin = await store.Value.PinAsync(result, token);
        try { token.ThrowIfCancellationRequested(); Show(pin, result.Image); }
        catch { store.Value.Close(pin.Id); throw; }
    }

    public async Task RestoreAsync(CancellationToken token)
    {
        IReadOnlyList<PinItemState> active;
        try { active = store.Value.ActivePins; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException or ArgumentException)
        {
            System.Diagnostics.Trace.TraceWarning("Could not read screenshot pin history: {0}", error.Message);
            return;
        }
        foreach (var pin in active)
        {
            try
            {
                var image = await store.Value.ReadImageAsync(pin.Id, token);
                token.ThrowIfCancellationRequested();
                Show(pin, image);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                System.Diagnostics.Trace.TraceWarning("Could not restore pin {0}: {1}", pin.Id, error.Message);
            }
        }
    }

    public async Task ChooseAsync(XamlRoot root, CancellationToken token)
    {
        var list = new ListView { MaxHeight = 360, SelectionMode = ListViewSelectionMode.Single };
        foreach (var item in store.Value.History)
        {
            list.Items.Add(new ListViewItem { Content = $"{item.Bounds.Width} × {item.Bounds.Height}   ({item.Bounds.X}, {item.Bounds.Y})",
                Tag = item });
        }
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = presentation.Text("ScreenshotPins"), CloseButtonText = presentation.Text("ScreenshotCancel"),
            Content = list.Items.Count == 0 ? new TextBlock { Text = presentation.Text("ScreenshotNoPins") } : list,
            PrimaryButtonText = presentation.Text("ScreenshotOpenPin"), IsPrimaryButtonEnabled = false
        };
        list.SelectionChanged += (_, _) => dialog.IsPrimaryButtonEnabled = list.SelectedItem != null;
        if (await dialog.ShowAsync() != ContentDialogResult.Primary || list.SelectedItem is not ListViewItem { Tag: PinItemState selected }) return;
        token.ThrowIfCancellationRequested();
        if (windows.TryGetValue(selected.Id, out var open)) { open.Activate(); return; }
        var image = await store.Value.ReadImageAsync(selected.Id, token);
        await store.Value.RestoreAsync(selected, token);
        try { token.ThrowIfCancellationRequested(); Show(selected, image); }
        catch { store.Value.Close(selected.Id); throw; }
    }

    private void Show(PinItemState pin, BgraImage image)
    {
        int imageWidth = image.Width, imageHeight = image.Height;
        var picture = new Image { Source = ScreenshotSession.Preview(image) };
        var window = new Window { Title = presentation.Text("ScreenshotPin"), Content = picture };
        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = !pin.Locked;
        var appWindow = window.AppWindow;
        appWindow.SetPresenter(presenter);
        appWindow.MoveAndResize(new(pin.Bounds.X, pin.Bounds.Y, Math.Max(96, pin.Bounds.Width), Math.Max(96, pin.Bounds.Height)));
        global::Windows.Foundation.TypedEventHandler<AppWindow, AppWindowChangedEventArgs> onChanged = (sender, change) =>
        {
            if (!(change.DidPositionChange || change.DidSizeChange) || presenter.State == OverlappedPresenterState.Minimized) return;
            var pos = sender.Position;
            var size = sender.Size;
            if (size.Width > 0 && size.Height > 0) pin = pin with { Bounds = new(pos.X, pos.Y, size.Width, size.Height) };
        };
        appWindow.Changed += onChanged;
        var menu = new MenuFlyout();
        foreach (double zoom in new[] { 0.5, 1, 1.5, 2 })
        {
            var item = new MenuFlyoutItem { Text = $"{zoom:P0}" };
            item.Click += (_, _) =>
            {
                if (pin.Locked) return;
                pin = pin with { Zoom = zoom };
                appWindow.ResizeClient(new(Math.Max(1, (int)(imageWidth * zoom)), Math.Max(1, (int)(imageHeight * zoom))));
            };
            menu.Items.Add(item);
        }
        var locked = new ToggleMenuFlyoutItem { Text = presentation.Text("ScreenshotLockSize"), IsChecked = pin.Locked };
        locked.Click += (_, _) =>
        {
            pin = pin with { Locked = locked.IsChecked };
            presenter.IsResizable = !pin.Locked;
        };
        menu.Items.Add(locked);
        var close = new MenuFlyoutItem { Text = presentation.Text("ScreenshotClosePin") };
        close.Click += (_, _) => window.Close();
        menu.Items.Add(close);
        picture.ContextFlyout = menu;
        window.Closed += (_, _) =>
        {
            appWindow.Changed -= onChanged;
            picture.ContextFlyout = null;
            picture.Source = null;
            window.Content = null;
            windows.Remove(pin.Id);
            try
            {
                store.Value.UpdateAsync(pin).GetAwaiter().GetResult();
                if (!shuttingDown) store.Value.Close(pin.Id);
            }
            catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); }
            MemoryTrim.Schedule(force: true);
        };
        windows.Add(pin.Id, window);
        window.Activate();
    }

    public void Shutdown()
    {
        shuttingDown = true;
        foreach (var window in windows.Values.ToArray()) window.Close();
    }
}
