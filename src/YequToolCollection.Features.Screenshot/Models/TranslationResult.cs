namespace YequToolCollection.Features.Screenshot.Models;

public sealed record TranslationBlock(PixelRect Bounds, string OriginalText, string TranslatedText);

// Retain both images for instant toggling and text in reading order for copying.
public sealed record TranslationResult(BgraImage Original, BgraImage Translated,
    IReadOnlyList<TranslationBlock> Blocks, string TranslatedText);
