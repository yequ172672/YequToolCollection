using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow
{
    private const int OwnerWindowIndex = -8;
    private const int Topmost = -1;
    private const int NotTopmost = -2;
    private const uint KeepBoundsAndActivation = 0x0001 | 0x0002 | 0x0010;

    // ClipboardSession forwards the settings request synchronously through an Action.
    [ThreadStatic]
    private static HistoryWindow? settingsRequestSource;

    public static HistoryWindow? SettingsRequestSource => settingsRequestSource;

    private Window? settingsWindow;

    private void OpenSettings()
    {
        var previousSource = settingsRequestSource;
        settingsRequestSource = this;
        try { showSettings(); }
        finally { settingsRequestSource = previousSource; }
    }

    public void KeepSettingsAboveHistory(Window window)
    {
        if (!IsVisible || closed || settingsWindow == window) return;
        ReleaseSettingsWindow();
        KeepAboveHistory(window);
        settingsWindow = window;
        window.Closed += SettingsWindowClosed;
    }

    private void SettingsWindowClosed(object sender, WindowEventArgs args)
    {
        if (settingsWindow is not { } window) return;
        window.Closed -= SettingsWindowClosed;
        settingsWindow = null;
    }

    private void ReleaseSettingsWindow()
    {
        if (settingsWindow is not { } window) return;
        var handle = WindowNative.GetWindowHandle(window);
        SetOwner(handle, 0);
        SetWindowPos(handle, NotTopmost, 0, 0, 0, 0, KeepBoundsAndActivation);
        window.Closed -= SettingsWindowClosed;
        settingsWindow = null;
    }

    private void KeepAboveHistory(Window window)
    {
        var handle = WindowNative.GetWindowHandle(window);
        SetOwner(handle, WindowNative.GetWindowHandle(this));
        SetWindowPos(handle, Topmost, 0, 0, 0, 0, KeepBoundsAndActivation);
    }

    private static void SetOwner(nint window, nint owner)
    {
        if (SetWindowLongPtr(window, OwnerWindowIndex, owner) != 0) return;
        int error = Marshal.GetLastPInvokeError();
        if (error != 0)
            throw new Win32Exception(error);
    }

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
}
