namespace YequToolCollection.Features.Screenshot.Models;

public enum TranslationProviderKind { FreeHttp, OpenAiCompatible, DeepL }

public sealed record ScreenshotSettings
{
    public uint HotkeyModifiers { get; init; } = 6; // MOD_CONTROL | MOD_SHIFT
    public uint HotkeyKey { get; init; } = 'A';
    public uint SilentFullscreenHotkeyModifiers { get; init; } = 3; // MOD_ALT | MOD_CONTROL
    public uint SilentFullscreenHotkeyKey { get; init; } = 'S';
    public string? SilentFullscreenSaveFolder { get; init; }
    public bool SilentFullscreenCopyToClipboard { get; init; } = true;
    public bool SilentFullscreenShowIndicator { get; init; } = true;
    public uint RecordFullscreenHotkeyModifiers { get; init; } = 3; // MOD_ALT | MOD_CONTROL
    public uint RecordFullscreenHotkeyKey { get; init; } = 'R';
    public int RecordFrameRate { get; init; } = 30;
    public bool RecordCaptureCursor { get; init; } = true;
    public bool RecordSystemAudio { get; init; } = true;
    public bool RecordMicrophone { get; init; } = false;
    public bool RecordShowIndicator { get; init; } = true;
    public RecordingVideoCodec RecordVideoCodec { get; init; } = RecordingVideoCodec.H264;
    public RecordingQualityPreset RecordQualityPreset { get; init; } = RecordingQualityPreset.High;
    public int RecordBitrateMbps { get; init; } = RecordingEncoding.DefaultCustomBitrateMbps;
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

    public const string DesktopSubfolderName = "桌面";
    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string GetDefaultSilentFullscreenSaveFolder()
    {
        string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
        if (string.IsNullOrWhiteSpace(pictures))
            pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        return Path.Combine(pictures, "YequToolCollection", "Screenshots");
    }

    public string ResolveSilentFullscreenSaveFolder() =>
        string.IsNullOrWhiteSpace(SilentFullscreenSaveFolder)
            ? GetDefaultSilentFullscreenSaveFolder()
            : Path.GetFullPath(SilentFullscreenSaveFolder.Trim());

    public string ResolveSilentFullscreenSaveFolder(string? fullscreenAppName) =>
        Path.Combine(ResolveSilentFullscreenSaveFolder(), SanitizeFolderName(fullscreenAppName));

    public static string SanitizeFolderName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return DesktopSubfolderName;

        var invalid = Path.GetInvalidFileNameChars();
        Span<char> buffer = stackalloc char[Math.Min(name.Length, 128)];
        int length = 0;
        bool lastWasSpace = false;

        foreach (char ch in name.Trim())
        {
            if (length >= 64) break;
            if (ch < 0x20) continue;

            char mapped = Array.IndexOf(invalid, ch) >= 0 ? '_' : ch;
            if (char.IsWhiteSpace(mapped))
            {
                if (lastWasSpace || length == 0) continue;
                buffer[length++] = ' ';
                lastWasSpace = true;
            }
            else
            {
                buffer[length++] = mapped;
                lastWasSpace = false;
            }
        }

        string cleaned = new string(buffer[..length]).Trim().TrimEnd('.');
        if (cleaned.Length == 0 || cleaned.All(c => c is '_' or '.'))
            return DesktopSubfolderName;
        if (ReservedDeviceNames.Contains(cleaned))
            cleaned = "_" + cleaned;
        return cleaned;
    }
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
