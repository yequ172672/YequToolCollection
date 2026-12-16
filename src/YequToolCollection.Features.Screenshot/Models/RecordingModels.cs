namespace YequToolCollection.Features.Screenshot.Models;

public enum RecordingVideoCodec { H264, Hevc }

public enum RecordingQualityPreset { Standard, High, Ultra, Custom }

public sealed record RecordingEncodingProfile(
    RecordingVideoCodec Codec,
    uint BitrateBps,
    uint MaxBitrateBps,
    uint Quality);

public static class RecordingEncoding
{
    public const int MinBitrateMbps = 2;
    public const int MaxBitrateMbps = 100;
    public const int DefaultCustomBitrateMbps = 25;

    public static RecordingEncodingProfile Resolve(
        PixelRect region,
        int fps,
        RecordingVideoCodec codec,
        RecordingQualityPreset preset,
        int customBitrateMbps)
    {
        if (preset == RecordingQualityPreset.Custom)
        {
            uint customBps = (uint)Math.Clamp(customBitrateMbps, MinBitrateMbps, MaxBitrateMbps) * 1_000_000u;
            uint customMaxBps = (uint)Math.Min((ulong)customBps * 3 / 2, 150_000_000UL);
            return new RecordingEncodingProfile(codec, customBps, customMaxBps, 92u);
        }

        ulong pixelsPerSec = (ulong)Math.Max(16, region.Width) * (ulong)Math.Max(16, region.Height) *
            (ulong)Math.Clamp(fps, 10, 60);

        (ulong bps, uint quality) = preset switch
        {
            RecordingQualityPreset.Standard => (Math.Clamp(pixelsPerSec / 14, 4_000_000UL, 20_000_000UL), 78u),
            RecordingQualityPreset.Ultra => (Math.Clamp(pixelsPerSec / 4, 18_000_000UL, 70_000_000UL), 97u),
            _ => (Math.Clamp(pixelsPerSec / 7, 10_000_000UL, 40_000_000UL), 90u)
        };

        if (codec == RecordingVideoCodec.Hevc)
            bps = Math.Max(3_000_000UL, bps * 4 / 5);

        uint maxBps = (uint)Math.Min(bps * 3 / 2, 100_000_000UL);
        return new RecordingEncodingProfile(codec, (uint)bps, maxBps, quality);
    }
}

public sealed record RecordingOptions(
    PixelRect Region,
    string OutputPath,
    int FrameRate = 30,
    bool CaptureCursor = true,
    bool CaptureSystemAudio = true,
    bool CaptureMicrophone = false,
    RecordingVideoCodec Codec = RecordingVideoCodec.H264,
    RecordingQualityPreset QualityPreset = RecordingQualityPreset.High,
    int CustomBitrateMbps = RecordingEncoding.DefaultCustomBitrateMbps);

public sealed record RecordingStats(
    TimeSpan Elapsed,
    ulong VideoFrames,
    bool IsPaused,
    bool HasSystemAudio,
    bool HasMicrophone);

public sealed record RecordingResult(
    string OutputPath,
    PixelRect Region,
    TimeSpan Duration,
    ulong VideoFrames);

public static class RecordingRegion
{
    public const int MinDimension = 16;

    public static PixelRect AlignEven(PixelRect region)
    {
        int width = region.Width & ~1;
        int height = region.Height & ~1;
        if (width < MinDimension || height < MinDimension)
            throw new ArgumentOutOfRangeException(nameof(region),
                $"Recording region must be at least {MinDimension}x{MinDimension} pixels.");
        return new(region.X, region.Y, width, height);
    }

    public static PixelRect ResolveDesktopRegion(PixelRect initialDesktopBounds, IReadOnlyList<ImageEdit> edits)
    {
        ArgumentNullException.ThrowIfNull(edits);
        if (initialDesktopBounds.Width <= 0 || initialDesktopBounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(initialDesktopBounds));

        PixelRect mapped = initialDesktopBounds;
        int currentWidth = initialDesktopBounds.Width;
        int currentHeight = initialDesktopBounds.Height;

        foreach (var edit in edits)
        {
            switch (edit)
            {
                case CropEdit crop:
                {
                    int x1 = Math.Clamp(crop.Bounds.X, 0, currentWidth);
                    int y1 = Math.Clamp(crop.Bounds.Y, 0, currentHeight);
                    int x2 = Math.Clamp((int)Math.Min((long)crop.Bounds.X + crop.Bounds.Width, currentWidth), x1, currentWidth);
                    int y2 = Math.Clamp((int)Math.Min((long)crop.Bounds.Y + crop.Bounds.Height, currentHeight), y1, currentHeight);
                    int cw = x2 - x1;
                    int ch = y2 - y1;
                    if (cw <= 0 || ch <= 0) break;

                    double scaleX = (double)mapped.Width / currentWidth;
                    double scaleY = (double)mapped.Height / currentHeight;
                    int left = mapped.X + (int)Math.Round(x1 * scaleX);
                    int top = mapped.Y + (int)Math.Round(y1 * scaleY);
                    int right = mapped.X + (int)Math.Round(x2 * scaleX);
                    int bottom = mapped.Y + (int)Math.Round(y2 * scaleY);

                    int maxRight = initialDesktopBounds.X + initialDesktopBounds.Width;
                    int maxBottom = initialDesktopBounds.Y + initialDesktopBounds.Height;
                    left = Math.Clamp(left, initialDesktopBounds.X, maxRight - 1);
                    top = Math.Clamp(top, initialDesktopBounds.Y, maxBottom - 1);
                    right = Math.Clamp(right, left + 1, maxRight);
                    bottom = Math.Clamp(bottom, top + 1, maxBottom);

                    mapped = new(left, top, right - left, bottom - top);
                    currentWidth = cw;
                    currentHeight = ch;
                    break;
                }
                case ResizeEdit resize when resize.Width > 0 && resize.Height > 0:
                    currentWidth = resize.Width;
                    currentHeight = resize.Height;
                    break;
            }
        }

        return mapped;
    }
}
