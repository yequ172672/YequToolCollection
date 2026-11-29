using System.Windows;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public sealed record SnapTarget(Int32Rect DesktopBounds, nint Window, bool IsUiElement);

public interface IWindowSnapService
{
    SnapTarget? HitTest(ScreenPixel cursor, bool includeUiElements, nint excludedOverlay);
}
