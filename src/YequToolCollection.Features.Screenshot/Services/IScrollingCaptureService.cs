using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IScrollingCaptureService
{
    // Capture the selected viewport until the user finishes. Cancellation discards the session.
    Task<CaptureResult> CaptureAsync(PixelRect desktopViewport, ScrollAxis axis,
        CancellationToken cancellationToken);
}
