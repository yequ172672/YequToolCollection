using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record GoogleAccount(string Email, string? Name);
public enum GoogleOAuthError { ClientIdRequired, SignInRequired, AccessDenied, TimedOut, RequestFailed }
public sealed class GoogleOAuthException(GoogleOAuthError error, string message) : InvalidOperationException(message)
{
    public GoogleOAuthError Error { get; } = error;
}

public sealed class GoogleOAuthClient(SqliteSettingsStore settings, HttpClient? client = null,
    Action<Uri>? openBrowser = null, IClock? clock = null)
{
    public const string ClientIdKey = "google_oauth_client_id";
    public const string ClientSecretKey = "google_oauth_client_secret";
    internal const string SessionKey = "google_oauth_session";
    internal const string Scopes = "openid email profile https://www.googleapis.com/auth/drive.appdata";
    private const string AuthorizeEndpoint = "https://accounts.google.com/o/oauth2/v2/auth";
    private const string TokenEndpoint = "https://oauth2.googleapis.com/token";
    private const string ProfileEndpoint = "https://openidconnect.googleapis.com/v1/userinfo";
    private static readonly HttpClient DefaultClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });
    private readonly SemaphoreSlim gate = new(1);
    private readonly IClock time = clock ?? new SystemClock();
    private readonly HttpClient http = client ?? DefaultClient;
    private Session? current;

    public GoogleAccount? AccountFor(string? clientId)
    {
        var session = Volatile.Read(ref current);
        return session is not null && session.ClientId == clientId?.Trim() ? session.Account : null;
    }

    public async Task RestoreAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { Volatile.Write(ref current, ReadSession(await settings.LoadAsync(token).ConfigureAwait(false))); }
        finally { gate.Release(); }
    }

    public async Task<GoogleAccount> SignInAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var configuration = await settings.LoadAsync(token).ConfigureAwait(false);
            string id = RequireClientId(configuration);
            var credentials = Credentials.Read(configuration, id);
            string verifier = RandomUrlToken();
            string state = RandomUrlToken();
            string code;
            Uri redirect;
            using (var callback = GoogleOAuthLoopback.Start())
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(token))
            {
                deadline.CancelAfter(TimeSpan.FromMinutes(2));
                redirect = callback.RedirectUri;
                var url = new Uri(AuthorizeEndpoint + "?" + Query(new()
                {
                    ["client_id"] = id, ["response_type"] = "code", ["redirect_uri"] = redirect.AbsoluteUri,
                    ["scope"] = Scopes, ["code_challenge"] = Challenge(verifier), ["code_challenge_method"] = "S256",
                    ["access_type"] = "offline", ["prompt"] = "consent select_account", ["state"] = state
                }));
                (openBrowser ?? OpenBrowser)(url);
                try { code = await callback.WaitForCodeAsync(state, deadline.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    throw new GoogleOAuthException(GoogleOAuthError.TimedOut, "The Google sign-in callback timed out.");
                }
            }

            var grant = await ExchangeAsync(credentials, new()
            {
                ["grant_type"] = "authorization_code", ["code"] = code, ["code_verifier"] = verifier,
                ["redirect_uri"] = redirect.AbsoluteUri
            }, token).ConfigureAwait(false);
            using var request = new HttpRequestMessage(HttpMethod.Get, ProfileEndpoint);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", grant.AccessToken);
            using var response = await http.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var profile = await response.Content.ReadFromJsonAsync<Profile>(cancellationToken: token).ConfigureAwait(false);
            if (profile is null || string.IsNullOrWhiteSpace(profile.Sub) || string.IsNullOrWhiteSpace(profile.Email) ||
                string.IsNullOrWhiteSpace(grant.RefreshToken))
                throw new GoogleOAuthException(GoogleOAuthError.RequestFailed, "Google did not return an account and offline grant.");

            var account = new GoogleAccount(profile.Email, profile.Name);
            await SaveAsync(new(id, profile.Sub, account, grant.AccessToken!, grant.RefreshToken, ExpiresAt(grant)), token)
                .ConfigureAwait(false);
            return account;
        }
        finally { gate.Release(); }
    }

    public async Task SignOutAsync(CancellationToken token = default)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try { await ClearAsync(token).ConfigureAwait(false); }
        finally { gate.Release(); }
    }

    public Task<string> GetAccessTokenAsync(CancellationToken token = default) =>
        WithSessionAsync((_, session, ct) => session.GetAccessTokenAsync(ct), token);

    // A Drive cycle holds this lease so sign-in and sign-out cannot switch accounts midway through it.
    internal async Task<T> WithSessionAsync<T>(Func<AppSettings, DriveSession, CancellationToken, Task<T>> action,
        CancellationToken token)
    {
        await gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var configuration = await settings.LoadAsync(token).ConfigureAwait(false);
            string id = RequireClientId(configuration);
            var session = ReadSession(configuration);
            Volatile.Write(ref current, session);
            if (session is null || session.ClientId != id)
                throw new GoogleOAuthException(GoogleOAuthError.SignInRequired, "Sign in to Google with this desktop client.");
            return await action(configuration, new(this, Credentials.Read(configuration, id), session), token)
                .ConfigureAwait(false);
        }
        finally { gate.Release(); }
    }

    internal sealed class DriveSession(GoogleOAuthClient owner, Credentials credentials, Session session)
    {
        private Session active = session;
        internal string Subject => active.Subject;
        internal string ClientId => active.ClientId;

        internal async Task<string> GetAccessTokenAsync(CancellationToken token, bool forceRefresh = false)
        {
            if (!forceRefresh && active.ExpiresAt - owner.time.UnixTimeMilliseconds > 60_000)
                return active.AccessToken;

            var grant = await owner.ExchangeAsync(credentials, new()
            {
                ["grant_type"] = "refresh_token", ["refresh_token"] = active.RefreshToken
            }, token).ConfigureAwait(false);
            var refreshed = active with
            {
                AccessToken = grant.AccessToken!, ExpiresAt = owner.ExpiresAt(grant),
                RefreshToken = string.IsNullOrWhiteSpace(grant.RefreshToken) ? active.RefreshToken : grant.RefreshToken
            };
            await owner.SaveAsync(refreshed, token).ConfigureAwait(false);
            active = refreshed;
            return active.AccessToken;
        }
    }

    private async Task<Grant> ExchangeAsync(Credentials credentials, Dictionary<string, string> fields, CancellationToken token)
    {
        fields.Add("client_id", credentials.Id);
        if (credentials.Secret.Length != 0)
            fields.Add("client_secret", credentials.Secret);
        using var form = new FormUrlEncodedContent(fields);
        using var response = await http.PostAsync(TokenEndpoint, form, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            if (response.StatusCode == HttpStatusCode.BadRequest && fields["grant_type"] == "refresh_token" &&
                (await response.Content.ReadFromJsonAsync<Grant>(cancellationToken: token).ConfigureAwait(false))?.Error == "invalid_grant")
            {
                await ClearAsync(token).ConfigureAwait(false);
                throw new GoogleOAuthException(GoogleOAuthError.SignInRequired, "The Google grant expired or was revoked.");
            }
            response.EnsureSuccessStatusCode();
        }
        var grant = await response.Content.ReadFromJsonAsync<Grant>(cancellationToken: token).ConfigureAwait(false);
        if (grant is null || string.IsNullOrWhiteSpace(grant.AccessToken) || grant.ExpiresIn <= 0 ||
            !string.Equals(grant.TokenType, "Bearer", StringComparison.OrdinalIgnoreCase) ||
            grant.Scope is { } scope && !scope.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Contains("https://www.googleapis.com/auth/drive.appdata", StringComparer.Ordinal))
            throw new GoogleOAuthException(GoogleOAuthError.RequestFailed, "Google did not grant Drive application data access.");
        return grant;
    }

    private long ExpiresAt(Grant grant) => time.UnixTimeMilliseconds + grant.ExpiresIn * 1000L;
    private async Task SaveAsync(Session session, CancellationToken token)
    {
        await settings.SaveAsync(new Dictionary<string, string> { [SessionKey] = JsonSerializer.Serialize(session) }, token)
            .ConfigureAwait(false);
        Volatile.Write(ref current, session);
    }

    private async Task ClearAsync(CancellationToken token)
    {
        await settings.ClearGoogleSessionAsync(token).ConfigureAwait(false);
        Volatile.Write(ref current, null);
    }

    private static Session? ReadSession(AppSettings configuration)
    {
        if (configuration.Get(SessionKey) is not { Length: > 0 } stored)
            return null;
        try
        {
            var session = JsonSerializer.Deserialize<Session>(stored);
            return session is { ClientId.Length: > 0, Subject.Length: > 0, Account.Email.Length: > 0,
                AccessToken.Length: > 0, RefreshToken.Length: > 0 } ? session : null;
        }
        catch (JsonException) { return null; }
    }

    private static string RequireClientId(AppSettings configuration) =>
        configuration.Get(ClientIdKey)?.Trim() is { Length: > 0 } id ? id :
            throw new GoogleOAuthException(GoogleOAuthError.ClientIdRequired, "Enter a Google desktop OAuth client ID.");

    internal static string Challenge(string verifier) => Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
    private static string RandomUrlToken() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    internal static string Query(Dictionary<string, string> fields) => string.Join("&", fields.Select(field =>
        Uri.EscapeDataString(field.Key) + "=" + Uri.EscapeDataString(field.Value)));

    private static void OpenBrowser(Uri url) =>
        Process.Start(new ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true })?.Dispose();

    internal sealed record Credentials(string Id, string Secret)
    {
        internal static Credentials Read(AppSettings configuration, string id) =>
            configuration.UnavailableKeys.Contains(ClientSecretKey)
                ? throw new InvalidDataException("The stored Google client secret is unavailable.")
                : new(id, configuration.Get(ClientSecretKey)?.Trim() ?? "");
    }

    internal sealed record Session(string ClientId, string Subject, GoogleAccount Account, string AccessToken,
        string RefreshToken, long ExpiresAt);
    private sealed record Profile(string Sub, string Email, string? Name);
    private sealed record Grant([property: JsonPropertyName("access_token")] string? AccessToken,
        [property: JsonPropertyName("refresh_token")] string? RefreshToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn,
        [property: JsonPropertyName("token_type")] string? TokenType, string? Scope, string? Error);
}
