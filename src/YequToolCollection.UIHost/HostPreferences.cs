using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal sealed record HostPreferences(ThemeMode Theme = ThemeMode.System, string? Language = null,
    GitHubUpdateRepository? UpdateRepository = null)
{
    public string[] PausedModules { get; init; } = [];

    public bool IsPaused(string id) => PausedModules.Contains(id, StringComparer.OrdinalIgnoreCase);

    public HostPreferences WithPause(string id, bool paused)
    {
        var modules = PausedModules.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (paused) modules.Add(id);
        else modules.Remove(id);
        return this with { PausedModules = modules.Order(StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() }
    };

    public static HostPreferences Load(string directory)
    {
        var path = Path.Combine(directory, "host.json");
        return File.Exists(path) ? JsonSerializer.Deserialize<HostPreferences>(File.ReadAllText(path), Options)
            ?? throw new InvalidDataException("Invalid host settings.") : new();
    }

    public void Save(string directory)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, "host.json");
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(this, Options));
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
