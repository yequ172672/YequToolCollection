using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.Yanzi.Extensions;

namespace YequToolCollection.Features.Yanzi.Settings;

public sealed class YanziSettingsStore(string profileDirectory)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public string SettingsPath { get; } = Path.Combine(ProfilePaths.YanziRoot(profileDirectory), "settings.json");

    public async Task<YanziSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!ProfilePaths.RejectLinks(SettingsPath))
            return new YanziSettings().Normalize();

        await using var stream = new FileStream(SettingsPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var settings = await JsonSerializer.DeserializeAsync<YanziSettings>(stream, Json, cancellationToken)
            .ConfigureAwait(false);
        return (settings ?? new YanziSettings()).Normalize();
    }

    public Task SaveAsync(YanziSettings settings, CancellationToken cancellationToken = default) =>
        ProfilePaths.WriteAtomicAsync(SettingsPath, JsonSerializer.Serialize(settings.Normalize(), Json), cancellationToken);
}
