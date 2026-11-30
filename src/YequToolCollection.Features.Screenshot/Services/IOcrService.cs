using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IOcrService
{
    Task<OcrResult> RecognizeAsync(BgraImage image, string? language, CancellationToken cancellationToken);
}
