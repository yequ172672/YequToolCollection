using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.Features.Yanzi.WinUI;

internal static class YanziWindowPlacement
{
    public static ScreenPoint Cursor
    {
        get
        {
            GetCursorPos(out var point);
            return new(point.X, point.Y);
        }
    }

    public static void ConfigurePopup(Window window)
    {
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsResizable = false;
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        presenter.IsAlwaysOnTop = true;
        window.AppWindow.SetPresenter(presenter);
        try { window.AppWindow.IsShownInSwitchers = false; }
        catch (NotImplementedException)
        {
            // Some Windows 10 builds cannot set this through AppWindow.
            const int extendedStyle = -20;
            const int toolWindow = 0x80;
            const int appWindow = 0x40000;
            var handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            SetWindowLong(handle, extendedStyle, (GetWindowLong(handle, extendedStyle) | toolWindow) & ~appWindow);
        }
    }

    public static double Place(Window window, ScreenPoint point, int width, int height, bool centered = true,
        bool clamp = true)
    {
        var anchor = new PointInt32(point.X, point.Y);
        var work = DisplayArea.GetFromPoint(anchor, DisplayAreaFallback.Nearest).WorkArea;
        window.AppWindow.Move(anchor);
        var dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        var scale = dpi == 0 ? 1.0 : dpi / 96.0;
        width = (int)Math.Round(width * scale);
        height = (int)Math.Round(height * scale);
        var left = point.X - (centered ? width / 2 : 0);
        var top = point.Y - (centered ? height / 2 : 0);
        if (clamp)
        {
            left = Math.Clamp(left, work.X, work.X + Math.Max(0, work.Width - width));
            top = Math.Clamp(top, work.Y, work.Y + Math.Max(0, work.Height - height));
        }

        window.AppWindow.MoveAndResize(new(left, top, width, height));
        return scale;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW")]
    private static extern int SetWindowLong(nint hwnd, int index, int style);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out PointInt32 point);
}
