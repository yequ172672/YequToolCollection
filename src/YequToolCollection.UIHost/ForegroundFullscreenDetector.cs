using System.Diagnostics;
using System.Runtime.InteropServices;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

/// <summary>
/// Detects whether the active foreground window is a fullscreen application (game, fullscreen video, etc.)
/// and extracts a clean display name for organizing silent screenshots into per-app subfolders.
/// </summary>
internal static class ForegroundFullscreenDetector
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MonitorDefaultToNearest = 2;
    private const int DwmwaExtendedFrameBounds = 9;
    private const int FullscreenTolerancePx = 2;

    private static readonly HashSet<string> DesktopShellClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TaskListThumbnailWnd"
    };

    private static readonly HashSet<string> GenericProductNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Microsoft® Windows® Operating System",
        "Microsoft Windows Operating System",
        "Windows Operating System"
    };

    public static string? DetectFullscreenAppName(CaptureTarget? target) =>
        DetectFullscreenApp(target).AppName;

    public static (string? AppName, PixelRect? MonitorBounds) DetectFullscreenApp(CaptureTarget? target)
    {
        nint hwnd = target?.Handle ?? 0;
        if (hwnd == 0) hwnd = GetForegroundWindow();
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd))
            return (null, null);

        string className = GetClassName(hwnd);
        if (DesktopShellClasses.Contains(className))
            return (null, null);

        if (!TryGetFullscreenMonitorBounds(hwnd, out PixelRect monitorBounds))
            return (null, null);

        uint pid = target?.ProcessId ?? 0;
        if (pid == 0)
            GetWindowThreadProcessId(hwnd, out pid);

        return (ResolveApplicationName(hwnd, pid), monitorBounds);
    }

    private static bool TryGetFullscreenMonitorBounds(nint hwnd, out PixelRect monitorBounds)
    {
        monitorBounds = default;
        nint monitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        if (monitor == 0) return false;

        var monitorInfo = new MonitorInfo { cbSize = (uint)Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref monitorInfo))
            return false;

        if (DwmGetWindowAttribute(hwnd, DwmwaExtendedFrameBounds, out Rect windowRect, Marshal.SizeOf<Rect>()) != 0)
        {
            if (!GetWindowRect(hwnd, out windowRect))
                return false;
        }

        Rect mon = monitorInfo.rcMonitor;
        bool isFullscreen = windowRect.Left <= mon.Left + FullscreenTolerancePx &&
            windowRect.Top <= mon.Top + FullscreenTolerancePx &&
            windowRect.Right >= mon.Right - FullscreenTolerancePx &&
            windowRect.Bottom >= mon.Bottom - FullscreenTolerancePx;
        if (!isFullscreen) return false;

        monitorBounds = new(mon.Left, mon.Top, mon.Right - mon.Left, mon.Bottom - mon.Top);
        return monitorBounds.Width > 0 && monitorBounds.Height > 0;
    }

    private static string? ResolveApplicationName(nint hwnd, uint pid)
    {
        string? exePath = pid != 0 ? TryGetProcessImagePath(pid) : null;
        string? exeName = string.IsNullOrWhiteSpace(exePath) ? null : Path.GetFileNameWithoutExtension(exePath);

        // UWP fullscreen apps are hosted by ApplicationFrameHost.exe; prefer the window title for them.
        if (string.Equals(exeName, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            string title = GetWindowTitle(hwnd);
            if (!string.IsNullOrWhiteSpace(title))
                return title;
        }

        if (!string.IsNullOrWhiteSpace(exePath))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(exePath);
                if (IsUsableDisplayName(info.ProductName))
                    return info.ProductName!.Trim();
                if (IsUsableDisplayName(info.FileDescription))
                    return info.FileDescription!.Trim();
            }
            catch
            {
                // Fall back to executable name or window title.
            }
        }

        if (!string.IsNullOrWhiteSpace(exeName))
            return exeName;

        string fallbackTitle = GetWindowTitle(hwnd);
        return string.IsNullOrWhiteSpace(fallbackTitle) ? null : fallbackTitle;
    }

    private static bool IsUsableDisplayName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        string trimmed = value.Trim();
        return trimmed.Length > 0 && !GenericProductNames.Contains(trimmed);
    }

    private static string? TryGetProcessImagePath(uint pid)
    {
        nint handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle == 0) return null;
        try
        {
            var buffer = new char[1024];
            uint size = (uint)buffer.Length;
            if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size) || size == 0)
                return null;
            return new string(buffer, 0, (int)size);
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static string GetClassName(nint hwnd)
    {
        var buffer = new char[256];
        int length = GetClassNameW(hwnd, buffer, buffer.Length);
        return length > 0 ? new string(buffer, 0, length) : "";
    }

    private static string GetWindowTitle(nint hwnd)
    {
        int length = GetWindowTextLengthW(hwnd);
        if (length <= 0) return "";
        var buffer = new char[length + 1];
        int copied = GetWindowTextW(hwnd, buffer, buffer.Length);
        return copied > 0 ? new string(buffer, 0, copied).Trim() : "";
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public uint cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hWnd, [Out] char[] lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(nint hWnd, [Out] char[] lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromWindow(nint hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(nint hMonitor, ref MonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(nint hWnd, out Rect lpRect);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out Rect pvAttribute, int cbAttribute);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, [Out] char[] lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(nint hObject);
}
