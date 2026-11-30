using System.Net;
using System.Net.Http;
using YequToolCollection.UIHost;
using Xunit;

namespace YequToolCollection.Tests;

public sealed class GitHubUpdateCheckerTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("owner", " ")]
    public async Task Placeholder_update_repository_makes_no_request(string owner, string repository)
    {
        using var http = new HttpClient(new FixtureHttp((_, _) => throw new InvalidOperationException("Unexpected network request.")));
        var checker = new GitHubUpdateChecker(http);
        Assert.Equal(UpdateCheckStatus.Unconfigured, (await checker.CheckAsync("1.0", new(owner, repository))).Status);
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
                case "/repos/example/empty/releases/latest":
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
                case "/repos/example/app/releases/latest":
                    return Task.FromResult(Json("""
                        {"tag_name":"v2.0.0","draft":false,"prerelease":false,"body":"Release notes","published_at":"2026-01-01T00:00:00Z"}
                        """));
                default:
                    Assert.Equal("/repos/example/app/releases?per_page=100", request.RequestUri.PathAndQuery);
                    return Task.FromResult(Json("""
                        [{"tag_name":"v9.0.0","draft":true},{"tag_name":"v2.1.0-beta.2","prerelease":true},
                         {"tag_name":"v2.1.0-beta.10","prerelease":true},{"tag_name":"not-a-version"}]
                        """));
            }
        }));
        var checker = new GitHubUpdateChecker(http);
        Assert.Equal(UpdateCheckStatus.NoRelease, (await checker.CheckAsync("1.0", new("example", "empty"))).Status);
        var stable = await checker.CheckAsync("2.0.0-rc.1", new("example", "app"));
        Assert.Equal(UpdateCheckStatus.Available, stable.Status);
        Assert.Equal("Release notes", stable.Release!.Notes);
        Assert.Equal("https://github.com/example/app/releases/tag/v2.0.0", stable.Release.Url.AbsoluteUri);
        Assert.Equal(UpdateCheckStatus.UpToDate, (await checker.CheckAsync("2.0.0+local", new("example", "app"))).Status);
        var beta = await checker.CheckAsync("2.1.0-beta.9", new("example", "app", true));
        Assert.Equal(UpdateCheckStatus.Available, beta.Status);
        Assert.Equal("v2.1.0-beta.10", beta.Release!.Tag);
        await Assert.ThrowsAsync<ArgumentException>(() => checker.CheckAsync("1.0", new("example", "../another")));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
}

internal sealed class FixtureHttp(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        respond(request, cancellationToken);
}
