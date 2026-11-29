using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Reflection;

namespace YequToolCollection.Host;

public enum UpdateCheckStatus { Unconfigured, NoRelease, UpToDate, Available }
public sealed record GitHubRelease(string Tag, Uri Url, string? Notes, DateTimeOffset? PublishedAt, bool Prerelease);
public sealed record UpdateCheckResult(UpdateCheckStatus Status, GitHubRelease? Release = null);
public sealed record GitHubUpdateRepository(string Owner = "", string Repository = "", bool IncludePrereleases = false);

internal sealed class GitHubUpdateChecker(HttpClient client)
{
    private static readonly Assembly ProductAssembly = typeof(GitHubUpdateChecker).Assembly;
    internal static string ProductName => ProductAssembly.GetName().Name!;
    internal static string InstalledVersion =>
        ProductAssembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0] ??
        ProductAssembly.GetName().Version!.ToString(3);

    public async Task<UpdateCheckResult> CheckAsync(string installedVersion, GitHubUpdateRepository? repository = null,
        CancellationToken cancellationToken = default)
    {
        string owner = repository?.Owner.Trim() ?? "";
        string repo = repository?.Repository.Trim() ?? "";
        if (owner.Length == 0 || repo.Length == 0)
            return new(UpdateCheckStatus.Unconfigured);
        if (owner.Length > 39 || repo.Length > 100 || repo is "." or ".." ||
            owner.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch != '-') ||
            repo.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_' or '.')))
            throw new ArgumentException("Invalid GitHub repository coordinates.", nameof(repository));
        var installed = ReleaseVersion.Parse(installedVersion) ??
            throw new ArgumentException("Invalid installed version.", nameof(installedVersion));
        bool includePrereleases = repository!.IncludePrereleases;
        string releases = $"https://api.github.com/repos/{owner}/{repo}/releases";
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
            best = new(tag, new($"https://github.com/{owner}/{repo}/releases/tag/{Uri.EscapeDataString(tag)}"),
                Text(entry, "body"), date, isPrerelease);
            bestVersion = version;
        }
        if (bestVersion is null)
            return new(UpdateCheckStatus.NoRelease);
        return new(bestVersion.CompareTo(installed) > 0 ? UpdateCheckStatus.Available : UpdateCheckStatus.UpToDate, best);
    }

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
