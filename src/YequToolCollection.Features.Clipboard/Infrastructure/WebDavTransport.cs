using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed class WebDavTransport(HttpClient client, Uri root, string username, string password)
{
    private static readonly HttpMethod MkCol = new("MKCOL");
    private static readonly HttpMethod PropFind = new("PROPFIND");
    private static readonly HttpMethod Move = new("MOVE");
    private readonly HashSet<string> knownCollections = new(StringComparer.Ordinal);
    private bool directPut;

    internal async Task EnsureCollectionAsync(string relative, CancellationToken token)
    {
        string current = "";
        foreach (string part in relative.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current = current.Length == 0 ? part : current + "/" + part;
            if (knownCollections.Contains(current))
                continue;
            using var response = await SendAsync(MkCol, current, true, null, token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.MethodNotAllowed)
                _ = await ListAsync(current, depth: "0", token).ConfigureAwait(false);
            else
                response.EnsureSuccessStatusCode();
            knownCollections.Add(current);
        }
    }

    internal async Task<IReadOnlyList<string>> ListAsync(string relative, string depth, CancellationToken token)
    {
        using var response = await SendAsync(PropFind, relative, true, request =>
        {
            request.Headers.Add("Depth", depth);
            request.Content = new StringContent(
                """<?xml version="1.0"?><propfind xmlns="DAV:"><prop><resourcetype/></prop></propfind>""",
                Encoding.UTF8, "application/xml");
        }, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        byte[] body = await HttpPayload.ReadAsync(response.Content, 8 * 1024 * 1024, token).ConfigureAwait(false);
        using var input = new MemoryStream(body, writable: false);
        using var xml = XmlReader.Create(input, new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        XNamespace dav = "DAV:";
        var doc = XDocument.Load(xml);
        return doc.Descendants(dav + "response").Select(node => node.Element(dav + "href")?.Value.Trim())
            .Where(href => !string.IsNullOrWhiteSpace(href) && !href.EndsWith('/'))
            .Select(href => Uri.UnescapeDataString(href!.Split('/')[^1]))
            .Where(IsName).Distinct(StringComparer.Ordinal).ToArray();
    }

    internal async Task<(byte[] Bytes, EntityTagHeaderValue? Tag)?> GetAsync(string relative, int limit, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Get, relative, false, null, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        response.EnsureSuccessStatusCode();
        return (await HttpPayload.ReadAsync(response.Content, limit, token).ConfigureAwait(false), response.Headers.ETag);
    }

    internal async Task PutAsync(string relative, byte[] payload, string mediaType, CancellationToken token)
    {
        if (directPut)
        {
            await PutBodyAsync(relative, payload, mediaType, token).ConfigureAwait(false);
            return;
        }
        string temporary = relative + ".uploading." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await PutBodyAsync(temporary, payload, mediaType, token).ConfigureAwait(false);
            using var response = await SendAsync(Move, temporary, false, request =>
            {
                request.Headers.Add("Destination", Resource(relative, false).AbsoluteUri);
                request.Headers.Add("Overwrite", "T");
            }, token).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
                return;
            if (response.StatusCode is not (HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented or
                HttpStatusCode.BadRequest or HttpStatusCode.Conflict))
                response.EnsureSuccessStatusCode();
            directPut = true;
            await PutBodyAsync(relative, payload, mediaType, token).ConfigureAwait(false);
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { using var _ = await SendAsync(HttpMethod.Delete, temporary, false, null, cleanup.Token).ConfigureAwait(false); }
            catch (Exception error) when (error is HttpRequestException or OperationCanceledException) { }
        }
    }

    internal async Task<bool> PutHeadAsync(string relative, byte[] bytes, EntityTagHeaderValue? tag,
        bool create, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Put, relative, false, request =>
        {
            SetBody(request, bytes, "application/json");
            if (create) request.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            else if (tag is { IsWeak: false }) request.Headers.IfMatch.Add(tag);
        }, token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            return false;
        response.EnsureSuccessStatusCode();
        return true;
    }

    private async Task PutBodyAsync(string path, byte[] data, string mediaType, CancellationToken token)
    {
        using var response = await SendAsync(HttpMethod.Put, path, false, request => SetBody(request, data, mediaType), token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private static void SetBody(HttpRequestMessage request, byte[] data, string mediaType)
    {
        request.Content = new ByteArrayContent(data);
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
    }

    private Uri Resource(string relative, bool collection)
    {
        string[] parts = relative.Split('/');
        if (parts.Any(part => !IsName(part)))
            throw new InvalidDataException("Invalid WebDAV resource path.");
        return new Uri(root, string.Join('/', parts.Select(Uri.EscapeDataString)) + (collection ? "/" : ""));
    }

    internal static bool IsName(string name) => name.Length is > 0 and <= 255 && name is not ("." or "..") &&
        !name.Any(ch => ch is '/' or '\\' or ':' or '?' or '#' || char.IsControl(ch));

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string relative, bool collection,
        Action<HttpRequestMessage>? configure, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, Resource(relative, collection));
            if (username.Length > 0 || password.Length > 0)
                request.Headers.Authorization = new("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + password)));
            configure?.Invoke(request);
            try
            {
                var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (attempt >= 2 || (int)response.StatusCode is not (408 or 429 or 500 or 502 or 503 or 504))
                    return response;
                response.Dispose();
            }
            catch (HttpRequestException) when (attempt < 2 && !token.IsCancellationRequested) { }
            await Task.Delay(250 * (1 << attempt), token).ConfigureAwait(false);
        }
    }
}
