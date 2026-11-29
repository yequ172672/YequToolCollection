using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Themes;

public sealed class AppearancePreferencesStore(string directoryPath)
{
    private readonly string FilePath = Path.Combine(directoryPath, "appearance.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    public AppearancePreferences Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? Deserialize(File.ReadAllText(FilePath))
                : new AppearancePreferences();
        }
        catch (IOException exception)
        {
            DiagnosticLog.Write($"Unable to load appearance preferences: {exception.Message}");
            return new AppearancePreferences();
        }
        catch (JsonException exception)
        {
            DiagnosticLog.Write($"Unable to parse appearance preferences: {exception.Message}");
            return new AppearancePreferences();
        }
        catch (UnauthorizedAccessException exception)
        {
            DiagnosticLog.Write($"Unable to read appearance preferences: {exception.Message}");
            return new AppearancePreferences();
        }
    }

    public void Save(AppearancePreferences preferences)
    {
        Directory.CreateDirectory(directoryPath);
        var temporaryPath = FilePath + ".tmp";
        File.WriteAllText(temporaryPath, Serialize(preferences));
        File.Move(temporaryPath, FilePath, true);
    }

    internal static string Serialize(AppearancePreferences preferences) =>
        JsonSerializer.Serialize(preferences, JsonOptions);

    internal static AppearancePreferences Deserialize(string json) =>
        JsonSerializer.Deserialize<AppearancePreferences>(json, JsonOptions) ?? new AppearancePreferences();
}
