using System.Windows;
using YequToolCollection.Contracts;

namespace YequToolCollection.Features.Screenshot.Models;

public enum CaptureMode { Region, FocusedWindow, CurrentMonitor, Delayed, Scrolling }

public readonly record struct ScreenPixel(int X, int Y);

// Freeze the foreground HWND and cursor location before showing selection UI.
// Region is in physical virtual-desktop pixels and may have a negative origin.
public sealed record CaptureRequest(CaptureMode Mode, ForegroundTarget? Target,
    TimeSpan Delay, ScreenPixel? Cursor = null, Int32Rect? Region = null);

public enum ScrollAxis { Vertical, Horizontal }
