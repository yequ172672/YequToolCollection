using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Reflection;

namespace YequToolCollection.UIHost;

public enum UpdateCheckStatus { NoRelease, UpToDate, Available }
public sealed record GitHubRelease(string Tag, Uri Url, string? Notes, DateTimeOffset? PublishedAt, bool Prerelease,
    GitHubReleaseAsset? Package, GitHubReleaseAsset? Checksum);
public sealed record GitHubReleaseAsset(Uri Url, long Size, string? Digest);
public sealed record UpdateCheckResult(UpdateCheckStatus Status, GitHubRelease? Release = null);

internal sealed class GitHubUpdateChecker(HttpClient client)
{
    private static readonly Assembly ProductAssembly = typeof(GitHubUpdateChecker).Assembly;
    internal const string Owner = "yequ172672";
    internal const string Repository = Owner + "/YequToolCollection";
    internal const string RepositoryUrl = "https://github.com/" + Repository;
    internal const string PackageName = "YequToolCollection-win-x64.zip";
    internal static string ProductName => "YequToolCollection";
    internal static string InstalledVersion =>
        ProductAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ??
        ProductAssembly.GetName().Version!.ToString(3);

    public async Task<UpdateCheckResult> CheckAsync(string installedVersion, bool includePrereleases = false,
        CancellationToken cancellationToken = default)
    {
        var installed = ReleaseVersion.Parse(installedVersion) ??
            throw new ArgumentException("Invalid installed version.", nameof(installedVersion));
        const string releases = "https://api.github.com/repos/" + Repository + "/releases";
        using var request = new HttpRequestMessage(HttpMethod.Get, releases + (includePrereleases ? "?per_page=100" : "/latest"));
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue(ProductName, InstalledVersion));
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.CacheControl = new() { NoCache = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead,
            deadline.Token).ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.NoContent)
            return new(UpdateCheckStatus.NoRelease);
        response.EnsureSuccessStatusCode();
        await response.Content.LoadIntoBufferAsync(8 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
        using var body = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
        IEnumerable<JsonElement> entries = includePrereleases ? body.RootElement.EnumerateArray() : [body.RootElement];
        GitHubRelease? best = null;
        ReleaseVersion? bestVersion = null;
        foreach (var entry in entries)
        {
            string? tag = Text(entry, "tag_name");
            if (tag is null || ReleaseVersion.Parse(tag) is not { } version || Flag(entry, "draft"))
                continue;
            bool isPrerelease = Flag(entry, "prerelease") || version.Pre.Length != 0;
            if ((!includePrereleases && isPrerelease) || (bestVersion is not null && version.CompareTo(bestVersion) <= 0))
                continue;
            DateTimeOffset? date = entry.TryGetProperty("published_at", out var published) &&
                published.ValueKind == JsonValueKind.String && published.TryGetDateTimeOffset(out var time) ? time : null;
            best = new(tag, new($"{RepositoryUrl}/releases/tag/{Uri.EscapeDataString(tag)}"),
                Text(entry, "body"), date, isPrerelease, Asset(entry, tag, PackageName),
                Asset(entry, tag, PackageName + ".sha256"));
            bestVersion = version;
        }
        if (bestVersion is null)
            return new(UpdateCheckStatus.NoRelease);
        return new(bestVersion.CompareTo(installed) > 0 ? UpdateCheckStatus.Available : UpdateCheckStatus.UpToDate, best);
    }

    internal static Uri DownloadUrl(string tag, string filename) =>
        new($"{RepositoryUrl}/releases/download/{Uri.EscapeDataString(tag)}/{filename}");

    private static GitHubReleaseAsset? Asset(JsonElement entry, string tag, string filename)
    {
        if (!entry.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) return null;
        var expectedUrl = DownloadUrl(tag, filename);
        foreach (var asset in assets.EnumerateArray())
        {
            if (Text(asset, "name") != filename || Text(asset, "state") != "uploaded" ||
                !Uri.TryCreate(Text(asset, "browser_download_url"), UriKind.Absolute, out var url) || url != expectedUrl ||
                !asset.TryGetProperty("size", out var size) || !size.TryGetInt64(out var bytes) || bytes <= 0)
                continue;
            return new(expectedUrl, bytes, Text(asset, "digest"));
        }
        return null;
    }

    internal static bool SameVersion(string first, string second) =>
        ReleaseVersion.Parse(first) is { } version && ReleaseVersion.Parse(second) is { } other &&
        version.CompareTo(other) == 0;

    private static string? Text(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static bool Flag(JsonElement json, string name) =>
        json.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.True;

    private sealed record ReleaseVersion(Version Number, string[] Pre) : IComparable<ReleaseVersion>
    {
        public static ReleaseVersion? Parse(string source)
        {
            var tag = source.Trim();
            if (tag.StartsWith('v') || tag.StartsWith('V'))
                tag = tag[1..];
            var parts = tag.Split('+', 2)[0].Split('-', 2);
            if (!Version.TryParse(parts[0], out var core))
                return null;
            string[] pre = parts.Length == 1 ? [] : parts[1].Split('.');
            if (pre.Any(part => part.Length == 0 || part.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-')))
                return null;
            return new(new(core.Major, core.Minor, Math.Max(0, core.Build), Math.Max(0, core.Revision)), pre);
        }

        public int CompareTo(ReleaseVersion? other)
        {
            if (other is null) return 1;
            int release = Number.CompareTo(other.Number);
            if (release != 0) return release;
            if (Pre.Length == 0 || other.Pre.Length == 0)
                return (Pre.Length == 0).CompareTo(other.Pre.Length == 0);
            for (int index = 0; index < Math.Min(Pre.Length, other.Pre.Length); index++)
            {
                string left = Pre[index], right = other.Pre[index];
                bool ln = left.All(char.IsAsciiDigit), rn = right.All(char.IsAsciiDigit);
                int result = ln && rn ? left.Length.CompareTo(right.Length) : ln.CompareTo(rn) * -1;
                if (result == 0)
                    result = string.CompareOrdinal(left, right);
                if (result != 0)
                    return result;
            }
            return Pre.Length.CompareTo(other.Pre.Length);
        }
    }
}
