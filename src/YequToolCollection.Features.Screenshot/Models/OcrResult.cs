using System.Windows;

namespace YequToolCollection.Features.Screenshot.Models;

// Geometry is in source bitmap pixels relative to its top-left corner.
public sealed record OcrWord(string Text, Int32Rect Bounds);
public sealed record OcrLine(string Text, Int32Rect Bounds, IReadOnlyList<OcrWord> Words);
public sealed record OcrResult(string Text, string Language, IReadOnlyList<OcrLine> Lines);
