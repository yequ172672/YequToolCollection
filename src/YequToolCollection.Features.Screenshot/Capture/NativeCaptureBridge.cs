using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Capture;

public enum CaptureBackend : uint { Auto, Dxgi, Wgc, GdiPlus }

[Flags]
public enum SelectorOptions : uint { WindowSnap = 1, ElementSnap = 2, Magnifier = 4, ColorPicker = 8, ConfirmOnRelease = 16 }

public abstract record SelectorResult;
public sealed record SelectedRegion(PixelRect Bounds) : SelectorResult;
public sealed record PickedColor(PixelPoint Position, PixelColor Color) : SelectorResult;

// Invoke on a worker thread. The native selector pumps messages for the duration
// of Select. No pointer to a managed buffer survives either synchronous call.
public static class NativeCaptureBridge
{
    private const string Library = @"Screenshot\native\Screenshot.Native.dll";
    private const DllImportSearchPath SearchPaths = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;
    private const int Retry = unchecked((int)0x800704D5); // HRESULT_FROM_WIN32(ERROR_RETRY)

    public static PixelRect GetDesktopBounds()
    {
        CheckStatus(ScreenshotDesktopBoundsV1(out var bounds), default);
        return bounds;
    }

    /// <summary>Looks up a physical point, or uses the current pointer with a primary-monitor fallback.</summary>
    public static PixelRect GetMonitorBounds(PixelPoint? cursor = null)
    {
        int status = cursor is { } point
            ? ScreenshotMonitorBoundsV1(in point, out var bounds)
            : ScreenshotMonitorBoundsV1(nint.Zero, out bounds);
        CheckStatus(status, default);
        return bounds;
    }

    public static uint GetMonitorDpi(PixelPoint cursor)
    {
        CheckStatus(ScreenshotMonitorDpiV1(cursor, out uint dpi), default);
        return dpi;
    }

    public static SnapTarget? HitTest(PixelPoint cursor, bool includeUiElements, nint excludedOverlay)
    {
        int status = ScreenshotHitTestV1(cursor, includeUiElements ? 1u : 0u, excludedOverlay, out var snap);
        if (status == 1) return null; // S_FALSE
        CheckStatus(status, default);
        return new(snap.Region, snap.Window, snap.IsUiElement != 0);
    }

    public static BgraImage Capture(PixelRect desktop, CaptureBackend backend, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pixels = AllocateFrame(desktop, out int stride);
        int status = ScreenshotCaptureV1(desktop, backend, pixels, stride, (uint)pixels.Length,
            out double dpiX, out double dpiY, token.WaitHandle.SafeWaitHandle);
        CheckStatus(status, token);
        return new BgraImage(pixels, desktop.Width, desktop.Height, stride, dpiX, dpiY);
    }

    public static (BgraImage Image, PixelRect Bounds) CaptureWindow(CaptureTarget target, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(target);
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            CheckStatus(ScreenshotWindowBoundsV1(target.Handle, target.ProcessId, out var bounds), token);
            var pixels = AllocateFrame(bounds, out int stride);
            int status = ScreenshotCaptureWindowV1(target.Handle, target.ProcessId, bounds, pixels, stride,
                (uint)pixels.Length, out double dpiX, out double dpiY, token.WaitHandle.SafeWaitHandle);
            if (status == Retry && attempt < 2) continue;
            CheckStatus(status, token);
            return (new BgraImage(pixels, bounds.Width, bounds.Height, stride, dpiX, dpiY), bounds);
        }
    }

    public static SelectorResult Select(SelectorOptions options, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        int status = ScreenshotSelectV1(options, out var value, token.WaitHandle.SafeWaitHandle);
        CheckStatus(status, token);
        return ReadSelection(value);
    }

    public static SelectorResult Select(SelectorOptions options, PixelRect desktop, BgraImage frame, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(frame);
        if (desktop.Width != frame.Width || desktop.Height != frame.Height)
            throw new ArgumentException("Desktop bounds must match the frozen frame dimensions.", nameof(desktop));
        int status = ScreenshotSelectFrameV1(options, desktop, frame.Pixels, frame.Stride, (uint)frame.Pixels.Length,
            out var value, token.WaitHandle.SafeWaitHandle);
        CheckStatus(status, token);
        return ReadSelection(value);
    }

    private static SelectorResult ReadSelection(NativeSelection value) => value.Kind switch
    {
        0 => new SelectedRegion(value.Region),
        1 => new PickedColor(new(value.X, value.Y), new((byte)value.Argb, (byte)(value.Argb >> 8),
            (byte)(value.Argb >> 16), (byte)(value.Argb >> 24))),
        _ => throw new InvalidDataException("Unrecognized screenshot selection kind.")
    };

    private static byte[] AllocateFrame(PixelRect desktop, out int stride)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(desktop.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(desktop.Height);
        if ((long)desktop.X + desktop.Width > int.MaxValue || (long)desktop.Y + desktop.Height > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(desktop));
        stride = checked(desktop.Width * 4);
        return new byte[checked(stride * desktop.Height)];
    }

    private static void CheckStatus(int status, CancellationToken token)
    {
        if (status == unchecked((int)0x800704C7)) throw new OperationCanceledException(token);
        if (status < 0) Marshal.ThrowExceptionForHR(status, new IntPtr(-1));
        if (status != 0) throw new InvalidDataException("Incomplete screenshot result.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSelection
    {
        public uint Kind;
        public PixelRect Region;
        public int X, Y;
        public uint Argb;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSnap
    {
        public PixelRect Region;
        public nint Window;
        public uint IsUiElement;
    }

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotCaptureV1(PixelRect desktop, CaptureBackend backend, [Out] byte[] pixels,
        int stride, uint capacity, out double dpiX, out double dpiY, SafeWaitHandle cancelEvent);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotSelectV1(SelectorOptions flags, out NativeSelection selection, SafeWaitHandle cancelEvent);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotDesktopBoundsV1(out PixelRect desktop);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotMonitorBoundsV1(in PixelPoint cursor, out PixelRect desktop);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotMonitorBoundsV1(nint cursor, out PixelRect desktop);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotMonitorDpiV1(PixelPoint cursor, out uint dpi);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotWindowBoundsV1(nint window, uint processId, out PixelRect desktop);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotCaptureWindowV1(nint window, uint processId, PixelRect desktop,
        [Out] byte[] pixels, int stride, uint capacity, out double dpiX, out double dpiY, SafeWaitHandle cancelEvent);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotHitTestV1(PixelPoint cursor, uint includeElements,
        nint excludedOverlay, out NativeSnap snap);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotSelectFrameV1(SelectorOptions flags, PixelRect desktop, [In] byte[] pixels,
        int stride, uint capacity, out NativeSelection selection, SafeWaitHandle cancelEvent);
}
