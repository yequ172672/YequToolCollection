using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Windows.Graphics;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal sealed class HistoryPlacement(string stateDirectory)
{
    internal const string StateFileName = "window-position.txt";
    private readonly string stateFile = Path.Combine(stateDirectory, StateFileName);

    private readonly record struct Placement(PointInt32 Position, SizeInt32? Size);

    internal void Arrange(AppWindow window, string mode)
    {
        var remembered = mode == "remembered" ? ReadPlacement() : null;
        var anchor = remembered?.Position ?? (TryGetCursor(out var cursor) ? cursor : window.Position);
        if (CalculateBounds(mode, anchor, remembered.HasValue, remembered?.Size) is { } bounds)
            window.MoveAndResize(bounds);
    }

    internal void Remember(PointInt32 point, SizeInt32 pixels, double scale)
    {
        var size = new SizeInt32((int)Math.Round(pixels.Width / scale), (int)Math.Round(pixels.Height / scale));
        string? pending = null;
        try
        {
            if (ReadPlacement() == new Placement(point, size)) return;
            pending = stateFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(pending, FormattableString.Invariant($"{point.X},{point.Y},{size.Width},{size.Height}"));
            File.Move(pending, stateFile, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save Clipboard history window placement: {0}", error.Message);
        }
        finally
        {
            if (pending != null)
                try { File.Delete(pending); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private Placement? ReadPlacement()
    {
        try
        {
            var fields = File.ReadAllText(stateFile).Split(',');
            if (fields.Length is not (2 or 4) ||
                !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int left) ||
                !int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int top))
                return null;
            SizeInt32? size = null;
            if (fields is [_, _, var width, var height] &&
                int.TryParse(width, NumberStyles.Integer, CultureInfo.InvariantCulture, out int w) && w > 0 &&
                int.TryParse(height, NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) && h > 0)
                size = new(w, h);
            return new(new(left, top), size);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        return null;
    }

    internal static RectInt32? CalculateBounds(string mode, PointInt32 anchor, bool hasRememberedPosition, SizeInt32? size = null)
    {
        nint monitor = MonitorFromPoint(anchor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return null;
        double scale = GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 && dpi != 0 ? dpi / 96d : 1;
        var area = info.Work;
        if (area.Right <= area.Left || area.Bottom <= area.Top) return null;
        anchor = new(Math.Clamp(anchor.X, area.Left, area.Right), Math.Clamp(anchor.Y, area.Top, area.Bottom));
        int width = (int)Math.Min(area.Right - area.Left, Math.Round((size?.Width ?? 940) * scale));
        int height = (int)Math.Min(area.Bottom - area.Top, Math.Round((size?.Height ?? 640) * scale));
        int offset = (int)Math.Round(12 * scale);
        int x = mode switch
        {
            "left" => area.Left,
            "right" => area.Right - width,
            "remembered" when hasRememberedPosition => anchor.X,
            _ => anchor.X + offset + width > area.Right ? anchor.X - width - offset : anchor.X + offset
        };
        int y = mode switch
        {
            "left" or "right" => area.Top + (area.Bottom - area.Top - height) / 2,
            "remembered" when hasRememberedPosition => anchor.Y,
            _ => anchor.Y + offset + height > area.Bottom ? anchor.Y - height - offset : anchor.Y + offset
        };
        return new(Math.Clamp(x, area.Left, area.Right - width), Math.Clamp(y, area.Top, area.Bottom - height), width, height);
    }

    internal static bool TryGetCursor(out PointInt32 point) => GetCursorPos(out point);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointInt32 point);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint MonitorFromPoint(PointInt32 point, uint flags);

    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);

    [DllImport("shcore.dll", ExactSpelling = true)]
    private static extern int GetDpiForMonitor(nint monitor, int type, out uint dpiX, out uint dpiY);
}
