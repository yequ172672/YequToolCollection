namespace YequToolCollection.Features.Screenshot.Models;

// DesktopBounds describes the captured
// viewport. A stitched image may extend beyond that viewport in either axis.
public sealed record CaptureResult(BgraImage Image, PixelRect DesktopBounds,
    CaptureMode Mode, DateTimeOffset CapturedAt);
