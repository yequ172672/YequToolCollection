using System.Windows;
using System.Windows.Media.Imaging;

namespace YequToolCollection.Features.Screenshot.Models;

// Image must be frozen before publication. DesktopBounds describes the captured
// viewport. A stitched image may extend beyond that viewport in either axis.
public sealed record CaptureResult(BitmapSource Image, Int32Rect DesktopBounds,
    CaptureMode Mode, DateTimeOffset CapturedAt);
