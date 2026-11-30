using System.IO;
using System.Text.Json;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Navigation;

public sealed class NavigationPreferencesStore(string directoryPath)
{
    private readonly string FilePath = Path.Combine(directoryPath, "navigation.json");


    public NavigationPreferences Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? Deserialize(File.ReadAllText(FilePath))
                : new NavigationPreferences();
        }
        catch (IOException exception)
        {
            DiagnosticLog.Write($"Unable to load navigation preferences: {exception.Message}");
            return new NavigationPreferences();
        }
        catch (JsonException exception)
        {
            DiagnosticLog.Write($"Unable to parse navigation preferences: {exception.Message}");
            return new NavigationPreferences();
        }
        catch (UnauthorizedAccessException exception)
        {
            DiagnosticLog.Write($"Unable to read navigation preferences: {exception.Message}");
            return new NavigationPreferences();
        }
    }

    public void Save(NavigationPreferences preferences)
    {
        try
        {
            Directory.CreateDirectory(directoryPath);
            var temporaryPath = FilePath + ".tmp";
            File.WriteAllText(temporaryPath, Serialize(preferences));
            File.Move(temporaryPath, FilePath, true);
        }
        catch (IOException exception)
        {
            DiagnosticLog.Write($"Unable to save navigation preferences: {exception.Message}");
        }
        catch (UnauthorizedAccessException exception)
        {
            DiagnosticLog.Write($"Unable to write navigation preferences: {exception.Message}");
        }
    }

    internal static string Serialize(NavigationPreferences preferences) =>
        JsonSerializer.Serialize(preferences, new JsonSerializerOptions { WriteIndented = true });

    internal static NavigationPreferences Deserialize(string json) =>
        JsonSerializer.Deserialize<NavigationPreferences>(json) ?? new NavigationPreferences();
}
