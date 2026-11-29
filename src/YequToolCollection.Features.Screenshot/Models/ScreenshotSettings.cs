namespace YequToolCollection.Features.Screenshot.Models;

public enum TranslationProviderKind { FreeHttp, OpenAiCompatible, DeepL }

public sealed record ScreenshotSettings
{
    public int DelaySeconds { get; init; } = 3;
    public bool SnapToElements { get; init; } = true;
    public bool ShowMagnifier { get; init; } = true;
    public bool RestorePins { get; init; } = true;
    public string TargetLanguage { get; init; } = "en";
    public TranslationProviderKind Provider { get; init; } = TranslationProviderKind.FreeHttp;
    public Uri? TranslationEndpoint { get; init; }
    public string? TranslationModel { get; init; }
    public int MaxConcurrentBatches { get; init; } = 3;
}
