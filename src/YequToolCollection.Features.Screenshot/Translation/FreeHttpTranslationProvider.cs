using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Translation;

public sealed partial class FreeHttpTranslationProvider(HttpClient client) : ITranslationProvider
{
    private static readonly Uri BingPage = new("https://www.bing.com/translator");
    private readonly SemaphoreSlim bingGate = new(1, 1);
    private BingSession? bingSession;

    public TranslationProviderKind Kind => TranslationProviderKind.FreeHttp;

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts,
        string? sourceLanguage, string targetLanguage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var results = new string[texts.Count];
        for (int i = 0; i < results.Length; i++)
        {
            var joined = new StringBuilder();
            foreach (string chunk in Split(texts[i]))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string text = chunk.Trim();
                if (text.Length == 0)
                {
                    joined.Append(chunk);
                    continue;
                }

                string translated;
                try
                {
                    translated = await GoogleAsync(text, sourceLanguage, targetLanguage, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception error) when (!cancellationToken.IsCancellationRequested && IsProviderFailure(error))
                {
                    translated = await BingAsync(text, sourceLanguage, targetLanguage, cancellationToken)
                        .ConfigureAwait(false);
                }
                joined.Append(chunk.AsSpan(0, chunk.Length - chunk.TrimStart().Length));
                joined.Append(translated);
                joined.Append(chunk.AsSpan(chunk.TrimEnd().Length));
            }
            results[i] = joined.ToString();
        }
        return results;
    }

    private static bool IsProviderFailure(Exception error) =>
        error is HttpRequestException or IOException or InvalidDataException or JsonException or InvalidOperationException
            or IndexOutOfRangeException or KeyNotFoundException or OperationCanceledException;

    private async Task<string> GoogleAsync(string text, string? source, string target, CancellationToken token)
    {
        string from = Uri.EscapeDataString(Language(source, bing: false));
        string to = Uri.EscapeDataString(Language(target, bing: false));
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://translate.googleapis.com/translate_a/single?client=gtx&dt=t&sl={from}&tl={to}&q={Uri.EscapeDataString(text)}");
        using var response = await TranslationHttp.SendAsync(client, request, token).ConfigureAwait(false);
        var value = new StringBuilder();
        foreach (var segment in response.RootElement[0].EnumerateArray())
        {
            if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0
                && segment[0].ValueKind == JsonValueKind.String)
                value.Append(segment[0].GetString());
        }
        return RequireText(value.ToString());
    }

    private async Task<string> BingAsync(string text, string? source, string target, CancellationToken token)
    {
        var session = await GetBingSessionAsync(null, token).ConfigureAwait(false);
        for (int attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post,
                new Uri(BingPage, "/ttranslatev3?isVertical=1&IG=" + Uri.EscapeDataString(session.Impression)
                    + "&IID=" + Uri.EscapeDataString(session.Instance)))
            {
                Content = new FormUrlEncodedContent(new Dictionary<string, string>
                {
                    ["text"] = text,
                    ["fromLang"] = Language(source, bing: true),
                    ["to"] = Language(target, bing: true),
                    ["key"] = session.Key,
                    ["token"] = session.Token
                })
            };
            request.Headers.Referrer = BingPage;
            try
            {
                using var response = await TranslationHttp.SendAsync(client, request, token).ConfigureAwait(false);
                var root = response.RootElement;
                if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("statusCode", out var status)
                    && status.TryGetInt32(out int code) && code is 400 or 401 or 403)
                    throw new HttpRequestException("Bing translation rejected the web session.", null, (HttpStatusCode)code);
                try
                {
                    return RequireText(TranslationHttp.String(root[0].GetProperty("translations")[0].GetProperty("text")));
                }
                catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException)
                {
                    throw new InvalidDataException("Bing translation returned an invalid response.", error);
                }
            }
            catch (HttpRequestException error) when (attempt == 0 && error.StatusCode is
                HttpStatusCode.BadRequest or HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            {
                session = await GetBingSessionAsync(session, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<BingSession> GetBingSessionAsync(BingSession? expired, CancellationToken token)
    {
        await bingGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (bingSession is { } current && current != expired && current.Expires > DateTimeOffset.UtcNow)
                return current;

            using var request = new HttpRequestMessage(HttpMethod.Get, BingPage);
            request.Headers.AcceptLanguage.ParseAdd("en-US");
            using var response = await client.SendAsync(request, token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var credentials = Credentials().Match(page);
            var impression = Impression().Match(page);
            var instance = Instance().Match(page);
            if (!credentials.Success || !impression.Success || !instance.Success)
                throw new InvalidDataException("Bing translator did not provide a web session.");

            string key = credentials.Groups[1].Value;
            string secret = credentials.Groups[2].Value;
            var expires = DateTimeOffset.UtcNow + TimeSpan.FromMinutes(20);
            if (long.TryParse(credentials.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out long lifetime))
                expires = DateTimeOffset.UtcNow.AddMilliseconds(Math.Clamp(lifetime - 5000, 1000, 3_600_000));

            bingSession = new(key, secret, impression.Groups[1].Value, instance.Groups[1].Value, expires);
            return bingSession;
        }
        finally { bingGate.Release(); }
    }

    private static string RequireText(string value) => !string.IsNullOrWhiteSpace(value)
        ? value : throw new InvalidDataException("The translation service returned no text.");

    private static string Language(string? language, bool bing)
    {
        string value = language?.ToLowerInvariant() ?? "auto";
        var subtags = value.Split('-');
        return value switch
        {
            "auto" or "und" => bing ? "auto-detect" : "auto",
            "zh-hans" or "zh-cn" or "zh-sg" => bing ? "zh-Hans" : "zh-CN",
            "zh-hant" or "zh-tw" or "zh-hk" or "zh-mo" => bing ? "zh-Hant" : "zh-TW",
            "pt-br" or "pt-pt" when bing => value,
            _ when subtags.Length > 1 && subtags[1].Length == 4 => subtags[0] + "-"
                + char.ToUpperInvariant(subtags[1][0]) + subtags[1][1..],
            _ => subtags[0]
        };
    }

    private static IEnumerable<string> Split(string text)
    {
        const int encodedLimit = 3600;
        const int characterLimit = 1000; // The Bing web fallback accepts at most this many characters.
        int start = 0, lastBoundary = 0, length = 0;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            string element = elements.GetTextElement();
            int index = elements.ElementIndex;
            int size = Uri.EscapeDataString(element).Length;
            if ((length + size > encodedLimit || index + element.Length - start > characterLimit) && index > start)
            {
                int end = lastBoundary > start ? lastBoundary : index;
                yield return text[start..end];
                start = end;
                length = Uri.EscapeDataString(text[start..index]).Length;
            }

            length += size;
            if (string.IsNullOrWhiteSpace(element) || element is "。" or "！" or "？")
                lastBoundary = index + element.Length;
        }
        if (start < text.Length) yield return text[start..];
    }

    [GeneratedRegex("""params_AbusePreventionHelper\s*=\s*\[\s*(\d+)\s*,\s*["']([^"']+)["'](?:\s*,\s*(\d+))?""",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Credentials();

    [GeneratedRegex("""\bIG\s*[:=]\s*["']([a-zA-Z0-9]+)["']""", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex Impression();

    [GeneratedRegex("""\bdata-iid\s*=\s*["'](translator\.[a-zA-Z0-9.]+)["']""",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex Instance();

    private sealed record BingSession(string Key, string Token, string Impression, string Instance, DateTimeOffset Expires);
}
