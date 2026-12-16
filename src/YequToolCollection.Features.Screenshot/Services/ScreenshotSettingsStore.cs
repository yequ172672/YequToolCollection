using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public sealed class ScreenshotSettingsStore(string profileDirectory)
{
    private readonly string directory = Path.Combine(Path.GetFullPath(profileDirectory), "screenshot");
    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters =
        {
            new JsonStringEnumConverter<TranslationProviderKind>(),
            new JsonStringEnumConverter<RecordingVideoCodec>(),
            new JsonStringEnumConverter<RecordingQualityPreset>()
        }
    };

    public ScreenshotSettings Load()
    {
        try
        {
            var settings = JsonSerializer.Deserialize<ScreenshotSettings>(
                File.ReadAllText(Path.Combine(directory, "settings.json")), Json) ?? new();
            return settings with
            {
                DelaySeconds = Math.Clamp(settings.DelaySeconds, 0, 60),
                RecordFrameRate = Math.Clamp(settings.RecordFrameRate, 10, 60),
                RecordBitrateMbps = Math.Clamp(settings.RecordBitrateMbps,
                    RecordingEncoding.MinBitrateMbps, RecordingEncoding.MaxBitrateMbps),
                MaxConcurrentBatches = Math.Clamp(settings.MaxConcurrentBatches, 1, 16)
            };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return new();
        }
    }

    public async Task SaveAsync(ScreenshotSettings settings, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllTextAsync(temporary, JsonSerializer.Serialize(settings, Json), token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, Path.Combine(directory, "settings.json"), overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public ScreenshotEditorPreferences LoadEditorPreferences()
    {
        try
        {
            var preferences = JsonSerializer.Deserialize<ScreenshotEditorPreferences>(
                File.ReadAllText(Path.Combine(directory, "editor.json")), Json) ?? new();
            return preferences with
            {
                WindowWidth = ValidSize(preferences.WindowWidth, ScreenshotEditorPreferences.DefaultWindowWidth),
                WindowHeight = ValidSize(preferences.WindowHeight, ScreenshotEditorPreferences.DefaultWindowHeight),
                LastTool = preferences.LastTool is "SelectMove" or "Crop" ||
                    (preferences.LastTool is not null && Enum.IsDefined(typeof(AnnotationTool), preferences.LastTool))
                    ? preferences.LastTool : nameof(AnnotationTool.Rectangle),
                LastThickness = ScreenshotEditorPreferences.ThicknessOptions.Contains(preferences.LastThickness)
                    ? preferences.LastThickness : ScreenshotEditorPreferences.DefaultThickness
            };
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException or JsonException)
        {
            return new();
        }
    }

    public void SaveEditorPreferences(ScreenshotEditorPreferences preferences)
    {
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(preferences, Json));
            File.Move(temporary, Path.Combine(directory, "editor.json"), overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    private static double ValidSize(double size, double fallback) => double.IsFinite(size) && size > 0 ? size : fallback;
}
