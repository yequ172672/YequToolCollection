using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IScreenCaptureService
{
    Task<CaptureResult> CaptureAsync(CaptureRequest request, CancellationToken cancellationToken);
}
