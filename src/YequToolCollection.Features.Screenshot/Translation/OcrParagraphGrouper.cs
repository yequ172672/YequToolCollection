using System.Globalization;
using System.Text;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Translation;

public sealed record OcrParagraph(PixelRect Bounds, string Text, int TypicalLineHeight);

public static class OcrParagraphGrouper
{
    public static IReadOnlyList<OcrParagraph> Group(OcrResult recognition)
    {
        ArgumentNullException.ThrowIfNull(recognition);
        bool rtl = IsRightToLeft(recognition.Language);
        var lines = recognition.Lines.Where(line => line.Bounds.Width > 0 && line.Bounds.Height > 0
            && !string.IsNullOrWhiteSpace(line.Text))
            .OrderBy(line => line.Bounds.Y).ThenBy(line => rtl ? -Right(line.Bounds) : line.Bounds.X);
        var paragraphs = new List<Paragraph>();
        var active = new List<Paragraph>();
        foreach (var line in lines)
        {
            active.RemoveAll(group => line.Bounds.Y - Bottom(group.Last.Bounds) > group.Last.Bounds.Height * 1.2);
            Paragraph? best = null;
            double bestScore = double.NegativeInfinity;
            foreach (var group in active)
            {
                double score = Compatibility(group.Last.Bounds, line.Bounds, rtl);
                if (score > bestScore)
                {
                    best = group;
                    bestScore = score;
                }
            }

            if (best is null)
            {
                best = new Paragraph();
                active.Add(best);
                paragraphs.Add(best);
            }
            best.Lines.Add(line);
        }

        var result = paragraphs.Select(group => group.Build()).ToArray();
        var ordered = new List<OcrParagraph>(result.Length);
        ReadInOrder(result, rtl, ordered);
        return ordered.AsReadOnly();
    }

    private static double Compatibility(PixelRect a, PixelRect b, bool rtl)
    {
        int smallerHeight = Math.Min(a.Height, b.Height), height = Math.Max(a.Height, b.Height);
        long gap = b.Y - Bottom(a);
        long overlap = Math.Min(Right(a), Right(b)) - Math.Max(a.X, b.X);
        long indent = rtl ? Math.Abs(Right(a) - Right(b)) : Math.Abs((long)a.X - b.X);

        if (height > smallerHeight * 1.6 || gap < -smallerHeight * 0.3 || gap > height * 0.85
            || overlap < Math.Min(a.Width, b.Width) * 0.45 || indent > height * 2.2)
            return double.NegativeInfinity;

        return (double)overlap / Math.Min(a.Width, b.Width) - (Math.Abs(gap) + indent * 0.5) / height;
    }

    private static long Right(PixelRect box) => (long)box.X + box.Width;
    private static long Bottom(PixelRect box) => (long)box.Y + box.Height;

    private static bool IsRightToLeft(string language)
    {
        try { return CultureInfo.GetCultureInfo(language).TextInfo.IsRightToLeft; }
        catch (CultureNotFoundException) { return false; }
    }

    private static void ReadInOrder(OcrParagraph[] blocks, bool rtl, List<OcrParagraph> result)
    {
        // A gutter running across the current group separates columns. Full-width
        // headers and footers can first be isolated by a horizontal whitespace band.
        var pending = new Stack<OcrParagraph[]>();
        pending.Push(blocks);
        while (pending.TryPop(out var current))
        {
            if (current.Length <= 1)
            {
                result.AddRange(current);
                continue;
            }

            int minimum = Math.Max(3, current.Min(block => block.TypicalLineHeight) / 2);
            var columns = current.OrderBy(block => block.Bounds.X).ToArray();
            int vertical = FindGutter(columns, minimum, true);
            if (vertical > 0)
            {
                var left = columns[..vertical];
                var right = columns[vertical..];
                pending.Push(rtl ? left : right);
                pending.Push(rtl ? right : left);
                continue;
            }

            var rows = current.OrderBy(block => block.Bounds.Y)
                .ThenBy(block => rtl ? -Right(block.Bounds) : block.Bounds.X).ToArray();
            int horizontal = FindGutter(rows, minimum, false);
            if (horizontal > 0)
            {
                pending.Push(rows[horizontal..]);
                pending.Push(rows[..horizontal]);
            }
            else result.AddRange(rows);
        }
    }

    private static int FindGutter(OcrParagraph[] sorted, int minimum, bool vertical)
    {
        long end = long.MinValue, best = minimum - 1;
        int cut = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            var box = sorted[i].Bounds;
            long start = vertical ? box.X : box.Y;
            if (i > 0 && start - end > best)
            {
                cut = i;
                best = start - end;
            }
            end = Math.Max(end, vertical ? Right(box) : Bottom(box));
        }
        return cut;
    }

    private sealed class Paragraph
    {
        public List<OcrLine> Lines { get; } = new();
        public OcrLine Last => Lines[^1];

        public OcrParagraph Build()
        {
            int left = Lines.Min(line => line.Bounds.X), top = Lines.Min(line => line.Bounds.Y);
            var bounds = new PixelRect(left, top, checked((int)(Lines.Max(line => Right(line.Bounds)) - left)),
                checked((int)(Lines.Max(line => Bottom(line.Bounds)) - top)));
            var heights = Lines.Select(line => line.Bounds.Height).Order().ToArray();
            var text = new StringBuilder();
            foreach (var line in Lines)
            {
                string next = line.Text.Trim();
                if (text.Length > 0 && !IsUnspaced(text[^1], next[0]) && text[^1] != '\u00AD')
                    text.Append(' ');
                else if (text.Length > 0 && text[^1] == '\u00AD')
                    text.Length--;
                text.Append(next);
            }
            return new(bounds, text.ToString(), heights[heights.Length / 2]);
        }

        private static bool IsUnspaced(char previous, char next) => IsCjk(previous) || IsCjk(next);
        private static bool IsCjk(char value) => value is >= '\u2E80' and <= '\u9FFF' or >= '\uF900' and <= '\uFAFF';
    }
}
