using System.Net;
using System.Net.Http;
using YequToolCollection.UIHost;
using Xunit;

namespace YequToolCollection.Tests;

public sealed class GitHubUpdateCheckerTests
{
    [Fact]
    public async Task Missing_public_release_is_reported()
    {
        using var http = new HttpClient(new FixtureHttp((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound))));
        var checker = new GitHubUpdateChecker(http);
        Assert.Equal(UpdateCheckStatus.NoRelease, (await checker.CheckAsync("1.0")).Status);
    }

    [Fact]
    public async Task Update_checker_handles_empty_repository_and_compares_release_versions()
    {
        using var http = new HttpClient(new FixtureHttp((request, _) =>
        {
            Assert.Equal("api.github.com", request.RequestUri!.Host);
            Assert.Equal("YequToolCollection", request.Headers.UserAgent.Single().Product!.Name);
            switch (request.RequestUri.AbsolutePath)
            {
                case "/repos/yequ172672/YequToolCollection/releases/latest":
                    return Task.FromResult(Json("""
                        {"tag_name":"v2.0.0","draft":false,"prerelease":false,"body":"Release notes","published_at":"2026-01-01T00:00:00Z",
                         "assets":[{"name":"YequToolCollection-win-x64.zip","state":"uploaded","size":100,"browser_download_url":"https://example.org/package.zip"},
                                   {"name":"YequToolCollection-win-x64.zip","state":"uploaded","size":500,"digest":"sha256:sample","browser_download_url":"https://github.com/yequ172672/YequToolCollection/releases/download/v2.0.0/YequToolCollection-win-x64.zip"},
                                   {"name":"YequToolCollection-win-x64.zip.sha256","state":"uploaded","size":64,"browser_download_url":"https://github.com/yequ172672/YequToolCollection/releases/download/v2.0.0/YequToolCollection-win-x64.zip.sha256"}]}
                        """));
                default:
                    Assert.Equal("/repos/yequ172672/YequToolCollection/releases?per_page=100", request.RequestUri.PathAndQuery);
                    return Task.FromResult(Json("""
                        [{"tag_name":"v9.0.0","draft":true},{"tag_name":"v2.1.0-beta.2","prerelease":true},
                         {"tag_name":"v2.1.0-beta.10","prerelease":true},{"tag_name":"not-a-version"}]
                        """));
            }
        }));
        var checker = new GitHubUpdateChecker(http);
        var stable = await checker.CheckAsync("2.0.0-rc.1");
        Assert.Equal(UpdateCheckStatus.Available, stable.Status);
        Assert.Equal("Release notes", stable.Release!.Notes);
        Assert.Equal(GitHubUpdateChecker.RepositoryUrl + "/releases/tag/v2.0.0", stable.Release.Url.AbsoluteUri);
        Assert.Equal(500, stable.Release.Package!.Size);
        Assert.Equal("sha256:sample", stable.Release.Package.Digest);
        Assert.Equal(64, stable.Release.Checksum!.Size);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await checker.CheckAsync("2.0.0+local")).Status);
        var beta = await checker.CheckAsync("2.1.0-beta.9", includePrereleases: true);
        Assert.Equal(UpdateCheckStatus.Available, beta.Status);
        Assert.Equal("v2.1.0-beta.10", beta.Release!.Tag);
        Assert.Null(beta.Release.Package);
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
}

internal sealed class FixtureHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        respond(request, cancellationToken);
}
