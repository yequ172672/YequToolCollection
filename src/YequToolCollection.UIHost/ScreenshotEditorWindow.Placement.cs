using Microsoft.UI.Windowing;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotEditorWindow
{
    private void RestoreWindowSize(OverlappedPresenter presenter, ScreenshotEditorPreferences preferences,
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
        AppWindow.Changed += (window, change) =>
        {
            if (change.DidSizeChange) RememberSize(window);
        };
        AppWindow.Closing += (window, _) => RememberSize(window);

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
