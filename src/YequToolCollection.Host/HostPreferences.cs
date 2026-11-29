using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Contracts;

namespace YequToolCollection.Host;

internal enum StartupMode { Disabled, Run, ScheduledTask }

internal sealed record HostPreferences(ThemeMode Theme = ThemeMode.System, string? Language = null,
    GitHubUpdateRepository? UpdateRepository = null)
{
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
