using Xunit;
using YequToolCollection.Features.Screenshot.Annotation;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Screenshot.Tests;

public sealed class AnnotationTests
{
    private static readonly PixelColor White = TestImages.Gray(255);
    private static readonly PixelColor Red = new(0, 0, 255);

    [Fact]
    public void MoveThroughCropAndResizePreservesLayerOrderAndUndoHistory()
    {
        var document = new AnnotationDocument(TestImages.Solid(48, 32, White));
        document.Apply(new Annotation(AnnotationTool.Line, [new(8, 10), new(32, 10)], Red, 3));
        document.Apply(new CropEdit(new(4, 4, 36, 24)));
        document.Apply(new ResizeEdit(72, 48));
        var top = TestImages.Gray(12);
        document.Apply(new Annotation(AnnotationTool.Line, [new(26, 4), new(26, 40)], top, 4));
        var before = document.Render();
        var selected = document.Select(new(14, 12));
        Assert.NotNull(selected);
        document.Move(selected, 2, 10);
        var moved = document.Render();
        Assert.Equal(White, TestImages.At(moved, 14, 12));
        Assert.Equal(Red, TestImages.At(moved, 16, 22));
        Assert.Equal(top, TestImages.At(moved, 26, 22));
        Assert.True(document.Undo());
        Assert.Equal(before.Pixels, document.Render().Pixels);
        Assert.True(document.Redo());
        Assert.Equal(moved.Pixels, document.Render().Pixels);
    }

    [Fact]
    public void UndoRedoRetainCropResizeRasterOrderAndNewEditClearsRedo()
    {
        var source = TestImages.Solid(20, 16, White, padding: 8);
        var document = new AnnotationDocument(source);
        PixelPoint[] points = [new(5, 6), new(15, 6)];
        document.Apply(new Annotation(AnnotationTool.Line, points, Red, 3));
        points[0] = new(15, 12);
        var painted = document.Render();
        document.Apply(new CropEdit(new(4, 5, 12, 8)));
        Assert.Equal(Red, TestImages.At(document.Render(), 2, 1));
        document.Apply(new ResizeEdit(6, 4));
        Assert.Equal((6, 4), (document.Width, document.Height));
        Assert.Equal(Red, TestImages.At(document.Render(), 2, 0));
        Assert.True(document.Undo());
        Assert.Equal((12, 8), (document.Width, document.Height));
        Assert.True(document.Undo());
        Assert.Equal(painted.Pixels, document.Render().Pixels);
        Assert.True(document.Redo());
        Assert.True(document.CanRedo);
        document.Apply(new ResizeEdit(8, 8));
        Assert.False(document.Redo());
        Assert.Equal(3, document.Edits.Count);
        Assert.Equal(White, TestImages.At(source, 6, 6));
    }

    [Fact]
    public void InvalidAndCanceledEditsLeavePixelsAndRedoIntact()
    {
        var document = new AnnotationDocument(TestImages.Solid(4, 4, White));
        document.Apply(new ResizeEdit(2, 2));
        Assert.True(document.Undo());
        Assert.Throws<ArgumentOutOfRangeException>(() => document.Apply(new CropEdit(new(8, 8, 4, 4))));
        Assert.Throws<OperationCanceledException>(() => document.Apply(new ResizeEdit(8, 8), new(true)));
        Assert.True(document.Redo());
        Assert.Equal(2, document.Width);
        Array.Clear(document.Render().Pixels);
        Assert.Equal(White, TestImages.At(document.Render(), 0, 0));
    }

    [Theory]
    [InlineData(AnnotationTool.Rectangle, 10, 4)]
    [InlineData(AnnotationTool.Ellipse, 12, 4)]
    [InlineData(AnnotationTool.Arrow, 17, 13)]
    [InlineData(AnnotationTool.Line, 12, 12)]
    [InlineData(AnnotationTool.Pen, 12, 12)]
    public void GeometricToolsDrawAtExpectedPixelsWithoutTouchingPadding(AnnotationTool tool, int x, int y)
    {
        var source = TestImages.Solid(30, 30, White, padding: 8);
        var image = AnnotationRasterizer.Render(source, new Annotation(tool, [new(4, 4), new(20, 20)], Red, 3));
        Assert.Equal(Red, TestImages.At(image, x, y));
        Assert.Equal(White, TestImages.At(image, 28, 28));
        for (int row = 0; row < image.Height; row++)
            Assert.All(image.Pixels.AsSpan(row * image.Stride + image.Width * 4, 8).ToArray(),
                value => Assert.Equal((byte)123, value));
    }

    [Fact]
    public void HighlighterCompositesStraightAlphaAndDoesNotDarkenOverlap()
    {
        var source = TestImages.Solid(20, 20, new PixelColor(180, 90, 20, 0));
        var result = AnnotationRasterizer.Render(source,
            new Annotation(AnnotationTool.Highlighter, [new(2, 9), new(16, 9), new(2, 9)], Red, 4));
        Assert.Equal(Red with { A = 100 }, TestImages.At(result, 9, 9));
        Assert.Equal(Red with { A = 100 }, TestImages.At(result, 2, 9));
        Assert.Equal((byte)0, TestImages.At(result, 0, 0).A);
    }

    [Fact]
    public void TextAndNumberMarkerRenderWithContrastingReadableInk()
    {
        var source = TestImages.Solid(150, 80, White);
        var document = new AnnotationDocument(source);
        document.Apply(new Annotation(AnnotationTool.Text, [new(5, 4)], TestImages.Gray(0), 22, "Screenshot 文本"));
        document.Apply(new Annotation(AnnotationTool.StepNumber, [new(72, 52)], Red, 28, StepNumber: 12));
        var result = document.Render();
        Assert.True(result.Pixels.Where((value, index) => index < 30 * result.Stride && index % 4 == 0 && value < 32)
            .Count() > 30);
        Assert.Equal(Red, TestImages.At(result, 72, 41));
        Assert.Contains(Enumerable.Range(65, 14).SelectMany(x => Enumerable.Range(48, 12)
            .Select(y => TestImages.At(result, x, y))), p => p.B > 230 && p.G > 230 && p.R == 255);
    }

    [Fact]
    public void MosaicAveragesBlocksAndBoxAndGaussianHaveDifferentValidKernels()
    {
        var image = TestImages.Make(8, 8, (x, y) => TestImages.Gray(x == 3 && y == 3 ? (byte)255 : (byte)0));
        PixelRect rect = new(2, 2, 4, 4);
        var mosaic = AnnotationRasterizer.Render(image,
            new Annotation(AnnotationTool.Mosaic, [new(2, 2), new(6, 6)], default, 2));
        Assert.Equal(TestImages.Gray(64), TestImages.At(mosaic, 2, 2));
        Assert.Equal(TestImages.Gray(64), TestImages.At(mosaic, 3, 3));
        Assert.Equal(TestImages.Gray(0), TestImages.At(mosaic, 4, 4));
        var box = AnnotationRasterizer.Render(image, new BlurEdit(rect, 1, BlurKind.Box));
        var gauss = AnnotationRasterizer.Render(image, new BlurEdit(rect, 1, BlurKind.Gaussian));
        Assert.Equal(TestImages.Gray(28), TestImages.At(box, 3, 3));
        Assert.True(TestImages.At(gauss, 3, 3).B > TestImages.At(box, 3, 3).B);
        Assert.True(TestImages.At(gauss, 2, 3).B > 0);
        Assert.Equal(TestImages.Gray(0), TestImages.At(gauss, 1, 3));
    }

    [Fact]
    public void ResizeInterpolatesPremultipliedColorAndCropClipsSignedRectangle()
    {
        var source = TestImages.Make(2, 2, (x, _) => x == 0 ? Red : new PixelColor(255, 0, 0, 0));
        var document = new AnnotationDocument(source);
        document.Apply(new CropEdit(new(-1, -2, 4, 3)));
        Assert.Equal((2, 1), (document.Width, document.Height));
        document.Apply(new ResizeEdit(3, 1));
        Assert.Equal(Red with { A = 128 }, TestImages.At(document.Render(), 1, 0));
        Assert.Equal((120, 144), (document.Render().DpiX, document.Render().DpiY));
    }
}
