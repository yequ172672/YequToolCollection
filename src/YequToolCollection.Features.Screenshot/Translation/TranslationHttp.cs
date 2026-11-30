using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace YequToolCollection.Features.Screenshot.Translation;

internal static class TranslationHttp
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static HttpRequestMessage Post(Uri endpoint, object value) =>
        new(HttpMethod.Post, endpoint) { Content = JsonContent.Create(value, options: Json) };

    public static async Task<JsonDocument> SendAsync(HttpClient client, HttpRequestMessage request,
        CancellationToken token)
    {
        using var response = await client.SendAsync(request, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        return await JsonDocument.ParseAsync(stream, cancellationToken: token).ConfigureAwait(false);
    }

    public static string String(JsonElement value) => value.ValueKind == JsonValueKind.String
        && value.GetString() is { } text ? text : throw new InvalidDataException("A translation string is missing.");

    public static Uri Endpoint(Uri? endpoint, string defaultEndpoint, string resource)
    {
        if (endpoint is null) return new(defaultEndpoint);
        if (!endpoint.IsAbsoluteUri || endpoint.Scheme is not ("https" or "http"))
            throw new ArgumentException("A translation endpoint must be an absolute HTTP or HTTPS URI.", nameof(endpoint));
        string path = endpoint.AbsolutePath.TrimEnd('/');
        if (path.Length == 0)
            return new UriBuilder(endpoint) { Path = new Uri(defaultEndpoint).AbsolutePath }.Uri;
        if (path.EndsWith("/v1", StringComparison.Ordinal) || path.EndsWith("/v2", StringComparison.Ordinal))
            return new UriBuilder(endpoint) { Path = path + "/" + resource }.Uri;
        return endpoint;
    }
}
