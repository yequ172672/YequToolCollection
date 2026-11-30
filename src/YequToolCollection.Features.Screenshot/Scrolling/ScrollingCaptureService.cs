using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Scrolling;

// The host supplies frames until the user finishes. Ending the stream commits the capture.
public delegate IAsyncEnumerable<BgraImage> ScrollingFrameSource(PixelRect viewport, CancellationToken token);

public sealed class ScrollingCaptureService(ScrollingFrameSource frames) : IScrollingCaptureService
{
    public async Task<CaptureResult> CaptureAsync(PixelRect desktopViewport, ScrollAxis axis,
        CancellationToken cancellationToken)
    {
        if (desktopViewport.Width <= 0 || desktopViewport.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(desktopViewport));

        var stitcher = new ScrollingStitcher(axis);
        cancellationToken.ThrowIfCancellationRequested();
        await foreach (var frame in frames(desktopViewport, cancellationToken)
            .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            if (frame.Width != desktopViewport.Width || frame.Height != desktopViewport.Height)
                throw new InvalidDataException("The capture frame size differs from the selected viewport.");
            stitcher.AddFrame(frame, cancellationToken);
        }

        return new(stitcher.GetImage(cancellationToken), desktopViewport, CaptureMode.Scrolling,
            DateTimeOffset.UtcNow);
    }
}
