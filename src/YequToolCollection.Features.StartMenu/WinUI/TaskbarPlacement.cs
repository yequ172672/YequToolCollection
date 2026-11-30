using System.Runtime.InteropServices;
using System.Text;
using YequToolCollection.Features.StartMenu.Windowing;
using Windows.Graphics;

namespace YequToolCollection.Features.StartMenu.WinUI;

internal static class TaskbarPlacement
{
    internal static RectInt32 FromCursor(double width, double height, double fallbackScale, out TaskbarEdge edge,
        out PixelRect button)
    {
        edge = TaskbarEdge.Bottom;
        if (!GetCursorPos(out var cursor)) cursor = default;
        button = new(cursor.X, cursor.Y, cursor.X + 1, cursor.Y + 1);
        nint monitor = MonitorFromPoint(cursor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (monitor == 0 || !GetMonitorInfo(monitor, ref info))
            return new RectInt32(cursor.X, cursor.Y, (int)Math.Round(width * fallbackScale), (int)Math.Round(height * fallbackScale));

        PixelRect? taskbar = null;
        PixelRect? startButton = null;
        EnumWindows((window, _) =>
        {
            if (MonitorFromWindow(window, 2) == monitor)
            {
                var name = new StringBuilder(64);
                GetClassName(window, name, name.Capacity);
                if (name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" && GetWindowRect(window, out var rect))
                {
                    taskbar = rect;
                    var start = FindWindowEx(window, 0, "Start", null);
                    if (start != 0 && GetWindowRect(start, out var bounds) && bounds.Width > 0 && bounds.Height > 0)
                        startButton = bounds;
                    return false;
                }
            }
            return true;
        }, 0);
        double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : fallbackScale;
        edge = StartWindowPlacement.InferTaskbarEdge(info.Monitor, taskbar);
        var placement = StartWindowPlacement.Calculate(info.WorkArea, edge,
            (int)Math.Round(width * scale), (int)Math.Round(height * scale));
        int x = edge == TaskbarEdge.Right ? placement.Right : placement.Left;
        int y = edge == TaskbarEdge.Bottom ? placement.Bottom : placement.Top;
        button = startButton ?? new PixelRect(x, y, x + 1, y + 1);
        return new RectInt32(placement.Left, placement.Top, placement.Width, placement.Height);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public PixelRect Monitor, WorkArea;
        public uint Flags;
    }

    private delegate bool EnumWindowProc(nint window, nint data);
    [DllImport("user32.dll", EntryPoint = "FindWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowEx(nint parent, nint after, string className, string? title);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint MonitorFromPoint(Point point, uint flags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool EnumWindows(EnumWindowProc callback, nint data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetClassNameW")]
    private static extern int GetClassName(nint window, StringBuilder name, int length);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern bool GetWindowRect(nint window, out PixelRect rect);
    [DllImport("shcore.dll", ExactSpelling = true)] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
}
