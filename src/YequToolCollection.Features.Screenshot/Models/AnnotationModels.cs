using System.Windows;
using System.Windows.Media;

namespace YequToolCollection.Features.Screenshot.Models;

public enum AnnotationTool
{
    Rectangle, Ellipse, Arrow, Line, Pen, Highlighter, Text, StepNumber, Mosaic, Blur
}

// Points and thickness use source image pixels. Each committed edit is one undo step.
public abstract record ImageEdit;
public sealed record Annotation(AnnotationTool Tool, IReadOnlyList<Point> Points,
    Color Color, double Thickness, string? Text = null, int? StepNumber = null) : ImageEdit;
public sealed record CropEdit(Int32Rect Bounds) : ImageEdit;
public sealed record ResizeEdit(int Width, int Height) : ImageEdit;
public enum ExportAction { Copy, SavePng, SaveJpeg, Pin }
