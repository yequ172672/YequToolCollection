using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Screenshot.Tests;

internal static class TestImages
{
    public static BgraImage Make(int width, int height, Func<int, int, PixelColor> color, int padding = 0)
    {
        int stride = width * 4 + padding;
        var pixels = Enumerable.Repeat((byte)123, stride * height).ToArray();
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var value = color(x, y);
                int i = y * stride + x * 4;
                pixels[i] = value.B;
                pixels[i + 1] = value.G;
                pixels[i + 2] = value.R;
                pixels[i + 3] = value.A;
            }
        return new(pixels, width, height, stride, 120, 144);
    }

    public static BgraImage Solid(int width, int height, PixelColor color, int padding = 0) =>
        Make(width, height, (_, _) => color, padding);

    public static PixelColor At(BgraImage image, int x, int y)
    {
        int i = y * image.Stride + x * 4;
        return new(image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]);
    }

    public static PixelColor Gray(byte v) => new(v, v, v);
}
