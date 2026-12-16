using Microsoft.UI.Windowing;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotEditorWindow
{
    private Action RestoreWindowSize(OverlappedPresenter presenter, ScreenshotEditorPreferences preferences,
        Action<Func<ScreenshotEditorPreferences, ScreenshotEditorPreferences>> updatePreferences)
    {
        var bounds = capture.DesktopBounds;
        var display = DisplayArea.GetFromPoint(new(bounds.X, bounds.Y), DisplayAreaFallback.Nearest);
        var work = display.WorkArea;
        double scale = WindowChrome.RasterizationScale(this);
        AppWindow.MoveAndResize(ScreenshotEditorPlacement.CenterInWorkArea(work, preferences, scale), display);
        double displayScale = WindowChrome.RasterizationScale(this);
        if (displayScale != scale)
            AppWindow.MoveAndResize(ScreenshotEditorPlacement.CenterInWorkArea(work, preferences, displayScale), display);

        var lastRestoredSize = AppWindow.Size;
        var appWindow = AppWindow;
        global::Windows.Foundation.TypedEventHandler<AppWindow, AppWindowChangedEventArgs> onChanged = (window, change) =>
        {
            if (change.DidSizeChange) RememberSize(window);
        };
        global::Windows.Foundation.TypedEventHandler<AppWindow, AppWindowClosingEventArgs> onClosing = (window, _) => RememberSize(window);
        appWindow.Changed += onChanged;
        appWindow.Closing += onClosing;
        return () =>
        {
            appWindow.Changed -= onChanged;
            appWindow.Closing -= onClosing;
        };

        void RememberSize(AppWindow window)
        {
            if (presenter.State != OverlappedPresenterState.Restored) return;
            var size = window.Size;
            if (size.Width <= 0 || size.Height <= 0 ||
                (size.Width == lastRestoredSize.Width && size.Height == lastRestoredSize.Height)) return;
            lastRestoredSize = size;
            double currentScale = WindowChrome.RasterizationScale(this);
            updatePreferences(current => current with
            {
                WindowWidth = size.Width / currentScale,
                WindowHeight = size.Height / currentScale
            });
        }
    }
}
