using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using YequToolCollection.Contracts;

namespace YequToolCollection.UI;

public class ShellWindow : Window
{
    private IThemeService? theme;
    private HwndSource? source;

    public ShellWindow()
    {
        SetResourceReference(StyleProperty, "ShellWindow");
    }

    public void UsePresentation(IThemeService service, ImageSource? productIcon = null)
    {
        if (theme != null) theme.ThemeChanged -= RefreshBackdrop;
        theme = service;
        theme.ThemeChanged += RefreshBackdrop;
        if (productIcon != null) Icon = productIcon;
        RefreshBackdrop();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        source = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        source?.AddHook(WindowMessage);
        RefreshBackdrop();
    }

    private nint WindowMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x031E) Dispatcher.InvokeAsync(RefreshBackdrop);
        return 0;
    }

    private void RefreshBackdrop()
    {
        if (source != null && theme != null) WindowBackdropService.Apply(this, theme);
    }

    protected override void OnClosed(EventArgs e)
    {
        if (theme != null) theme.ThemeChanged -= RefreshBackdrop;
        if (source is { IsDisposed: false }) source.RemoveHook(WindowMessage);
        source = null;
        base.OnClosed(e);
    }
}
