using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public sealed record SnapTarget(PixelRect DesktopBounds, nint Window, bool IsUiElement);

public interface IWindowSnapService
{
    SnapTarget? HitTest(PixelPoint cursor, bool includeUiElements, nint excludedOverlay);
}
