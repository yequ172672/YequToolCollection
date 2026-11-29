using System.Windows;
using System.Windows.Media.Imaging;

namespace YequToolCollection.Features.Screenshot.Models;

public sealed record TranslationBlock(Int32Rect Bounds, string OriginalText, string TranslatedText);

// Retain both frozen bitmaps for instant toggling and text in reading order for copying.
public sealed record TranslationResult(BitmapSource Original, BitmapSource Translated,
    IReadOnlyList<TranslationBlock> Blocks, string TranslatedText);
