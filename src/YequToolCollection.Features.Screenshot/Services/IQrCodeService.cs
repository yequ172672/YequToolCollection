using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public sealed record QrCodeResult(string Text, PixelRect Bounds);

public interface IQrCodeService
{
    Task<IReadOnlyList<QrCodeResult>> DecodeAsync(BgraImage image, CancellationToken cancellationToken);
}
