using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class PopupPlacement
{
    private const uint PositionOnly = 0x0001 | 0x0004 | 0x0010 | 0x0200;
    private const uint NoActivateOrOrder = 0x0004 | 0x0010 | 0x0200;
    private NativePoint? remembered;

    public PopupPlacement(string? saved)
    {
        var parts = saved?.Split(',');
        if (parts is { Length: 2 } && int.TryParse(parts[0], out int x) && int.TryParse(parts[1], out int y))
            remembered = new(x, y);
    }

    public string? Remember(Window window)
    {
        if (GetWindowRect(new WindowInteropHelper(window).Handle, out var rect))
            remembered = new(rect.Left, rect.Top);
        return remembered is { } point ? FormattableString.Invariant($"{point.X},{point.Y}") : null;
    }

    public void Arrange(Window window, string mode)
    {
        if (!GetCursorPos(out var cursor))
            return;
        var preferred = mode == "remembered" ? remembered ?? cursor : cursor;
        nint monitor = MonitorFromPoint(preferred, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info))
            return;

        var hwnd = new WindowInteropHelper(window).EnsureHandle();
        if (GetDpiForMonitor(monitor, 0, out uint dpi, out _) != 0 || dpi == 0)
            dpi = 96;
        double scale = dpi / 96d;
        var area = info.Work;
        int areaWidth = area.Right - area.Left;
        int areaHeight = area.Bottom - area.Top;
        int width = Math.Min(areaWidth, (int)Math.Round(window.Width * scale));
        int height = Math.Min(areaHeight, (int)Math.Round(window.Height * scale));
        int offset = (int)Math.Round(12 * scale);
        int x = mode switch
        {
            "left" => area.Left,
            "right" => area.Right - width,
            "remembered" when remembered is not null => preferred.X,
            _ => preferred.X + offset + width > area.Right ? preferred.X - width - offset : preferred.X + offset
        };
        int y = mode switch
        {
            "left" or "right" => area.Top + (areaHeight - height) / 2,
            "remembered" when remembered is not null => preferred.Y,
            _ => preferred.Y + offset + height > area.Bottom ? preferred.Y - height - offset : preferred.Y + offset
        };
        x = Math.Clamp(x, area.Left, area.Right - width);
        y = Math.Clamp(y, area.Top, area.Bottom - height);

        // Move the HWND to the monitor first so WPF receives its DPI update before sizing.
        SetWindowPos(hwnd, 0, x, y, 0, 0, PositionOnly);
        SetWindowPos(hwnd, 0, x, y, width, height, NoActivateOrOrder);
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct NativePoint(int X, int Y);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(NativePoint point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
}
