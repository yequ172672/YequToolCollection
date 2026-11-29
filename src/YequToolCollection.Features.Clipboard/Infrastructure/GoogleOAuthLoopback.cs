using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Web;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed class GoogleOAuthLoopback(Uri redirect, HttpListener? http, TcpListener? tcp) : IDisposable
{
    internal Uri RedirectUri { get; } = redirect;
    private static readonly byte[] Received = "Google authorization response received. Return to ClipboardPlus to continue."u8.ToArray();
    private static readonly byte[] Invalid = "This is not the expected ClipboardPlus sign-in response."u8.ToArray();

    internal static GoogleOAuthLoopback Start()
    {
        var socket = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
        socket.Start();
        Uri redirect = new UriBuilder("http", "127.0.0.1", ((IPEndPoint)socket.LocalEndpoint).Port).Uri;
        socket.Stop();

        var listener = new HttpListener();
        listener.Prefixes.Add(redirect.AbsoluteUri);
        try
        {
            listener.Start();
            return new(redirect, listener, null);
        }
        catch (HttpListenerException)
        {
            listener.Close();
            // HTTP.sys can reject URL registration on restricted Windows accounts.
            // The fallback binds only to the chosen loopback interface and needs no URL ACL.
            socket.Start();
            redirect = new UriBuilder("http", "127.0.0.1", ((IPEndPoint)socket.LocalEndpoint).Port).Uri;
            return new(redirect, null, socket);
        }
    }

    internal async Task<string> WaitForCodeAsync(string expectedState, CancellationToken token)
    {
        while (true)
        {
            var result = http is not null
                ? await ReadHttpAsync(expectedState, token).ConfigureAwait(false)
                : await ReadSocketAsync(expectedState, token).ConfigureAwait(false);
            if (result.Denied)
                throw new GoogleOAuthException(GoogleOAuthError.AccessDenied, "Google sign-in was declined.");
            if (result.Code is { } code)
                return code;
        }
    }

    private async Task<Callback> ReadHttpAsync(string state, CancellationToken token)
    {
        var context = await http!.GetContextAsync().WaitAsync(token).ConfigureAwait(false);
        using var response = context.Response;
        var url = context.Request.Url;
        var result = Validate(context.Request.HttpMethod, url?.AbsolutePath, url?.Authority, url?.Query, state);
        byte[] body = result.Accepted ? Received : Invalid;
        response.StatusCode = result.Accepted ? 200 : 400;
        response.ContentType = "text/plain; charset=utf-8";
        response.ContentLength64 = body.Length;
        response.KeepAlive = false;
        response.Headers["Cache-Control"] = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        try { await response.OutputStream.WriteAsync(body, token).ConfigureAwait(false); }
        catch (HttpListenerException) { }
        return result;
    }

    private async Task<Callback> ReadSocketAsync(string state, CancellationToken token)
    {
        using var socket = await tcp!.AcceptTcpClientAsync(token).ConfigureAwait(false);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var stream = socket.GetStream();
        Callback result;
        try
        {
            var request = await LanHttpRequest.ReadAsync(stream, timeout.Token).ConfigureAwait(false);
            result = Validate(request.Method, request.Path, request.Header("Host"), request.Query, state);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is IOException or InvalidDataException or OperationCanceledException)
        {
            return default;
        }
        try
        {
            await LanHttpResponse.WriteAsync(stream, result.Accepted ? "200 OK" : "400 Bad Request",
                result.Accepted ? Received : Invalid, timeout.Token, "text/plain; charset=utf-8").ConfigureAwait(false);
        }
        catch (Exception error) when (!token.IsCancellationRequested && error is IOException or OperationCanceledException) { }
        return result;
    }

    private Callback Validate(string method, string? path, string? host, string? query, string expectedState)
    {
        if (method != "GET" || path != "/" || host != RedirectUri.Authority || query is null)
            return default;
        var fields = HttpUtility.ParseQueryString(query);
        if (fields.GetValues("state") is not [var state] || state.Length != expectedState.Length ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.ASCII.GetBytes(expectedState)))
            return default;
        return fields.GetValues("error") is not null ? new(null, true) :
            fields.GetValues("code") is [var code] && !string.IsNullOrWhiteSpace(code) ? new(code, false) : default;
    }

    public void Dispose()
    {
        http?.Close();
        tcp?.Stop();
    }

    private readonly record struct Callback(string? Code, bool Denied)
    {
        internal bool Accepted => Code is not null || Denied;
    }
}
