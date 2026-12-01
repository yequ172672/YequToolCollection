using System.Runtime.InteropServices;

namespace YequToolCollection.UIHost;

internal static class UpdateIdleDetector
{
    internal static bool CanInstall()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        if (!GetLastInputInfo(ref input) || SHQueryUserNotificationState(out int state) < 0)
            return false;
        return IsEligible(unchecked((uint)Environment.TickCount - input.Tick), state, IsForegroundFullscreen());
    }

    internal static bool IsEligible(uint idleMilliseconds, int notificationState, bool fullscreen) =>
        idleMilliseconds >= 3_600_000 && notificationState is 1 or 5 && !fullscreen;

    private static bool IsForegroundFullscreen()
    {
        nint window = GetForegroundWindow();
        if (window == 0 || window == GetShellWindow() || window == GetDesktopWindow()) return false;
        var monitor = new MonitorInfo { Size = (uint)Marshal.SizeOf<MonitorInfo>() };
        // Treat an uninspectable foreground window as busy.
        if (!GetWindowRect(window, out var bounds) || !GetMonitorInfo(MonitorFromWindow(window, 2), ref monitor))
            return true;
        return CoversMonitor(bounds, monitor.Bounds);
    }

    internal static bool CoversMonitor(Rect bounds, Rect monitor) =>
        bounds.Left <= monitor.Left && bounds.Top <= monitor.Top &&
        bounds.Right >= monitor.Right && bounds.Bottom >= monitor.Bottom;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput { public uint Size, Tick; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo { public uint Size; public Rect Bounds, WorkArea; public uint Flags; }

    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInput info);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetShellWindow();
    [DllImport("user32.dll")] private static extern nint GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint window, out Rect bounds);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfo info);
}
