using System.IO;
using System.Text.Json;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.Applications;

internal sealed record RecentUsage(string Identity, DateTimeOffset LastLaunchedUtc);

internal sealed class RecentUsageStore(string directory)
{
    private const int Capacity = 50;
    private readonly string path = Path.Combine(directory, "recent-usage.json");
    private readonly object gate = new();

    internal IReadOnlyList<RecentUsage> Load()
    {
        lock (gate)
        {
            try
            {
                return Read();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                DiagnosticLog.Write($"Unable to load recent Start Menu usage: {error.Message}");
                return [];
            }
        }
    }

    internal void Record(string identity, DateTimeOffset launchedAt)
    {
        lock (gate)
        {
            var entries = Read().Prepend(new RecentUsage(identity, launchedAt.ToUniversalTime()))
                .OrderByDescending(entry => entry.LastLaunchedUtc)
                .DistinctBy(entry => entry.Identity, StringComparer.OrdinalIgnoreCase)
                .Take(Capacity)
                .ToArray();
            Save(entries);
        }
    }

    internal void Clear()
    {
        lock (gate) Save([]);
    }

    private IReadOnlyList<RecentUsage> Read()
    {
        try
        {
            return JsonSerializer.Deserialize<RecentUsage[]>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (JsonException error)
        {
            DiagnosticLog.Write($"Unable to parse recent Start Menu usage: {error.Message}");
            return [];
        }
    }

    private void Save(RecentUsage[] entries)
    {
        Directory.CreateDirectory(directory);
        var temporaryPath = path + ".tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(entries));
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
