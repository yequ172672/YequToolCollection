using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using YequToolCollection.Contracts;

namespace YequToolCollection.UI;

public static class WindowBackdropService
{
    private const int UseImmersiveDarkMode = 20;
    private const int SystemBackdropType = 38;
    private const int NoBackdrop = 1;
    private const int TransientWindow = 3;

    public static void Apply(Window window, IThemeService theme, bool allowTransparency = true, double tintOpacity = 0.82)
    {
        var source = HwndSource.FromHwnd(new WindowInteropHelper(window).Handle);
        if (source?.CompositionTarget is not { } target)
            return;
        var canvas = (SolidColorBrush)window.FindResource("Canvas");
        bool requested = allowTransparency && !theme.HighContrast &&
            ThemeAndLocalizationService.Personalization("EnableTransparency") is not 0;
        if (ApplyNative(source.Handle, requested, theme.IsDark))
        {
            var tint = canvas.CloneCurrentValue();
            tint.Opacity = Math.Clamp(tintOpacity, 0, 1);
            tint.Freeze();
            window.Background = tint;
            target.BackgroundColor = Colors.Transparent;
        }
        else
        {
            window.SetResourceReference(Window.BackgroundProperty, "Canvas");
            target.BackgroundColor = canvas.Color;
        }
    }

    private static bool ApplyNative(nint hwnd, bool requested, bool dark)
    {
        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 17763))
        {
            int attribute = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18985) ? UseImmersiveDarkMode : 19;
            SetAttribute(hwnd, attribute, dark ? 1 : 0);
        }

        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 22621))
            return false;

        if (requested &&
            SetAttribute(hwnd, SystemBackdropType, TransientWindow) >= 0 &&
            DwmExtendFrameIntoClientArea(hwnd, new Margins(-1, -1, -1, -1)) >= 0)
            return true;

        // Also roll back a successful attribute change if extending the frame failed.
        SetAttribute(hwnd, SystemBackdropType, NoBackdrop);
        DwmExtendFrameIntoClientArea(hwnd, default);
        return false;
    }

    private static int SetAttribute(nint hwnd, int attribute, int value) =>
        DwmSetWindowAttribute(hwnd, attribute, in value, sizeof(int));

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct Margins(int left, int right, int top, int bottom)
    {
        public readonly int Left = left;
        public readonly int Right = right;
        public readonly int Top = top;
        public readonly int Bottom = bottom;
    }

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmSetWindowAttribute(nint hwnd, int attribute, in int value, int size);

    [DllImport("dwmapi.dll", ExactSpelling = true)]
    private static extern int DwmExtendFrameIntoClientArea(nint hwnd, in Margins margins);
}

