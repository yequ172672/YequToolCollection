using System.Windows.Media.Imaging;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IOcrService
{
    Task<OcrResult> RecognizeAsync(BitmapSource image, string? language, CancellationToken cancellationToken);
}
