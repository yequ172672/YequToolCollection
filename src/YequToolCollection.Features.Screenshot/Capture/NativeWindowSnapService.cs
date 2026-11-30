using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Capture;

public sealed class NativeWindowSnapService : IWindowSnapService
{
    // The interactive selector performs the same native hit test in its message loop.
    public static SelectorOptions SelectorSnapOptions(bool includeUiElements) =>
        includeUiElements ? SelectorOptions.WindowSnap | SelectorOptions.ElementSnap : SelectorOptions.WindowSnap;

    public SnapTarget? HitTest(PixelPoint cursor, bool includeUiElements, nint excludedOverlay) =>
        NativeCaptureBridge.HitTest(cursor, includeUiElements, excludedOverlay);
}
