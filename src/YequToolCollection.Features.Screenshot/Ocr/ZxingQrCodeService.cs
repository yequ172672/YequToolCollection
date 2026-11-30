using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;
using ZXing;

namespace YequToolCollection.Features.Screenshot.Ocr;

public sealed class ZxingQrCodeService : IQrCodeService
{
    public Task<IReadOnlyList<QrCodeResult>> DecodeAsync(BgraImage image, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Task.Run(() => Decode(image, cancellationToken), cancellationToken);
    }

    private static IReadOnlyList<QrCodeResult> Decode(BgraImage image, CancellationToken token)
    {
        int stride = image.Width * 4;
        byte[] pixels = image.Pixels;
        if (image.Stride != stride)
        {
            pixels = new byte[checked(stride * image.Height)];
            for (int y = 0; y < image.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                image.Pixels.AsSpan(y * image.Stride, stride).CopyTo(pixels.AsSpan(y * stride));
            }
        }

        var reader = new BarcodeReaderGeneric { AutoRotate = true };
        reader.Options.TryHarder = true;
        reader.Options.TryInverted = true;
        var source = new RGBLuminanceSource(pixels, image.Width, image.Height,
            RGBLuminanceSource.BitmapFormat.BGRA32);
        var results = reader.DecodeMultiple(source);
        token.ThrowIfCancellationRequested();
        if (results is null or { Length: 0 })
        {
            var single = reader.Decode(source);
            results = single is null ? [] : [single];
        }

        token.ThrowIfCancellationRequested();
        return results.Select(result => new QrCodeResult(result.Text, Bounds(result, image))).ToArray();
    }

    private static PixelRect Bounds(Result result, BgraImage image)
    {
        var points = result.ResultPoints?.OfType<ResultPoint>().ToList() ?? [];
        if (points.Count == 0) return default;

        if (result.BarcodeFormat == BarcodeFormat.QR_CODE && points.Count >= 3)
        {
            // ZXing reports finder centers in bottom-left, top-left, top-right order.
            var (bottom, origin, right) = (points[0], points[1], points[2]);
            points.Add(new(right.X + bottom.X - origin.X, right.Y + bottom.Y - origin.Y));
        }

        int x = Math.Clamp((int)Math.Floor(points.Min(point => point.X)), 0, image.Width - 1);
        int y = Math.Clamp((int)Math.Floor(points.Min(point => point.Y)), 0, image.Height - 1);
        int rightEdge = Math.Clamp((int)Math.Floor(points.Max(point => point.X)) + 1, x + 1, image.Width);
        int bottomEdge = Math.Clamp((int)Math.Floor(points.Max(point => point.Y)) + 1, y + 1, image.Height);
        return new(x, y, rightEdge - x, bottomEdge - y);
    }
}
