using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;
using OcrResult = YequToolCollection.Features.Screenshot.Models.OcrResult;
using OcrLine = YequToolCollection.Features.Screenshot.Models.OcrLine;
using OcrWord = YequToolCollection.Features.Screenshot.Models.OcrWord;

namespace YequToolCollection.Features.Screenshot.Ocr;

public sealed record WindowsOcrAvailability(bool IsAvailable, IReadOnlyList<string> Languages, string? Reason);

public sealed class OcrUnavailableException(string message, Exception? inner = null)
    : NotSupportedException(message, inner);

public sealed class WindowsOcrService : IOcrService
{
    public WindowsOcrAvailability GetAvailability(string? language = null)
    {
        try
        {
            var engine = CreateEngine(language);
            return new(engine is not null,
                OcrEngine.AvailableRecognizerLanguages.Select(item => item.LanguageTag).ToArray(),
                engine is null ? MissingLanguage(language) : null);
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            return new(false, [], UnavailableMessage);
        }
    }

    public async Task<OcrResult> RecognizeAsync(BgraImage image, string? language,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var engine = CreateEngine(language) ?? throw new OcrUnavailableException(MissingLanguage(language));
            int limit = checked((int)OcrEngine.MaxImageDimension);
            double scale = Math.Min(1, (double)limit / Math.Max(image.Width, image.Height));
            int width = Math.Max(1, (int)(image.Width * scale));
            int height = Math.Max(1, (int)(image.Height * scale));
            var pixels = Prepare(image, width, height, cancellationToken);
            using var bitmap = SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8,
                width, height, BitmapAlphaMode.Ignore);
            var result = await engine.RecognizeAsync(bitmap).AsTask(cancellationToken).ConfigureAwait(false);

            var lines = new List<OcrLine>(result.Lines.Count);
            foreach (var line in result.Lines)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var words = line.Words.Select(word => new OcrWord(word.Text,
                    PixelBounds(word.BoundingRect, image, width, height))).ToArray();
                lines.Add(new(line.Text, Union(words), words));
            }

            return new(result.Text, engine.RecognizerLanguage.LanguageTag, lines.AsReadOnly());
        }
        catch (Exception error) when (IsUnavailable(error))
        {
            throw new OcrUnavailableException(UnavailableMessage, error);
        }
    }

    private static OcrEngine? CreateEngine(string? language)
    {
        if (string.IsNullOrWhiteSpace(language)) return OcrEngine.TryCreateFromUserProfileLanguages();
        if (!Language.IsWellFormed(language)) return null;
        return OcrEngine.TryCreateFromLanguage(new Language(language));
    }

    private const string UnavailableMessage = "Windows OCR could not be activated. This Windows installation or process may not support Windows OCR.";

    private static bool IsUnavailable(Exception error) =>
        error is COMException or TypeLoadException or DllNotFoundException or UnauthorizedAccessException
        || error.HResult is unchecked((int)0x80073D54) // APPMODEL_ERROR_NO_PACKAGE
            or unchecked((int)0x80040154)            // REGDB_E_CLASSNOTREG
            or unchecked((int)0x80004002);           // E_NOINTERFACE

    private static string MissingLanguage(string? language) => string.IsNullOrWhiteSpace(language)
        ? "Windows OCR has no recognizer for the current user profile languages."
        : $"The Windows OCR language '{language}' is unavailable.";

    private static byte[] Prepare(BgraImage image, int width, int height, CancellationToken token)
    {
        var pixels = new byte[checked(width * height * 4)];
        for (int y = 0; y < height; y++)
        {
            token.ThrowIfCancellationRequested();
            int sourceRow = (int)((long)y * image.Height / height) * image.Stride;
            for (int x = 0; x < width; x++)
            {
                int source = sourceRow + (int)((long)x * image.Width / width) * 4;
                int destination = (y * width + x) * 4;
                int alpha = image.Pixels[source + 3];
                for (int channel = 0; channel < 3; channel++)
                    pixels[destination + channel] = (byte)((image.Pixels[source + channel] * alpha
                        + 255 * (255 - alpha) + 127) / 255);
                pixels[destination + 3] = 255;
            }
        }
        return pixels;
    }

    private static PixelRect PixelBounds(Windows.Foundation.Rect rect, BgraImage image, int width, int height)
    {
        double scaleX = (double)image.Width / width, scaleY = (double)image.Height / height;
        int left = Math.Clamp((int)Math.Floor(rect.X * scaleX), 0, image.Width);
        int top = Math.Clamp((int)Math.Floor(rect.Y * scaleY), 0, image.Height);
        int right = Math.Clamp((int)Math.Ceiling(rect.Right * scaleX), left, image.Width);
        int bottom = Math.Clamp((int)Math.Ceiling(rect.Bottom * scaleY), top, image.Height);
        return new(left, top, right - left, bottom - top);
    }

    private static PixelRect Union(OcrWord[] words)
    {
        if (words.Length == 0) return default;
        int x = words.Min(word => word.Bounds.X), y = words.Min(word => word.Bounds.Y);
        return new(x, y, words.Max(word => word.Bounds.X + word.Bounds.Width) - x,
            words.Max(word => word.Bounds.Y + word.Bounds.Height) - y);
    }
}
