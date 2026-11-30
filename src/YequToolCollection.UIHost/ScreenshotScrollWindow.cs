using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.Screenshot.Capture;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Scrolling;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal static class ScreenshotScrollWindow
{
    public static async Task<CaptureResult> CaptureAsync(CaptureResult first, Presentation text, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        var window = new Window { Title = text.Text("ScreenshotScroll") };
        var layout = new StackPanel { Spacing = 8, Margin = new Thickness(12) };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var message = new TextBlock { Text = text.Text("ScreenshotScrollHelp"), TextWrapping = TextWrapping.Wrap };
        var axis = new ComboBox { ItemsSource = new[] { text.Text("ScreenshotVertical"), text.Text("ScreenshotHorizontal") }, SelectedIndex = 0 };
        var start = new Button { Content = text.Text("ScreenshotStart") };
        var finish = new Button { Content = text.Text("ScreenshotFinish"), IsEnabled = false };
        foreach (var control in new Control[] { axis, start, finish }) controls.Children.Add(control);
        layout.Children.Add(controls);
        layout.Children.Add(message);
        text.ApplyTo(layout);
        window.Content = layout;
        ((OverlappedPresenter)window.AppWindow.Presenter).IsAlwaysOnTop = true;
        window.AppWindow.Resize(WindowChrome.ToPhysicalSize(window, 440, 160));
        var area = first.DesktopBounds;
        var work = DisplayArea.GetFromPoint(new(area.X, area.Y), DisplayAreaFallback.Nearest).WorkArea;
        var size = window.AppWindow.Size;
        int y = area.Y - size.Height >= work.Y ? area.Y - size.Height : area.Y + area.Height;
        window.AppWindow.Move(new(Math.Clamp(area.X, work.X, Math.Max(work.X, work.X + work.Width - size.Width)),
            Math.Clamp(y, work.Y, Math.Max(work.Y, work.Y + work.Height - size.Height))));
        // The selector is gone. Exclude only these controls from subsequent viewport samples.
        var excluded = SetWindowDisplayAffinity(WinRT.Interop.WindowNative.GetWindowHandle(window), 0x11);
        var started = new TaskCompletionSource<ScrollAxis>(TaskCreationOptions.RunContinuationsAsynchronously);
        var finished = false;
        var closed = false;
        window.Closed += (_, _) => { closed = true; lifetime.Cancel(); };
        start.Click += (_, _) =>
        {
            start.IsEnabled = axis.IsEnabled = false;
            finish.IsEnabled = true;
            started.TrySetResult(axis.SelectedIndex == 1 ? ScrollAxis.Horizontal : ScrollAxis.Vertical);
        };
        finish.Click += (_, _) => finished = true;
        try
        {
            window.Activate();
            var direction = await started.Task.WaitAsync(lifetime.Token);
            var stitcher = new ScrollingStitcher(direction);
            stitcher.AddFrame(first.Image, lifetime.Token);
            var service = new NativeScreenCaptureService();
            var request = new CaptureRequest(CaptureMode.Scrolling, null, TimeSpan.Zero, Region: area);
            int length = direction == ScrollAxis.Vertical ? first.Image.Height : first.Image.Width;
            while (!finished)
            {
                await Task.Delay(200, lifetime.Token);
                if (finished) break;
                if (!excluded)
                {
                    var position = window.AppWindow.Position;
                    var extent = window.AppWindow.Size;
                    if (position.X < area.X + area.Width && position.X + extent.Width > area.X &&
                        position.Y < area.Y + area.Height && position.Y + extent.Height > area.Y)
                    {
                        message.Text = text.Text("ScreenshotMoveControls");
                        continue;
                    }
                }
                var next = await service.CaptureAsync(request, lifetime.Token);
                var change = await Task.Run(() => stitcher.AddFrame(next.Image, lifetime.Token), lifetime.Token);
                if (change.Disposition == ScrollFrameDisposition.Extended)
                    length = stitcher.Extent;
                message.Text = change.Disposition == ScrollFrameDisposition.Unaligned ? text.Text("ScreenshotOverlap")
                    : string.Format(text.Text("ScreenshotScrollLength"), length);
            }
            return first with { Image = await Task.Run(() => stitcher.GetImage(lifetime.Token), lifetime.Token), Mode = CaptureMode.Scrolling };
        }
        finally { if (!closed) window.Close(); }
    }

    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
}
