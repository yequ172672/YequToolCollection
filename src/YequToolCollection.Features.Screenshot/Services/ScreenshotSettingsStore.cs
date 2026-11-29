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
        Converters = { new JsonStringEnumConverter<TranslationProviderKind>() }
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
}
