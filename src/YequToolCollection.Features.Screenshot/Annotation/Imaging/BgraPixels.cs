using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Annotation.Imaging;

internal static class BgraPixels
{
    public static BgraImage Copy(BgraImage image) =>
        new((byte[])image.Pixels.Clone(), image.Width, image.Height, image.Stride, image.DpiX, image.DpiY);

    public static PixelRect Clip(PixelRect bounds, BgraImage image)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0) return default;
        return ClipEdges(bounds.X, bounds.Y, (long)bounds.X + bounds.Width, (long)bounds.Y + bounds.Height, image);
    }

    public static PixelRect ClipEdges(double left, double top, double right, double bottom, BgraImage image)
    {
        int x = (int)Math.Clamp(Math.Floor(left), 0, image.Width);
        int y = (int)Math.Clamp(Math.Floor(top), 0, image.Height);
        int x2 = (int)Math.Clamp(Math.Ceiling(right), x, image.Width);
        int y2 = (int)Math.Clamp(Math.Ceiling(bottom), y, image.Height);
        return new(x, y, x2 - x, y2 - y);
    }

    public static void Fill(BgraImage target, PixelRect rect, PixelColor color, CancellationToken token)
    {
        for (int y = rect.Y; y < rect.Y + rect.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = rect.X; x < rect.X + rect.Width; x++)
                Blend(target.Pixels, y * target.Stride + x * 4, color, 255);
        }
    }

    public static void Blend(byte[] pixels, int index, PixelColor color, int coverage)
    {
        int alpha = (color.A * coverage + 127) / 255;
        if (alpha == 0) return;
        if (alpha == 255)
        {
            pixels[index] = color.B;
            pixels[index + 1] = color.G;
            pixels[index + 2] = color.R;
            pixels[index + 3] = 255;
            return;
        }

        int source = alpha * 255, destination = pixels[index + 3] * (255 - alpha);
        int weight = source + destination;
        pixels[index] = (byte)((color.B * source + pixels[index] * destination + weight / 2) / weight);
        pixels[index + 1] = (byte)((color.G * source + pixels[index + 1] * destination + weight / 2) / weight);
        pixels[index + 2] = (byte)((color.R * source + pixels[index + 2] * destination + weight / 2) / weight);
        pixels[index + 3] = (byte)((weight + 127) / 255);
    }
}
