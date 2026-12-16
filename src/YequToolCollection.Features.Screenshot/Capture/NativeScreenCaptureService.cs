using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Capture;

public sealed class NativeScreenCaptureService(
    CaptureBackend backend = CaptureBackend.Auto,
    SelectorOptions selectorOptions = SelectorOptions.WindowSnap | SelectorOptions.ElementSnap | SelectorOptions.Magnifier)
    : IScreenCaptureService
{
    public async Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfLessThan(request.Delay, TimeSpan.Zero);
        if (request.Delay > TimeSpan.Zero)
            await Task.Delay(request.Delay, cancellationToken).ConfigureAwait(false);

        if (request.Region is null && request.Mode is (CaptureMode.Region or CaptureMode.Delayed or CaptureMode.Scrolling))
        {
            return await Task.Factory.StartNew(
                () => SelectRegion(request.Mode, cancellationToken), cancellationToken,
                TaskCreationOptions.LongRunning, TaskScheduler.Default).ConfigureAwait(false);
        }

        return await Task.Run(() => Capture(request, cancellationToken), cancellationToken).ConfigureAwait(false);
    }

    private CaptureResult Capture(CaptureRequest request, CancellationToken token)
    {
        if (request.Mode == CaptureMode.FocusedWindow)
        {
            var target = request.Target ?? throw new ArgumentException("A frozen foreground window is required.", nameof(request));
            var (image, bounds) = NativeCaptureBridge.CaptureWindow(target, token);
            return new(image, bounds, request.Mode, DateTimeOffset.UtcNow);
        }

        var desktopBounds = request.Mode switch
        {
            CaptureMode.CurrentMonitor or CaptureMode.SilentFullscreen => NativeCaptureBridge.GetMonitorBounds(request.Cursor),
            CaptureMode.Region or CaptureMode.Delayed or CaptureMode.Scrolling => request.Region!.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(request))
        };
        var frame = NativeCaptureBridge.Capture(desktopBounds, backend, token);
        return new(frame, desktopBounds, request.Mode, DateTimeOffset.UtcNow);
    }

    private CaptureResult SelectRegion(CaptureMode mode, CancellationToken token)
    {
        var desktop = NativeCaptureBridge.GetDesktopBounds();
        var frame = NativeCaptureBridge.Capture(desktop, backend, token);
        var capturedAt = DateTimeOffset.UtcNow;
        var selection = NativeCaptureBridge.Select(selectorOptions & ~SelectorOptions.ColorPicker, desktop, frame, token);
        if (selection is not SelectedRegion selected)
            throw new InvalidDataException("The screenshot selector did not return a region.");

        var region = selected.Bounds;
        long x = (long)region.X - desktop.X, y = (long)region.Y - desktop.Y;
        if (x < 0 || y < 0 || region.Width <= 0 || region.Height <= 0 ||
            x + region.Width > frame.Width || y + region.Height > frame.Height)
            throw new InvalidDataException("The selected region is outside the frozen frame.");

        if (region == desktop) return new(frame, desktop, mode, capturedAt);
        int stride = checked(region.Width * 4);
        var pixels = new byte[checked(stride * region.Height)];
        for (int row = 0; row < region.Height; row++)
        {
            token.ThrowIfCancellationRequested();
            int offset = checked((int)((y + row) * frame.Stride + x * 4));
            frame.Pixels.AsSpan(offset, stride).CopyTo(pixels.AsSpan(row * stride, stride));
        }
        uint dpi = NativeCaptureBridge.GetMonitorDpi(new(region.X, region.Y));
        return new(new BgraImage(pixels, region.Width, region.Height, stride, dpi, dpi), region, mode, capturedAt);
    }
}
