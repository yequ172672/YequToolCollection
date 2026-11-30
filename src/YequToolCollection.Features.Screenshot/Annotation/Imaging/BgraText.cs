using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using SkiaSharp;
using SkiaSharp.HarfBuzz;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Annotation.Imaging;

internal static class BgraText
{
    // A null destination measures the very same wrapped and shaped layout used for drawing.
    public static PixelRect Draw(BgraImage? image, PixelRect bounds, string text, PixelColor color, float size,
        bool fit, CancellationToken token, bool center = false)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0 || string.IsNullOrWhiteSpace(text) || color.A == 0) return default;
        using var layout = new TextLayout(text);
        var paragraphs = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')
            .Split('\n').Select(value => (Value: value, Starts: StringInfo.ParseCombiningCharacters(value))).ToArray();
        IReadOnlyList<string> lines;
        float lineHeight;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            lineHeight = MathF.Ceiling(size * 1.23f);
            int maxLines = Math.Max(1, (int)(bounds.Height / lineHeight));
            lines = Wrap(paragraphs, bounds.Width, maxLines, size, layout, token, out bool overflow);
            if (!fit || size <= 7 || (!overflow && lineHeight <= bounds.Height)) break;
            size = Math.Max(7, size - Math.Max(1, MathF.Floor(size / 8)));
        }

        int height = Math.Min(bounds.Height, (int)(lines.Count * lineHeight));
        var lineWidths = lines.Select(line => layout.Measure(line, size)).ToArray();
        int width = Math.Min(bounds.Width, Math.Max(1, (int)MathF.Ceiling(lineWidths.Max() + 3)));
        int originX = bounds.X + (center ? (bounds.Width - width) / 2 : layout.RightToLeft ? bounds.Width - width : 0);
        int originY = bounds.Y + (center ? (bounds.Height - height) / 2 : 0);
        var ink = new PixelRect(originX, originY, width, height);
        if (image is null) return ink;
        using var mask = new SKBitmap(new SKImageInfo(width, height, SKColorType.Alpha8, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(mask))
        using (var paint = new SKPaint { Color = SKColors.White, IsAntialias = true })
        {
            canvas.Clear(SKColors.Transparent);
            for (int i = 0; i < lines.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                float slack = Math.Max(0, width - lineWidths[i] - 1);
                float x = center ? slack / 2 : layout.RightToLeft ? slack : 0;
                layout.Draw(canvas, lines[i], size, x, size + i * lineHeight, paint);
            }
            canvas.Flush();
        }

        var row = new byte[width];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            Marshal.Copy(mask.GetPixels() + y * mask.RowBytes, row, 0, width);
            int offset = (originY + y) * image.Stride + originX * 4;
            for (int x = 0; x < width; x++)
                BgraPixels.Blend(image.Pixels, offset + x * 4, color, row[x]);
        }
        return ink;
    }

    private static IReadOnlyList<string> Wrap((string Value, int[] Starts)[] paragraphs, int width, int maxLines,
        float size, TextLayout layout, CancellationToken token, out bool overflow)
    {
        var lines = new List<string>();
        overflow = false;
        foreach (var (text, starts) in paragraphs)
        {
            int start = 0;
            do
            {
                token.ThrowIfCancellationRequested();
                if (lines.Count == maxLines)
                {
                    overflow = true;
                    lines[^1] = Ellipsize(lines[^1], width, size, layout);
                    return lines;
                }

                while (start < starts.Length && char.IsWhiteSpace(text[starts[start]])) start++;
                int end = FittingPrefix(text, starts, start, width, size, layout);
                if (end < starts.Length && !char.IsWhiteSpace(text[starts[end]]))
                {
                    // Prefer the last word boundary. Wide tokens still break on grapheme boundaries.
                    for (int boundary = end; boundary > start; boundary--)
                    {
                        if (char.IsWhiteSpace(text[starts[boundary - 1]])
                            || AllowsBreakAfter(Rune.GetRuneAt(text, starts[boundary - 1]).Value))
                        {
                            end = boundary;
                            break;
                        }
                    }
                }

                if (end == start && start < starts.Length)
                {
                    end++;
                    overflow = true;
                }
                lines.Add(Slice(text, starts, start, end).TrimEnd());
                start = end;
            }
            while (start < starts.Length);
        }
        return lines;
    }

    private static string Slice(string text, int[] starts, int start, int end) => start == end
        ? "" : text[starts[start]..(end == starts.Length ? text.Length : starts[end])];

    private static int FittingPrefix(string text, int[] starts, int start, int width, float size, TextLayout layout)
    {
        if (start == starts.Length) return start;
        int low = start;
        int high = start + Math.Min(16, starts.Length - start);
        bool Fits(int end) => layout.Measure(Slice(text, starts, start, end).TrimEnd(), size) <= width;
        while (Fits(high))
        {
            low = high;
            if (high == starts.Length) return high;
            high += Math.Min(high - start, starts.Length - high);
        }
        while (high - low > 1)
        {
            int mid = low + (high - low) / 2;
            if (Fits(mid)) low = mid;
            else high = mid;
        }
        return low;
    }

    private static string Ellipsize(string line, int width, float size, TextLayout layout)
    {
        foreach (int index in StringInfo.ParseCombiningCharacters(line).Append(line.Length).Reverse())
        {
            string shortened = line[..index].TrimEnd() + "…";
            if (layout.Measure(shortened, size) <= width) return shortened;
        }
        return "…";
    }

    private static bool AllowsBreakAfter(int codePoint) => codePoint is '-' or 0x2010
        or >= 0x2E80 and <= 0x9FFF or >= 0xAC00 and <= 0xD7AF
        or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x3FFFF;

    private sealed class TextLayout : IDisposable
    {
        private readonly SKTypeface primary = SKTypeface.FromFamilyName("Segoe UI");
        private readonly Dictionary<int, SKTypeface> fallback = new();
        private readonly Dictionary<SKTypeface, SKShaper> shapers = new();
        public bool RightToLeft { get; }

        public TextLayout(string text)
        {
            RightToLeft = text.EnumerateRunes().Where(rune => Rune.IsLetter(rune)).Take(1)
                .Any(rune => IsRtl(rune.Value));
        }

        private static bool IsRtl(int codePoint) =>
            codePoint is >= 0x0590 and <= 0x08FF or >= 0xFB1D and <= 0xFEFC or >= 0x1EE00 and <= 0x1EEFF;

        public float Measure(string line, float size) => Paint(null, line, size, 0, 0, null);

        public void Draw(SKCanvas canvas, string line, float size, float x, float baseline, SKPaint paint) =>
            Paint(canvas, line, size, x, baseline, paint);

        private float Paint(SKCanvas? canvas, string line, float size, float origin, float baseline, SKPaint? paint)
        {
            if (line.Length == 0) return 0;
            float x = 0;
            var runs = Runs(line);
            if (RightToLeft) runs.Reverse();
            foreach (var (face, value) in runs)
            {
                if (!shapers.TryGetValue(face, out var shaper))
                    shapers.Add(face, shaper = new(face));
                using var font = new SKFont(face, size) { Edging = SKFontEdging.Antialias };
                var shaped = shaper.Shape(value, font);
                if (canvas is not null && shaped.Codepoints.Length != 0)
                {
                    using var builder = new SKTextBlobBuilder();
                    var run = builder.AllocatePositionedRun(font, shaped.Codepoints.Length);
                    var glyphs = run.Glyphs;
                    for (int i = 0; i < glyphs.Length; i++) glyphs[i] = (ushort)shaped.Codepoints[i];
                    shaped.Points.AsSpan().CopyTo(run.Positions);
                    using var blob = builder.Build();
                    canvas.DrawText(blob, origin + x, baseline, paint!);
                }
                x += shaped.Width;
            }
            return x;
        }

        private List<(SKTypeface Face, string Text)> Runs(string line)
        {
            var runs = new List<(SKTypeface, string)>();
            var value = new StringBuilder();
            SKTypeface? previous = null;
            bool previousDirection = RightToLeft;
            var elements = StringInfo.GetTextElementEnumerator(line);
            while (elements.MoveNext())
            {
                string element = elements.GetTextElement();
                Rune first = Rune.GetRuneAt(element, 0);
                bool direction = Rune.IsLetterOrDigit(first) ? IsRtl(first.Value) : previousDirection;
                var face = string.IsNullOrWhiteSpace(element) ? previous ?? primary : FaceFor(first.Value);
                if (previous is not null && (face != previous || direction != previousDirection))
                {
                    runs.Add((previous, value.ToString()));
                    value.Clear();
                }
                value.Append(element);
                previous = face;
                previousDirection = direction;
            }
            if (previous is not null) runs.Add((previous, value.ToString()));
            return runs;
        }

        private SKTypeface FaceFor(int codePoint)
        {
            if (primary.ContainsGlyph(codePoint)) return primary;
            if (!fallback.TryGetValue(codePoint, out var face))
                fallback.Add(codePoint, face = SKFontManager.Default.MatchCharacter(codePoint) ?? primary);
            return face;
        }

        public void Dispose()
        {
            foreach (var shaper in shapers.Values) shaper.Dispose();
            foreach (var face in fallback.Values.Distinct())
                if (face != primary) face.Dispose();
            primary.Dispose();
        }
    }
}
