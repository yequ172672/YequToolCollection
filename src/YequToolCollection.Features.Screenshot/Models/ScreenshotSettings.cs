namespace YequToolCollection.Features.Screenshot.Models;

public enum TranslationProviderKind { FreeHttp, OpenAiCompatible, DeepL }

public sealed record ScreenshotSettings
{
    public uint HotkeyModifiers { get; init; } = 6; // MOD_CONTROL | MOD_SHIFT
    public uint HotkeyKey { get; init; } = 'A';
    public string? OcrLanguage { get; init; }
    public string? ProtectedApiKey { get; init; }
    public int DelaySeconds { get; init; } = 3;
    public bool SnapToElements { get; init; } = true;
    public bool ShowMagnifier { get; init; } = true;
    public bool CopyToClipboard { get; init; } = true;
    public string? SaveFolder { get; init; }
    public bool RestorePins { get; init; } = true;
    public string TargetLanguage { get; init; } = "en";
    public TranslationProviderKind Provider { get; init; } = TranslationProviderKind.FreeHttp;
    public Uri? TranslationEndpoint { get; init; }
    public string? TranslationModel { get; init; }
    public int MaxConcurrentBatches { get; init; } = 3;
}

public sealed record ScreenshotEditorPreferences
{
    public const double DefaultWindowWidth = 940;
    public const double DefaultWindowHeight = 650;
    public const int DefaultThickness = 4;
    public static IReadOnlyList<int> ThicknessOptions { get; } = Array.AsReadOnly<int>([2, 4, 8, 16, 24, 36, 48]);

    // Window dimensions are in DIPs. Thickness is in source image pixels.
    public double WindowWidth { get; init; } = DefaultWindowWidth;
    public double WindowHeight { get; init; } = DefaultWindowHeight;
    public string LastTool { get; init; } = nameof(AnnotationTool.Rectangle);
    public PixelColor LastColor { get; init; } = new(0, 0, 255);
    public int LastThickness { get; init; } = DefaultThickness;
}
