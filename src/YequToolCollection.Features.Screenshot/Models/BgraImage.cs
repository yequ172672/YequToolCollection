namespace YequToolCollection.Features.Screenshot.Models;

public readonly record struct PixelPoint(int X, int Y);

// Bounds use a top-left origin and exclusive right and bottom edges.
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
public readonly record struct PixelRect(int X, int Y, int Width, int Height);
public readonly record struct PixelColor(byte B, byte G, byte R, byte A = 255);

// Top-down BGRA32 with straight alpha. Stride includes any row padding.
// The caller transfers buffer ownership. Consumers copy before editing a published frame.
public sealed class BgraImage
{
    public byte[] Pixels { get; }
    public int Width { get; }
    public int Height { get; }
    public int Stride { get; }
    public double DpiX { get; }
    public double DpiY { get; }

    public BgraImage(byte[] pixels, int width, int height, int stride, double dpiX = 96, double dpiY = 96)
    {
        ArgumentNullException.ThrowIfNull(pixels);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (stride < (long)width * 4) throw new ArgumentOutOfRangeException(nameof(stride));
        if (pixels.LongLength < (long)height * stride)
            throw new ArgumentException("The buffer cannot hold every scanline.", nameof(pixels));
        if (!double.IsFinite(dpiX) || dpiX <= 0) throw new ArgumentOutOfRangeException(nameof(dpiX));
        if (!double.IsFinite(dpiY) || dpiY <= 0) throw new ArgumentOutOfRangeException(nameof(dpiY));
        Pixels = pixels;
        Width = width;
        Height = height;
        Stride = stride;
        DpiX = dpiX;
        DpiY = dpiY;
    }
}
