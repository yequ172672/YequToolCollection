namespace YequToolCollection.Features.StartMenu.Windowing;

public readonly record struct PixelRect(int Left, int Top, int Right, int Bottom)
{
    public int Width => Math.Max(0, Right - Left);
    public int Height => Math.Max(0, Bottom - Top);
}

public static class StartWindowPlacement
{
    internal static PixelRect TransitionBounds(PixelRect target, PixelRect button, double progress)
    {
        double collapsed = Math.Min(1, Math.Min((double)button.Width / target.Width, (double)button.Height / target.Height));
        double scale = collapsed + (1 - collapsed) * Math.Clamp(progress, 0, 1);
        double x = button.Left + button.Width / 2d;
        double y = button.Top + button.Height / 2d;
        int left = (int)Math.Round(x + (target.Left - x) * scale);
        int top = (int)Math.Round(y + (target.Top - y) * scale);
        int width = Math.Max(1, (int)Math.Round(target.Width * scale));
        int height = Math.Max(1, (int)Math.Round(target.Height * scale));
        return new(left, top, left + width, top + height);
    }

    public static TaskbarEdge InferTaskbarEdge(PixelRect monitor, PixelRect? taskbar)
    {
        if (taskbar is not { } rect)
        {
            return TaskbarEdge.Bottom;
        }

        if (rect.Width >= rect.Height)
        {
            return Math.Abs(rect.Top - monitor.Top) <= Math.Abs(rect.Bottom - monitor.Bottom)
                ? TaskbarEdge.Top
                : TaskbarEdge.Bottom;
        }

        return Math.Abs(rect.Left - monitor.Left) <= Math.Abs(rect.Right - monitor.Right)
            ? TaskbarEdge.Left
            : TaskbarEdge.Right;
    }

    public static PixelRect Calculate(PixelRect workArea, TaskbarEdge edge, int requestedWidth, int requestedHeight)
    {
        var width = Math.Min(Math.Max(1, requestedWidth), workArea.Width);
        var height = Math.Min(Math.Max(1, requestedHeight), workArea.Height);
        var left = edge == TaskbarEdge.Right ? workArea.Right - width : workArea.Left;
        var top = edge == TaskbarEdge.Bottom ? workArea.Bottom - height : workArea.Top;
        return new PixelRect(left, top, left + width, top + height);
    }
}