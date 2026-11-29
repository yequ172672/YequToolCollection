using System.Windows;
using System.Windows.Interop;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.App;

public partial class HistoryWindow
{
    private readonly Presentation presentation;
    private HwndSource? backdropSource;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        backdropSource = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
        backdropSource?.AddHook(WindowMessage);
        UpdateBackdrop();
    }

    protected override void OnClosed(EventArgs e)
    {
        presentation.ThemeChanged -= UpdateBackdrop;
        if (backdropSource is { IsDisposed: false } source)
            source.RemoveHook(WindowMessage);
        backdropSource = null;
        base.OnClosed(e);
    }

    private nint WindowMessage(nint hwnd, int message, nint wParam, nint lParam, ref bool handled)
    {
        const int DwmCompositionChanged = 0x031E;
        const int Activate = 0x0006;
        if (message == DwmCompositionChanged)
            _ = Dispatcher.InvokeAsync(UpdateBackdrop);
        if (message == Activate && ((long)wParam & 0xffff) != 0 && lParam != 0)
            ActivatedFrom?.Invoke(lParam);
        return 0;
    }

    private void UpdateBackdrop()
    {
        if (backdropSource is { IsDisposed: false })
            WindowBackdropService.Apply(this, presentation.Theme,
                allowTransparency: settings.Enabled(SettingsViewModel.Translucency),
                tintOpacity: Math.Clamp(settings.Integer(SettingsViewModel.SurfaceOpacity, 50), 20, 100) / 100d);
    }
}
