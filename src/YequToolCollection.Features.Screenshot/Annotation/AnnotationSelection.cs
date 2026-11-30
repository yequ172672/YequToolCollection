using YequToolCollection.Features.Screenshot.Annotation.Imaging;
using YequToolCollection.Features.Screenshot.Models;
using Mark = YequToolCollection.Features.Screenshot.Models.Annotation;

namespace YequToolCollection.Features.Screenshot.Annotation;

public sealed record AnnotationSelection(int Index, PixelRect Bounds, double ScaleX, double ScaleY)
{
    internal static AnnotationSelection? HitTest(IReadOnlyList<ImageEdit> edits, int width, int height, PixelPoint point)
    {
        // Track the coordinate system each mark was drawn in. A later crop shifts
        // its origin and a later resize scales both the hit area and drag distance.
        var layers = new List<(int Index, Mark Mark, PixelRect Box, double X, double Y, double Sx, double Sy)>();
        double x = 0, y = 0, sx = 1, sy = 1;
        for (int i = 0; i < edits.Count; i++)
        {
            switch (edits[i])
            {
                case Mark mark:
                    layers.Add((i, mark, MarkBounds(mark, width, height), x, y, sx, sy));
                    break;
                case CropEdit(var crop):
                    int left = Math.Max(0, crop.X), top = Math.Max(0, crop.Y);
                    x += left / sx;
                    y += top / sy;
                    width = (int)Math.Min(width, (long)crop.X + crop.Width) - left;
                    height = (int)Math.Min(height, (long)crop.Y + crop.Height) - top;
                    break;
                case ResizeEdit resize:
                    sx *= (double)resize.Width / width;
                    sy *= (double)resize.Height / height;
                    width = resize.Width;
                    height = resize.Height;
                    break;
            }
        }

        foreach (var layer in Enumerable.Reverse(layers))
        {
            double scaleX = sx / layer.Sx, scaleY = sy / layer.Sy;
            double offsetX = (layer.X - x) * sx, offsetY = (layer.Y - y) * sy;
            var b = layer.Box;
            double px = (point.X - offsetX) / scaleX, py = (point.Y - offsetY) / scaleY;
            if (px < b.X - 2 || py < b.Y - 2 || px > b.X + b.Width + 2 || py > b.Y + b.Height + 2)
                continue;
            if (layer.Mark.Tool is AnnotationTool.Line or AnnotationTool.Pen or AnnotationTool.Highlighter &&
                !OnStroke(layer.Mark, px, py)) continue;
            return new(layer.Index, new((int)Math.Floor(b.X * scaleX + offsetX),
                (int)Math.Floor(b.Y * scaleY + offsetY), (int)Math.Ceiling(b.Width * scaleX),
                (int)Math.Ceiling(b.Height * scaleY)), scaleX, scaleY);
        }
        return null;
    }

    private static bool OnStroke(Mark mark, double x, double y)
    {
        var prev = mark.Points[0];
        double radius = mark.Thickness / 2 + 3;
        foreach (var p in mark.Points)
        {
            double dx = p.X - prev.X, dy = p.Y - prev.Y, square = dx * dx + dy * dy;
            double t = square == 0 ? 0 : Math.Clamp(((x - prev.X) * dx + (y - prev.Y) * dy) / square, 0, 1);
            double ex = x - prev.X - t * dx, ey = y - prev.Y - t * dy;
            if (ex * ex + ey * ey <= radius * radius) return true;
            prev = p;
        }
        return false;
    }

    private static PixelRect MarkBounds(Mark mark, int width, int height)
    {
        int left = mark.Points.Min(p => p.X), right = mark.Points.Max(p => p.X);
        int top = mark.Points.Min(p => p.Y), bottom = mark.Points.Max(p => p.Y);
        int pad = (int)Math.Ceiling(mark.Thickness / 2);
        if (mark.Tool == AnnotationTool.StepNumber)
        {
            left = right = mark.Points[0].X;
            top = bottom = mark.Points[0].Y;
            pad = Math.Max(8, pad);
        }
        if (mark.Tool == AnnotationTool.Text)
        {
            if (mark.Points.Count == 1) { right = width; bottom = height; }
            left = Math.Max(0, left);
            top = Math.Max(0, top);
            return BgraText.Draw(null, new(left, top, Math.Min(width, right) - left, Math.Min(height, bottom) - top),
                mark.Text ?? "", mark.Color, (float)mark.Thickness, false, default);
        }
        if (mark.Tool is AnnotationTool.Mosaic or AnnotationTool.Blur) pad = 0;
        return new(left - pad, top - pad, right - left + 2 * pad, bottom - top + 2 * pad);
    }
}
