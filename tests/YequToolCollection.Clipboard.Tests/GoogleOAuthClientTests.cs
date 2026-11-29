using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Web;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class GoogleOAuthClientTests
{
    [Fact]
    public void Pkce_uses_the_RFC_7636_S256_vector()
    {
        Assert.Equal("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM",
            GoogleOAuthClient.Challenge("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk"));
    }

    [Fact]
    public async Task Browser_loopback_rejects_bad_state_and_refreshes_DPAPI_session_after_restart()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            [GoogleOAuthClient.ClientIdKey] = "test-client", [GoogleOAuthClient.ClientSecretKey] = "test-secret"
        });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var browser = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        string? verifier = null;
        string? callback = null;
        int exchanges = 0, refreshes = 0;
        using var api = new HttpClient(new FixtureHttp(async (request, ct) =>
        {
            if (request.RequestUri!.Host == "openidconnect.googleapis.com")
            {
                Assert.Equal("Bearer first-access", request.Headers.Authorization?.ToString());
                Assert.Equal("/v1/userinfo", request.RequestUri.AbsolutePath);
                return Json(new { sub = "google-subject", email = "clip@example.test", name = "Clip User" });
            }
            Assert.Equal("https://oauth2.googleapis.com/token", request.RequestUri.AbsoluteUri);
            var fields = HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("test-client", fields["client_id"]);
            Assert.Equal("test-secret", fields["client_secret"]);
            if (fields["grant_type"] == "authorization_code")
            {
                exchanges++;
                Assert.Equal("right+code", fields["code"]);
                verifier = fields["code_verifier"];
                callback = fields["redirect_uri"];
                return Grant("first-access", "first-refresh");
            }
            Assert.Equal("refresh_token", fields["grant_type"]);
            refreshes++;
            Assert.Equal(refreshes == 1 ? "first-refresh" : "rotated-refresh", fields["refresh_token"]);
            return refreshes switch
            {
                1 => Grant("second-access", "rotated-refresh"),
                2 => Grant("third-access", null),
                _ => Json(new { error = "invalid_grant" }, HttpStatusCode.BadRequest)
            };
        }));
        var oauth = new GoogleOAuthClient(storage.Settings, api, url => browser.SetResult(url), fixture.Clock);
        var login = oauth.SignInAsync(token);
        Uri authorize = await browser.Task.WaitAsync(token);
        Assert.Equal("https://accounts.google.com/o/oauth2/v2/auth", authorize.GetLeftPart(UriPartial.Path));
        var query = HttpUtility.ParseQueryString(authorize.Query);
        Assert.Equal("code", query["response_type"]);
        Assert.Equal("offline", query["access_type"]);
        Assert.Equal("S256", query["code_challenge_method"]);
        Assert.Equal(GoogleOAuthClient.Scopes, query["scope"]);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", query["state"]!);
        var redirect = new Uri(query["redirect_uri"]!);
        Assert.Equal(("http", "127.0.0.1", "/"), (redirect.Scheme, redirect.Host, redirect.AbsolutePath));
        Assert.True(redirect.Port > 0);
        using var local = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        using var rejected = await local.GetAsync(redirect + "?code=bad&state=invalid", token);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        using var duplicate = await local.GetAsync(redirect + "?code=bad&state=" + query["state"] + "&state=again", token);
        Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
        Assert.Equal(0, exchanges);
        using var accepted = await local.GetAsync(redirect + "?code=right%2Bcode&state=" + query["state"], token);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(new GoogleAccount("clip@example.test", "Clip User"), await login);
        Assert.Equal(1, exchanges);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", verifier!);
        Assert.Equal(query["code_challenge"], GoogleOAuthClient.Challenge(verifier!));
        Assert.Equal(redirect.AbsoluteUri, callback);
        foreach (string key in new[] { GoogleOAuthClient.ClientSecretKey, GoogleOAuthClient.SessionKey })
            Assert.StartsWith("dpapi:", fixture.Scalar<string>("SELECT value FROM settings WHERE key=$key", ("$key", key)));

        var restored = new GoogleOAuthClient(storage.Settings, api, _ => throw new InvalidOperationException(), fixture.Clock);
        await restored.RestoreAsync(token);
        Assert.Equal("clip@example.test", restored.AccountFor("test-client")?.Email);
        Assert.Null(restored.AccountFor("other-client"));
        Assert.Equal("first-access", await restored.GetAccessTokenAsync(token));
        fixture.Clock.UnixTimeMilliseconds += 3_600_000;
        Assert.Equal("second-access", await restored.GetAccessTokenAsync(token));
        fixture.Clock.UnixTimeMilliseconds += 3_600_000;
        Assert.Equal("third-access", await restored.GetAccessTokenAsync(token));
        fixture.Clock.UnixTimeMilliseconds += 3_600_000;
        Assert.Equal(GoogleOAuthError.SignInRequired,
            (await Assert.ThrowsAsync<GoogleOAuthException>(() => restored.GetAccessTokenAsync(token))).Error);
        Assert.Null(restored.AccountFor("test-client"));
        Assert.Null((await storage.Settings.LoadAsync(token)).Get(GoogleOAuthClient.SessionKey));

        fixture.Execute("INSERT INTO settings(key,value) VALUES('google_oauth_session','dpapi:unreadable')");
        await restored.SignOutAsync(token);
        Assert.Equal(0L, fixture.Scalar<long>("SELECT count(*) FROM settings WHERE key='google_oauth_session'"));
    }

    [Fact]
    public async Task Valid_loopback_denial_never_exchanges_a_code()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        await storage.Settings.SaveAsync(new Dictionary<string, string> { [GoogleOAuthClient.ClientIdKey] = "test-client" });
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var browser = new TaskCompletionSource<Uri>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var api = new HttpClient(new FixtureHttp((_, _) => throw new InvalidOperationException("Unexpected Google request.")));
        using var local = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var login = new GoogleOAuthClient(storage.Settings, api, uri => browser.SetResult(uri)).SignInAsync(timeout.Token);
        var query = HttpUtility.ParseQueryString((await browser.Task.WaitAsync(timeout.Token)).Query);
        using var response = await local.GetAsync(query["redirect_uri"] + "?error=access_denied&state=" + query["state"], timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(GoogleOAuthError.AccessDenied, (await Assert.ThrowsAsync<GoogleOAuthException>(() => login)).Error);
    }

    internal static HttpResponseMessage Grant(string access, string? refresh) => Json(new
    {
        access_token = access, refresh_token = refresh, expires_in = 3600, token_type = "Bearer", scope = GoogleOAuthClient.Scopes
    });

    internal static HttpResponseMessage Json<T>(T body, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = JsonContent.Create(body) };
}
