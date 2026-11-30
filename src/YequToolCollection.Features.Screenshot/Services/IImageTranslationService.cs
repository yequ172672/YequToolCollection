using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IImageTranslationService
{
    Task<TranslationResult> TranslateAsync(BgraImage image, OcrResult recognition,
        ScreenshotSettings settings, CancellationToken cancellationToken);
}
