using System.Runtime.InteropServices;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;

namespace YequToolCollection.UI;

public static class WindowChrome
{
    public static void UseMica(Window window) => window.SystemBackdrop = new MicaBackdrop();

    public static void UsePanel(Window window, Panel content)
    {
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(false, false);
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        presenter.IsResizable = false;
        window.AppWindow.SetPresenter(presenter);
        try { window.AppWindow.IsShownInSwitchers = false; }
        catch (NotImplementedException) { }
        catch (COMException) { }
        bool supported = DesktopAcrylicController.IsSupported();
        // Desktop Acrylic supplies its own solid backdrop when transparency is disabled.
        if (supported) window.SystemBackdrop = new DesktopAcrylicBackdrop();
        string style = supported ? "YequAcrylicPanelStyle" : "YequOpaquePanelStyle";
        content.Style = (Style)Application.Current.Resources[style];
    }

    public static double RasterizationScale(Window window)
    {
        uint dpi = GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(window));
        return dpi == 0 ? 1 : dpi / 96.0;
    }

    public static SizeInt32 ToPhysicalSize(Window window, double width, double height)
    {
        double scale = RasterizationScale(window);
        return new((int)Math.Round(width * scale), (int)Math.Round(height * scale));
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetDpiForWindow(nint hwnd);
}
