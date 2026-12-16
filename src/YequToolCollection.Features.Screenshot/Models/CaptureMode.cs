namespace YequToolCollection.Features.Screenshot.Models;

public enum CaptureMode { Region, FocusedWindow, CurrentMonitor, Delayed, Scrolling, SilentFullscreen }

public sealed record CaptureTarget(nint Handle, uint ProcessId);

// Freeze the foreground HWND and cursor location before showing selection UI.
// Region is in physical virtual-desktop pixels and may have a negative origin.
public sealed record CaptureRequest(CaptureMode Mode, CaptureTarget? Target,
    TimeSpan Delay, PixelPoint? Cursor = null, PixelRect? Region = null);

public enum ScrollAxis { Vertical, Horizontal }
