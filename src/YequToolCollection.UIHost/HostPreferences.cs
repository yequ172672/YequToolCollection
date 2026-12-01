using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal sealed record HostPreferences(ThemeMode Theme = ThemeMode.System, string? Language = null)
{
    internal const int DefaultUpdateIntervalHours = 4;
    internal const int MaximumUpdateIntervalHours = 168;
    public bool IncludePrereleases { get; init; }
    public int UpdateIntervalHours { get; init; } = DefaultUpdateIntervalHours;
    public bool IdleAutoUpdate { get; init; }
    internal int EffectiveUpdateIntervalHours => UpdateIntervalHours is >= 1 and <= MaximumUpdateIntervalHours
        ? UpdateIntervalHours : DefaultUpdateIntervalHours;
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
        if (!File.Exists(path)) return new();
        using var json = JsonDocument.Parse(File.ReadAllText(path));
        var settings = json.RootElement.Deserialize<HostPreferences>(Options)
            ?? throw new InvalidDataException("Invalid host settings.");
        if (!json.RootElement.TryGetProperty(nameof(IncludePrereleases), out _) &&
            json.RootElement.TryGetProperty("UpdateRepository", out var old) && old.ValueKind == JsonValueKind.Object &&
            old.TryGetProperty(nameof(IncludePrereleases), out var preview) && preview.ValueKind == JsonValueKind.True)
            settings = settings with { IncludePrereleases = true };
        return settings;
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
