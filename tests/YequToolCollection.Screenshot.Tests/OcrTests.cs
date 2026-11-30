using Xunit;
using Xunit.Abstractions;
using YequToolCollection.Features.Screenshot.Annotation;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Ocr;
using YequToolCollection.Features.Screenshot.Translation;
using ZXing;

namespace YequToolCollection.Screenshot.Tests;

public sealed class OcrTests(ITestOutputHelper output)
{
    [Fact]
    public async Task InvalidOrUnavailableRecognizerReportsReasonAndHonorsCancellation()
    {
        var service = new WindowsOcrService();
        var image = TestImages.Solid(20, 20, TestImages.Gray(255));
        const string invalid = "invalid language!";
        var availability = service.GetAvailability(invalid);
        Assert.False(availability.IsAvailable);
        Assert.False(string.IsNullOrWhiteSpace(availability.Reason));
        await Assert.ThrowsAsync<OcrUnavailableException>(() => service.RecognizeAsync(image, invalid, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RecognizeAsync(image, invalid, new(true)));
    }

    [Fact]
    public async Task DesktopOcrReturnsLocalWordAndLineBoundsOrTypedUnavailability()
    {
        var service = new WindowsOcrService();
        var image = TestImages.Solid(450, 128, TestImages.Gray(255), padding: 20);
        var availability = service.GetAvailability("en-US");
        if (!availability.IsAvailable)
        {
            output.WriteLine(availability.Reason);
            Assert.NotEmpty(availability.Reason!);
            await Assert.ThrowsAsync<OcrUnavailableException>(() => service.RecognizeAsync(image, "en-US", default));
            return;
        }

        var document = new AnnotationDocument(image);
        document.Apply(new Annotation(AnnotationTool.Text, [new(38, 28)], TestImages.Gray(0), 40, "HELLO WORLD"));
        var recognized = await service.RecognizeAsync(document.Render(), "en-US", default);
        output.WriteLine($"Windows OCR recognized '{recognized.Text}' in {recognized.Language}.");
        Assert.Contains("HELLO", recognized.Text.ToUpperInvariant());
        var line = Assert.Single(recognized.Lines);
        Assert.True(line.Words.Count >= 2);
        Assert.InRange(line.Bounds.X, 33, 55);
        Assert.InRange(line.Bounds.Y, 28, 70);
        foreach (var word in line.Words)
        {
            Assert.InRange(word.Bounds.X, line.Bounds.X, line.Bounds.X + line.Bounds.Width - 1);
            Assert.InRange(word.Bounds.Y, line.Bounds.Y, line.Bounds.Y + line.Bounds.Height - 1);
            Assert.InRange(word.Bounds.X + word.Bounds.Width, word.Bounds.X + 1, image.Width);
            Assert.InRange(word.Bounds.Y + word.Bounds.Height, word.Bounds.Y + 1, image.Height);
        }
    }

    [Fact]
    public void ParagraphGrouperUsesOverlapHeightAndGapsAndPreservesColumnOrder()
    {
        static OcrLine Line(string text, int x, int y, int w, int h) => new(text, new(x, y, w, h), []);
        var input = new OcrResult("", "en", [
            Line("Second right.", 240, 72, 77, 15),
            Line("second left.", 8, 69, 104, 15),
            Line("Header", 8, 0, 350, 27),
            Line("Left first", 12, 48, 130, 16),
            Line("Right first", 240, 52, 120, 16),
            Line("Left final", 13, 122, 96, 14),
            Line("Subtitle", 15, 88, 92, 29),
            Line(" ", 0, 18, 20, 15),
            Line("ignored", 0, 0, 0, 20)
        ]);
        var result = OcrParagraphGrouper.Group(input);
        Assert.Equal(["Header", "Left first second left.", "Subtitle", "Left final", "Right first Second right."],
            result.Select(block => block.Text));
        Assert.Equal(new(8, 48, 134, 36), result[1].Bounds);
        Assert.Equal(16, result[1].TypicalLineHeight);
    }

    [Fact]
    public void ParagraphGrouperUsesRightToLeftColumnOrderAndJoinsCjkLines()
    {
        var result = OcrParagraphGrouper.Group(new("", "ar", [
            new("اليسار", new(10, 10, 80, 14), []),
            new("اليمين", new(140, 12, 80, 14), [])
        ]));
        Assert.Equal("اليمين", result[0].Text);

        var cjk = OcrParagraphGrouper.Group(new("", "ja", [
            new("日本", new(10, 10, 40, 14), []),
            new("語です", new(10, 29, 60, 14), [])
        ]));
        Assert.Equal("日本語です", Assert.Single(cjk).Text);
    }

    [Theory]
    [InlineData(BarcodeFormat.QR_CODE, "截图 BGRA", 160, 160)]
    [InlineData(BarcodeFormat.CODE_128, "SCREENSHOT-42", 280, 80)]
    public async Task DecodesPaddedBgraDirectlyWithImageLocalBounds(BarcodeFormat format, string value,
        int width, int height)
    {
        var matrix = new MultiFormatWriter().encode(value, format, width, height,
            new Dictionary<EncodeHintType, object> { [EncodeHintType.CHARACTER_SET] = "UTF-8" });
        var image = TestImages.Make(matrix.Width + 26, matrix.Height + 20,
            (x, y) => TestImages.Gray(x >= 13 && x < matrix.Width + 13 && y >= 10 && y < matrix.Height + 10
                && matrix[x - 13, y - 10] ? (byte)0 : (byte)255), padding: 24);
        byte[] original = (byte[])image.Pixels.Clone();
        var results = await new ZxingQrCodeService().DecodeAsync(image, default);
        var result = Assert.Single(results);
        Assert.Equal(value, result.Text);
        Assert.InRange(result.Bounds.X, 13, matrix.Width + 12);
        Assert.InRange(result.Bounds.Y, 10, matrix.Height + 9);
        Assert.True(result.Bounds.Width > 30);
        Assert.True(result.Bounds.Height > 0);
        Assert.Equal(original, image.Pixels);
    }

    [Fact]
    public async Task EmptyFrameYieldsNoBarcodesAndCancellationIsPropagated()
    {
        var service = new ZxingQrCodeService();
        var image = TestImages.Solid(90, 90, TestImages.Gray(255));
        Assert.Empty(await service.DecodeAsync(image, default));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.DecodeAsync(image, new(true)));
    }
}
