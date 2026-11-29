using System.Windows.Media.Imaging;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IImageTranslationService
{
    Task<TranslationResult> TranslateAsync(BitmapSource image, OcrResult recognition,
        ScreenshotSettings settings, CancellationToken cancellationToken);
}
