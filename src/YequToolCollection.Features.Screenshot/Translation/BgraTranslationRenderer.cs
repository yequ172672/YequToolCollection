using YequToolCollection.Features.Screenshot.Annotation.Imaging;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Translation;

public static class BgraTranslationRenderer
{
    public static BgraImage Render(BgraImage original, IReadOnlyList<TranslationBlock> blocks,
        CancellationToken cancellationToken = default) =>
        Render(original, blocks, null, cancellationToken);

    internal static BgraImage Render(BgraImage original, IReadOnlyList<TranslationBlock> blocks,
        IReadOnlyList<OcrParagraph>? paragraphs, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(original);
        ArgumentNullException.ThrowIfNull(blocks);
        token.ThrowIfCancellationRequested();
        var image = BgraPixels.Copy(original);
        for (int i = 0; i < blocks.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var block = blocks[i];
            if (string.IsNullOrWhiteSpace(block.TranslatedText) || block.TranslatedText == block.OriginalText) continue;
            var box = BgraPixels.Clip(block.Bounds, image);
            if (box.Width == 0 || box.Height == 0) continue;

            PixelColor background = SampleBackground(original, box);
            BgraPixels.Fill(image, box, background, token);
            PixelColor ink = RelativeLuminance(background) >= 0.179
                ? new(0, 0, 0) : new(255, 255, 255);
            int padding = Math.Min(2, Math.Min(box.Width / 8, box.Height / 8));
            var textBounds = new PixelRect(box.X + padding, box.Y + padding,
                box.Width - 2 * padding, box.Height - 2 * padding);
            int lineHeight = paragraphs?[i].TypicalLineHeight ?? Math.Min(box.Height, 23);
            float fontSize = Math.Clamp(lineHeight * 0.84f, 7, 96);
            BgraText.Draw(image, textBounds, block.TranslatedText, ink, fontSize, fit: true, token);
        }
        return image;
    }

    private static PixelColor SampleBackground(BgraImage image, PixelRect box)
    {
        // Vote in quantized color bins to ignore isolated letters, borders and icons.
        var bins = new Dictionary<int, (int Count, int B, int G, int R)>(64);
        int width = box.Width, height = box.Height;
        int right = box.X + width, bottom = box.Y + height;
        int ring = Math.Clamp(Math.Min(width, height) / 6, 2, 8);
        for (int d = 1; d <= ring; d++)
        {
            for (int i = 0; i < Math.Min(width, 64); i++)
            {
                int x = box.X + (int)((long)i * width / Math.Min(width, 64));
                Vote(bins, image, x, box.Y - d, 2);
                Vote(bins, image, x, bottom - 1 + d, 2);
            }
            for (int i = 0; i < Math.Min(height, 32); i++)
            {
                int y = box.Y + (int)((long)i * height / Math.Min(height, 32));
                Vote(bins, image, box.X - d, y, 2);
                Vote(bins, image, right - 1 + d, y, 2);
            }
        }

        // The box interior also contributes. It usually contains mostly background,
        // and recovers the right color when a nearby UI panel has a different fill.
        int rows = Math.Min(height, 24), columns = Math.Min(width, 36);
        for (int y = 0; y < rows; y++)
            for (int x = 0; x < columns; x++)
                Vote(bins, image, box.X + (int)((long)x * width / columns),
                    box.Y + (int)((long)y * height / rows), 1);

        var best = bins.Values.MaxBy(bin => bin.Count);
        return new((byte)(best.B / best.Count), (byte)(best.G / best.Count), (byte)(best.R / best.Count));
    }

    private static void Vote(Dictionary<int, (int Count, int B, int G, int R)> bins,
        BgraImage image, int x, int y, int weight)
    {
        if ((uint)x >= image.Width || (uint)y >= image.Height) return;
        int index = y * image.Stride + x * 4;
        int alpha = image.Pixels[index + 3];
        int b = (image.Pixels[index] * alpha + 255 * (255 - alpha) + 127) / 255;
        int g = (image.Pixels[index + 1] * alpha + 255 * (255 - alpha) + 127) / 255;
        int r = (image.Pixels[index + 2] * alpha + 255 * (255 - alpha) + 127) / 255;
        int key = (b >> 4) | ((g >> 4) << 4) | ((r >> 4) << 8);
        var bin = bins.GetValueOrDefault(key);
        bins[key] = (bin.Count + weight, bin.B + b * weight, bin.G + g * weight, bin.R + r * weight);
    }

    private static double RelativeLuminance(PixelColor color)
    {
        static double Linearize(byte value)
        {
            double s = value / 255.0;
            return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linearize(color.R) + 0.7152 * Linearize(color.G) + 0.0722 * Linearize(color.B);
    }
}
