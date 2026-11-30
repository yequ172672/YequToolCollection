using System.Runtime.CompilerServices;
using Xunit;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Scrolling;

namespace YequToolCollection.Screenshot.Tests;

public sealed class ScrollingTests
{
    [Theory]
    [InlineData(ScrollAxis.Vertical)]
    [InlineData(ScrollAxis.Horizontal)]
    public void StitchesExactlyWithPaddingBacktrackingAndBothFrontiers(ScrollAxis axis)
    {
        var stitcher = new ScrollingStitcher(axis);
        BgraImage Frame(int offset) => TestImages.Make(48, 48, (x, y) =>
            axis == ScrollAxis.Vertical ? Pattern(x, y + offset) : Pattern(x + offset, y), padding: 12);

        Assert.Equal(new(ScrollFrameDisposition.Started, 0), stitcher.AddFrame(Frame(12)));
        var preview = stitcher.GetImage();
        Assert.Equal(new(ScrollFrameDisposition.Extended, 16), stitcher.AddFrame(Frame(28)));
        Assert.Equal(new(ScrollFrameDisposition.Duplicate, 0), stitcher.AddFrame(Frame(28)));
        Assert.Equal(new(ScrollFrameDisposition.Revisited, -8), stitcher.AddFrame(Frame(20)));
        Assert.Equal(new(ScrollFrameDisposition.Extended, -20), stitcher.AddFrame(Frame(0)));
        Assert.Equal(new(ScrollFrameDisposition.Revisited, 28), stitcher.AddFrame(Frame(28)));
        Assert.Equal(new(ScrollFrameDisposition.Extended, 10), stitcher.AddFrame(Frame(38)));
        BgraImage output = stitcher.GetImage();
        int width = axis == ScrollAxis.Vertical ? 48 : 86;
        int height = axis == ScrollAxis.Vertical ? 86 : 48;
        Assert.Equal((width, height), (output.Width, output.Height));
        Assert.Equal((120, 144), (output.DpiX, output.DpiY));
        Assert.Equal(TestImages.Make(width, height, Pattern).Pixels, output.Pixels);
        Assert.Equal((48, 48), (preview.Width, preview.Height));
    }

    [Fact]
    public void SubtleColorChangeIsDuplicateAndBadAlignmentKeepsLastReference()
    {
        var stitcher = new ScrollingStitcher(ScrollAxis.Vertical);
        var original = TestImages.Make(50, 40, Pattern);
        stitcher.AddFrame(original);
        var faded = TestImages.Make(50, 40, (x, y) =>
        {
            var p = Pattern(x, y);
            return p with { G = (byte)Math.Min(255, p.G + 2) };
        });
        Assert.Equal(ScrollFrameDisposition.Duplicate, stitcher.AddFrame(faded).Disposition);
        Assert.Equal(ScrollFrameDisposition.Unaligned,
            stitcher.AddFrame(TestImages.Make(50, 40, (x, y) => Pattern(x + 84, y + 120))).Disposition);
        Assert.Equal(original.Pixels, stitcher.GetImage().Pixels);

        var shiftedWithBrightnessDifference = TestImages.Make(50, 40, (x, y) =>
        {
            var p = Pattern(x, y + 12);
            return new((byte)Math.Min(255, p.B + 15), (byte)Math.Min(255, p.G + 15),
                (byte)Math.Min(255, p.R + 15));
        });
        Assert.Equal(new(ScrollFrameDisposition.Extended, 12), stitcher.AddFrame(shiftedWithBrightnessDifference));
    }

    [Fact]
    public void RepeatingContentWithAmbiguousDisplacementDoesNotGrow()
    {
        BgraImage Frame(int offset) => TestImages.Make(40, 64, (x, y) => Pattern(x, (y + offset) % 8));
        var stitcher = new ScrollingStitcher(ScrollAxis.Vertical);
        stitcher.AddFrame(Frame(0));
        Assert.Equal(ScrollFrameDisposition.Unaligned, stitcher.AddFrame(Frame(2)).Disposition);
        Assert.Equal(64, stitcher.GetImage().Height);
    }

    [Fact]
    public void SmallDarkContentMovingOverWhitePageIsNotMistakenForNoise()
    {
        BgraImage Frame(int offset) => TestImages.Make(96, 100, (x, y) =>
            x is >= 33 and < 39 && y + offset is >= 42 and < 48
                ? Pattern(x, y + offset) : TestImages.Gray(255));
        var stitcher = new ScrollingStitcher(ScrollAxis.Vertical);
        stitcher.AddFrame(Frame(0));
        Assert.Equal(new(ScrollFrameDisposition.Extended, 8), stitcher.AddFrame(Frame(8)));
        Assert.Equal(108, stitcher.GetImage().Height);
    }

    [Fact]
    public void SnapshotsAndSessionOwnPixelsAndCancellationPreservesState()
    {
        var input = TestImages.Make(32, 32, Pattern);
        byte[] expected = (byte[])input.Pixels.Clone();
        var stitcher = new ScrollingStitcher(ScrollAxis.Vertical);
        Assert.Throws<InvalidOperationException>(() => stitcher.GetImage());
        stitcher.AddFrame(input);
        Array.Clear(input.Pixels);
        Array.Clear(stitcher.GetImage().Pixels);
        Assert.Throws<OperationCanceledException>(() => stitcher.AddFrame(input, new CancellationToken(true)));
        Assert.Throws<ArgumentException>(() => stitcher.AddFrame(TestImages.Make(29, 32, Pattern)));
        Assert.Equal(expected, stitcher.GetImage().Pixels);
    }

    [Fact]
    public async Task ServiceCommitsAtEndOfStreamAndDiscardsCanceledSessions()
    {
        var viewport = new PixelRect(-35, 10, 32, 32);
        using var cancellation = new CancellationTokenSource();
        var service = new ScrollingCaptureService((area, token) =>
        {
            Assert.Equal(viewport, area);
            return Frames(token);
        });
        var capture = await service.CaptureAsync(viewport, ScrollAxis.Vertical, default);
        Assert.Equal(viewport, capture.DesktopBounds);
        Assert.Equal(CaptureMode.Scrolling, capture.Mode);
        Assert.Equal(44, capture.Image.Height);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            service.CaptureAsync(viewport, ScrollAxis.Vertical, cancellation.Token));

        async IAsyncEnumerable<BgraImage> Frames([EnumeratorCancellation] CancellationToken token)
        {
            yield return TestImages.Make(32, 32, Pattern);
            await Task.Yield();
            if (token.CanBeCanceled) cancellation.Cancel();
            yield return TestImages.Make(32, 32, (x, y) => Pattern(x, y + 12));
        }
    }

    private static PixelColor Pattern(int x, int y)
    {
        uint v = unchecked((uint)(x * 134003 + y * 610279));
        v ^= v >> 16;
        v *= 0x7feb352d;
        v ^= v >> 15;
        return new((byte)v, (byte)(v >> 8), (byte)(v >> 16));
    }
}
