using System.Numerics;
using YequToolCollection.Features.Screenshot.Annotation.Imaging;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Annotation;

internal static class ImageTransforms
{
    public static BgraImage Crop(BgraImage source, PixelRect requested, CancellationToken token)
    {
        var bounds = BgraPixels.Clip(requested, source);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(requested), "Crop does not intersect the image.");

        int stride = checked(bounds.Width * 4);
        var pixels = new byte[checked(stride * bounds.Height)];
        for (int y = 0; y < bounds.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            source.Pixels.AsSpan((bounds.Y + y) * source.Stride + bounds.X * 4, stride)
                .CopyTo(pixels.AsSpan(y * stride));
        }
        return new(pixels, bounds.Width, bounds.Height, stride, source.DpiX, source.DpiY);
    }

    public static BgraImage Resize(BgraImage source, int width, int height, CancellationToken token)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (width == source.Width && height == source.Height) return BgraPixels.Copy(source);

        int stride = checked(width * 4);
        var pixels = new byte[checked(stride * height)];
        var columns = new (int Left, int Right, float Fraction)[width];
        for (int x = 0; x < width; x++)
            columns[x] = SamplePosition(x, width, source.Width);

        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            var (top, bottom, fractionY) = SamplePosition(y, height, source.Height);
            for (int x = 0; x < width; x++)
            {
                var (left, right, fractionX) = columns[x];
                var upper = Vector4.Lerp(Read(source, left, top), Read(source, right, top), fractionX);
                var lower = Vector4.Lerp(Read(source, left, bottom), Read(source, right, bottom), fractionX);
                Write(pixels, y * stride + x * 4, Vector4.Lerp(upper, lower, fractionY));
            }
        }
        return new(pixels, width, height, stride, source.DpiX, source.DpiY);
    }

    private static (int First, int Second, float Fraction) SamplePosition(int i, int target, int source)
    {
        double position = Math.Clamp((i + 0.5) * source / target - 0.5, 0, source - 1);
        int first = (int)position;
        return (first, Math.Min(first + 1, source - 1), (float)(position - first));
    }

    public static void Pixelate(BgraImage source, BgraImage target, PixelRect bounds, int blockSize,
        CancellationToken token)
    {
        for (int y = bounds.Y; y < bounds.Y + bounds.Height;)
        {
            int height = Math.Min(blockSize, bounds.Y + bounds.Height - y);
            for (int x = bounds.X; x < bounds.X + bounds.Width;)
            {
                int width = Math.Min(blockSize, bounds.X + bounds.Width - x);
                var value = Vector4.Zero;
                for (int row = y; row < y + height; row++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int col = x; col < x + width; col++)
                        value += Read(source, col, row);
                }
                value /= width * height;
                for (int row = y; row < y + height; row++)
                {
                    token.ThrowIfCancellationRequested();
                    for (int col = x; col < x + width; col++)
                        Write(target.Pixels, row * target.Stride + col * 4, value);
                }
                x += width;
            }
            y += height;
        }
    }

    public static void Blur(BgraImage source, BgraImage target, PixelRect area, int radius,
        BlurKind kind, CancellationToken token)
    {
        if (area.Width == 0 || area.Height == 0) return;
        int width = area.Width, height = area.Height;
        // Process bounded-width tiles so the work buffer stays small on long screenshots.
        // Horizontal samples always come from the source area across tile boundaries.
        const int maxTileColumns = 128;
        float[] kernel = kind == BlurKind.Gaussian ? GaussianKernel(radius) : [];
        for (int from = 0; from < width;)
        {
            int columns = Math.Min(maxTileColumns, width - from);
            var temporary = new Vector4[checked(columns * height)];
            for (int y = 0; y < height; y++)
            {
                token.ThrowIfCancellationRequested();
                if (kind == BlurKind.Box)
                {
                    var sum = Vector4.Zero;
                    for (int k = -radius; k <= radius; k++)
                        sum += Read(source, area.X + Math.Clamp(from + k, 0, width - 1), area.Y + y);
                    for (int x = 0; x < columns; x++)
                    {
                        temporary[y * columns + x] = sum / (radius * 2 + 1);
                        sum -= Read(source, area.X + Math.Clamp(from + x - radius, 0, width - 1), area.Y + y);
                        sum += Read(source, area.X + Math.Clamp(from + x + radius + 1, 0, width - 1), area.Y + y);
                    }
                }
                else
                {
                    for (int x = 0; x < columns; x++)
                    {
                        var sum = Vector4.Zero;
                        for (int k = -radius; k <= radius; k++)
                            sum += Read(source, area.X + Math.Clamp(from + x + k, 0, width - 1), area.Y + y)
                                * kernel[k + radius];
                        temporary[y * columns + x] = sum;
                    }
                }
            }

            for (int x = 0; x < columns; x++)
            {
                token.ThrowIfCancellationRequested();
                var sum = Vector4.Zero;
                if (kind == BlurKind.Box)
                    for (int k = -radius; k <= radius; k++)
                        sum += temporary[Math.Clamp(k, 0, height - 1) * columns + x];

                for (int y = 0; y < height; y++)
                {
                    if ((y & 63) == 0) token.ThrowIfCancellationRequested();
                    int targetIndex = (area.Y + y) * target.Stride + (area.X + from + x) * 4;
                    if (kind == BlurKind.Box)
                    {
                        Write(target.Pixels, targetIndex, sum / (radius * 2 + 1));
                        sum -= temporary[Math.Clamp(y - radius, 0, height - 1) * columns + x];
                        sum += temporary[Math.Clamp(y + radius + 1, 0, height - 1) * columns + x];
                    }
                    else
                    {
                        sum = Vector4.Zero;
                        for (int k = -radius; k <= radius; k++)
                            sum += temporary[Math.Clamp(y + k, 0, height - 1) * columns + x] * kernel[k + radius];
                        Write(target.Pixels, targetIndex, sum);
                    }
                }
            }
            from += columns;
        }
    }

    private static float[] GaussianKernel(int radius)
    {
        var weights = new float[radius * 2 + 1];
        double sigma = Math.Max(0.5, radius / 2.5);
        for (int k = -radius; k <= radius; k++)
            weights[k + radius] = (float)Math.Exp(-k * k / (2 * sigma * sigma));
        float sum = weights.Sum();
        for (int i = 0; i < weights.Length; i++) weights[i] /= sum;
        return weights;
    }

    // Filtering uses premultiplied channels so transparent colors do not bleed into opaque pixels.
    private static Vector4 Read(BgraImage image, int x, int y)
    {
        int i = y * image.Stride + x * 4;
        float alpha = image.Pixels[i + 3];
        return new Vector4(image.Pixels[i] * alpha, image.Pixels[i + 1] * alpha,
            image.Pixels[i + 2] * alpha, alpha);
    }

    private static void Write(byte[] pixels, int i, Vector4 value)
    {
        byte alpha = ToByte(value.W);
        float inverse = alpha == 0 ? 0 : 1 / value.W;
        pixels[i] = ToByte(value.X * inverse);
        pixels[i + 1] = ToByte(value.Y * inverse);
        pixels[i + 2] = ToByte(value.Z * inverse);
        pixels[i + 3] = alpha;
    }

    private static byte ToByte(float value) => (byte)Math.Clamp(MathF.Round(value), 0, 255);
}
