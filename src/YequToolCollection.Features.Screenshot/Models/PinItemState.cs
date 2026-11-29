using System.Windows;

namespace YequToolCollection.Features.Screenshot.Models;

// ImagePath is relative to the screenshot profile. Bounds are physical desktop pixels.
public sealed record PinItemState(Guid Id, string ImagePath, Int32Rect Bounds,
    double Zoom, double Opacity, bool Locked, bool ClickThrough, bool ShowShadow);
