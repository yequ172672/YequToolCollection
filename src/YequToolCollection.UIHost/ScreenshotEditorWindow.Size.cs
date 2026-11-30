using Windows.Graphics;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

internal static class ScreenshotEditorPlacement
{
    public static RectInt32 CenterInWorkArea(RectInt32 work, ScreenshotEditorPreferences preferences, double scale)
    {
        int width = (int)Math.Clamp(Math.Round(preferences.WindowWidth * scale), 1, work.Width);
        int height = (int)Math.Clamp(Math.Round(preferences.WindowHeight * scale), 1, work.Height);
        return new(work.X + (work.Width - width) / 2, work.Y + (work.Height - height) / 2, width, height);
    }
}
