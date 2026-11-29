using System.IO;
using System.Text.Json;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Applications;

internal sealed class AppVisibilityStore(string directoryPath)
{
    private readonly string FilePath = Path.Combine(directoryPath, "hidden-apps.json");

    public HashSet<string> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            return new HashSet<string>(
                JsonSerializer.Deserialize<string[]>(File.ReadAllText(FilePath)) ?? [],
                StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception exception) when (exception is IOException or JsonException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Unable to load hidden applications: {exception.Message}");
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public void Hide(string identity)
    {
        var identities = Load();
        if (identities.Add(identity))
        {
            Save(identities);
        }
    }

    public void Show(string identity)
    {
        var identities = Load();
        if (identities.Remove(identity))
        {
            Save(identities);
        }
    }

    private void Save(IEnumerable<string> identities)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temporaryPath = FilePath + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(identities.Order(), new JsonSerializerOptions
            {
                WriteIndented = true,
            }));
            File.Move(temporaryPath, FilePath, true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            DiagnosticLog.Write($"Unable to save hidden applications: {exception.Message}");
        }
    }
}