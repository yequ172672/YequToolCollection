using System.Globalization;
using YequToolCollection.Features.Screenshot.Annotation.Imaging;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Annotation;

public enum BlurKind { Box, Gaussian }

public sealed record BlurEdit(PixelRect Bounds, int Radius, BlurKind Kind) : ImageEdit;

public static class AnnotationRasterizer
{
    public static BgraImage Render(BgraImage source, Models.Annotation annotation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(annotation);
        ArgumentNullException.ThrowIfNull(annotation.Points);
        cancellationToken.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(annotation.Tool) || !double.IsFinite(annotation.Thickness)
            || annotation.Thickness <= 0 || annotation.Thickness > int.MaxValue)
            throw new ArgumentException("The annotation tool and thickness must be valid.", nameof(annotation));
        int count = annotation.Points.Count;
        if (count == 0 || (NeedsEndpoints(annotation.Tool) && count < 2))
            throw new ArgumentException("The annotation needs more points.", nameof(annotation));

        var image = BgraPixels.Copy(source);
        var first = new Point(annotation.Points[0].X, annotation.Points[0].Y);
        var last = new Point(annotation.Points[^1].X, annotation.Points[^1].Y);
        double radius = annotation.Thickness / 2;
        var color = annotation.Color;
        switch (annotation.Tool)
        {
            case AnnotationTool.Rectangle:
                DrawStroke(image, [first, new(last.X, first.Y), last, new(first.X, last.Y), first],
                    radius, color, cancellationToken);
                break;
            case AnnotationTool.Ellipse:
                DrawEllipse(image, first, last, radius, color, cancellationToken);
                break;
            case AnnotationTool.Arrow:
                DrawArrow(image, first, last, radius, color, cancellationToken);
                break;
            case AnnotationTool.Line:
                DrawStroke(image, [first, last], radius, color, cancellationToken);
                break;
            case AnnotationTool.Pen:
            case AnnotationTool.Highlighter:
                if (annotation.Tool == AnnotationTool.Highlighter)
                    color = color with { A = Math.Min(color.A, (byte)100) };
                DrawStroke(image, annotation.Points.Select(p => new Point(p.X, p.Y)).ToArray(),
                    radius, color, cancellationToken);
                break;
            case AnnotationTool.Text:
                var textBounds = count > 1 ? EffectBounds(image, first, last)
                    : BgraPixels.ClipEdges(first.X, first.Y, image.Width, image.Height, image);
                BgraText.Draw(image, textBounds, annotation.Text ?? "", color,
                    (float)Math.Clamp(annotation.Thickness, 1, 512), fit: false, cancellationToken);
                break;
            case AnnotationTool.StepNumber:
                DrawMarker(image, first, Math.Max(8, radius), annotation.StepNumber
                    ?? throw new ArgumentException("The marker requires a step number.", nameof(annotation)),
                    color, cancellationToken);
                break;
            case AnnotationTool.Mosaic:
                ImageTransforms.Pixelate(source, image, EffectBounds(image, first, last),
                    Math.Max(2, (int)annotation.Thickness), cancellationToken);
                break;
            case AnnotationTool.Blur:
                ImageTransforms.Blur(source, image, EffectBounds(image, first, last), (int)Math.Clamp(radius, 1, 64),
                    BlurKind.Gaussian, cancellationToken);
                break;
        }
        return image;
    }

    public static BgraImage Render(BgraImage source, BlurEdit edit, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(edit);
        cancellationToken.ThrowIfCancellationRequested();
        if (edit.Radius is < 1 or > 128 || !Enum.IsDefined(edit.Kind))
            throw new ArgumentException("Blur requires a supported kind and a radius from 1 to 128 pixels.", nameof(edit));
        var image = BgraPixels.Copy(source);
        ImageTransforms.Blur(source, image, BgraPixels.Clip(edit.Bounds, image), edit.Radius, edit.Kind,
            cancellationToken);
        return image;
    }

    private static bool NeedsEndpoints(AnnotationTool tool) =>
        tool is AnnotationTool.Rectangle or AnnotationTool.Ellipse or AnnotationTool.Arrow
            or AnnotationTool.Line or AnnotationTool.Mosaic or AnnotationTool.Blur;

    private readonly record struct Point(double X, double Y);

    private static PixelRect EffectBounds(BgraImage image, Point first, Point last) =>
        BgraPixels.ClipEdges(Math.Min(first.X, last.X), Math.Min(first.Y, last.Y),
            Math.Max(first.X, last.X), Math.Max(first.Y, last.Y), image);

    private static void DrawArrow(BgraImage image, Point start, Point end, double radius, PixelColor color,
        CancellationToken token)
    {
        double dx = end.X - start.X, dy = end.Y - start.Y;
        double length = Math.Sqrt(dx * dx + dy * dy);
        if (length == 0)
        {
            DrawStroke(image, [start], radius, color, token);
            return;
        }

        double wing = Math.Min(length * 0.48, Math.Max(6, 6 * radius));
        double ux = dx / length, uy = dy / length;
        var basePoint = new Point(end.X - ux * wing, end.Y - uy * wing);
        DrawStroke(image, [start, end, new(basePoint.X - uy * wing * 0.5, basePoint.Y + ux * wing * 0.5),
            end, new(basePoint.X + uy * wing * 0.5, basePoint.Y - ux * wing * 0.5)], radius, color, token);
    }

    private static void DrawStroke(BgraImage image, Point[] points, double radius, PixelColor color,
        CancellationToken token)
    {
        double fringe = radius + 1;
        var bounds = BgraPixels.ClipEdges(points.Min(p => p.X) - fringe, points.Min(p => p.Y) - fringe,
            points.Max(p => p.X) + fringe, points.Max(p => p.Y) + fringe, image);
        if (bounds.Width == 0 || bounds.Height == 0) return;

        // Accumulate coverage so overlapping segments apply opacity only once.
        var mask = new byte[checked(bounds.Width * bounds.Height)];
        for (int i = 0; i < Math.Max(1, points.Length - 1); i++)
        {
            var a = points[i];
            var b = points[Math.Min(i + 1, points.Length - 1)];
            var segment = BgraPixels.ClipEdges(Math.Min(a.X, b.X) - fringe, Math.Min(a.Y, b.Y) - fringe,
                Math.Max(a.X, b.X) + fringe, Math.Max(a.Y, b.Y) + fringe, image);
            double dx = b.X - a.X, dy = b.Y - a.Y, square = dx * dx + dy * dy;
            for (int y = segment.Y; y < segment.Y + segment.Height; y++)
            {
                token.ThrowIfCancellationRequested();
                for (int x = segment.X; x < segment.X + segment.Width; x++)
                {
                    double t = square == 0 ? 0 : Math.Clamp(((x - a.X) * dx + (y - a.Y) * dy) / square, 0, 1);
                    double px = x - a.X - t * dx, py = y - a.Y - t * dy;
                    int offset = (y - bounds.Y) * bounds.Width + x - bounds.X;
                    mask[offset] = Math.Max(mask[offset], Coverage(radius - Math.Sqrt(px * px + py * py)));
                }
            }
        }

        for (int y = 0; y < bounds.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            int offset = (bounds.Y + y) * image.Stride + bounds.X * 4;
            for (int x = 0; x < bounds.Width; x++)
                BgraPixels.Blend(image.Pixels, offset + x * 4, color, mask[y * bounds.Width + x]);
        }
    }

    private static void DrawEllipse(BgraImage image, Point a, Point b, double radius, PixelColor color,
        CancellationToken token)
    {
        double rx = Math.Abs(a.X - b.X) / 2, ry = Math.Abs(a.Y - b.Y) / 2;
        if (rx == 0 || ry == 0)
        {
            DrawStroke(image, [a, b], radius, color, token);
            return;
        }
        var center = new Point((a.X + b.X) / 2, (a.Y + b.Y) / 2);
        double outerX = rx + radius, outerY = ry + radius;
        double innerX = rx - radius, innerY = ry - radius;
        var bounds = BgraPixels.ClipEdges(center.X - outerX - 1, center.Y - outerY - 1,
            center.X + outerX + 1, center.Y + outerY + 1, image);
        for (int y = bounds.Y; y < bounds.Y + bounds.Height; y++)
        {
            token.ThrowIfCancellationRequested();
            for (int x = bounds.X; x < bounds.X + bounds.Width; x++)
            {
                double px = x - center.X, py = y - center.Y;
                byte outer = Coverage(EllipseInteriorDistance(px, py, outerX, outerY));
                byte inner = innerX > 0 && innerY > 0
                    ? Coverage(EllipseInteriorDistance(px, py, innerX, innerY)) : (byte)0;
                BgraPixels.Blend(image.Pixels, y * image.Stride + x * 4, color, Math.Max(0, outer - inner));
            }
        }
    }

    private static double EllipseInteriorDistance(double x, double y, double rx, double ry)
    {
        double nx = x / rx, ny = y / ry;
        double norm = Math.Sqrt(nx * nx + ny * ny);
        return norm == 0 ? Math.Min(rx, ry) : (1 - norm) * Math.Sqrt(x * x + y * y) / norm;
    }

    private static void DrawMarker(BgraImage image, Point center, double radius, int step, PixelColor color,
        CancellationToken token)
    {
        DrawStroke(image, [center], radius, color, token);
        double inset = radius * 0.76;
        var bounds = BgraPixels.ClipEdges(center.X - inset, center.Y - inset,
            center.X + inset, center.Y + inset, image);
        var label = step.ToString(CultureInfo.InvariantCulture);
        var ink = color.R * 0.2126 + color.G * 0.7152 + color.B * 0.0722 > 145
            ? new PixelColor(0, 0, 0) : new PixelColor(255, 255, 255);
        BgraText.Draw(image, bounds, label, ink, (float)Math.Min(512, radius * 1.15), fit: true, token, center: true);
    }

    private static byte Coverage(double inside) => (byte)Math.Round(255 * Math.Clamp(inside + 0.5, 0, 1));
}
