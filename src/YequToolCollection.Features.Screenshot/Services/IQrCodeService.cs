using System.Windows;
using System.Windows.Media.Imaging;

namespace YequToolCollection.Features.Screenshot.Services;

public sealed record QrCodeResult(string Text, Int32Rect Bounds);

public interface IQrCodeService
{
    Task<IReadOnlyList<QrCodeResult>> DecodeAsync(BitmapSource image, CancellationToken cancellationToken);
}
