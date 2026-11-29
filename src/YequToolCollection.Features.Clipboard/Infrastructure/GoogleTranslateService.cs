using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class GoogleTranslateService(HttpClient? client = null, TimeSpan? timeout = null) : ITranslateService
{
    private static readonly HttpClient DefaultClient = new(new SocketsHttpHandler { AllowAutoRedirect = false });

    public async Task<string> TranslateAsync(string text, string targetLanguage = "auto", CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentException.ThrowIfNullOrWhiteSpace(targetLanguage);
        cancellationToken.ThrowIfCancellationRequested();
        string target = targetLanguage.Trim();
        if (target.Equals("auto", StringComparison.OrdinalIgnoreCase))
            target = text.EnumerateRunes().Any(IsCjk) ? "en" : "zh-CN";
        if (!LanguageCode().IsMatch(target))
            throw new ArgumentException("Enter a valid target language code.", nameof(targetLanguage));
        if (string.IsNullOrWhiteSpace(text))
            return text;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(15));
        try
        {
            var translated = new StringBuilder();
            foreach (string part in SplitForQuery(text))
            {
                if (string.IsNullOrWhiteSpace(part))
                {
                    translated.Append(part);
                    continue;
                }
                string url = "https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=" +
                    Uri.EscapeDataString(target) + "&dt=t&q=" + Uri.EscapeDataString(part);
                using var response = await (client ?? DefaultClient).GetAsync(url, HttpCompletionOption.ResponseHeadersRead,
                    deadline.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                byte[] payload = await HttpPayload.ReadAsync(response.Content, 2 * 1024 * 1024, deadline.Token).ConfigureAwait(false);
                using var json = JsonDocument.Parse(payload);
                translated.Append(ReadTranslation(json.RootElement));
            }
            return translated.ToString();
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Google Translate did not respond in time.");
        }
        catch (HttpRequestException error)
        {
            // Avoid including request URLs or response bodies that might contain clipboard text.
            string message = error.StatusCode == HttpStatusCode.TooManyRequests
                ? "Google Translate is temporarily rate limited. Try again later."
                : "Google Translate is currently unavailable.";
            throw new HttpRequestException(message, null, error.StatusCode);
        }
        catch (IOException)
        {
            throw new HttpRequestException("Google Translate did not finish sending its response.");
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Google Translate returned an invalid response.");
        }
    }

    private static string ReadTranslation(JsonElement root)
    {
        var result = new StringBuilder();
        if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Array)
            foreach (var segment in root[0].EnumerateArray())
                if (segment.ValueKind == JsonValueKind.Array && segment.GetArrayLength() > 0 &&
                    segment[0].ValueKind == JsonValueKind.String)
                    result.Append(segment[0].GetString());
        return result.Length > 0 ? result.ToString() : throw new InvalidDataException("Google Translate returned no translation.");
    }

    private static IEnumerable<string> SplitForQuery(string text)
    {
        // Keep the encoded URL below common proxy limits without splitting a Unicode scalar.
        const int maximumEncodedLength = 6000;
        int start = 0;
        while (start < text.Length)
        {
            int end = start, encodedLength = 0, boundary = start;
            foreach (Rune rune in text.AsSpan(start).EnumerateRunes())
            {
                int size = rune.IsAscii && (char.IsAsciiLetterOrDigit((char)rune.Value) || rune.Value is '-' or '_' or '.' or '~')
                    ? 1 : 3 * rune.Utf8SequenceLength;
                if (encodedLength + size > maximumEncodedLength)
                    break;
                if (Rune.IsWhiteSpace(rune))
                    boundary = end;
                encodedLength += size;
                end += rune.Utf16SequenceLength;
            }
            if (end < text.Length && boundary > start)
                end = boundary;
            yield return text[start..end];
            int next = end;
            while (next < text.Length && char.IsWhiteSpace(text[next]))
                next++;
            if (next > end)
                yield return text[end..next];
            start = next;
        }
    }

    private static bool IsCjk(Rune rune) => rune.Value is
        >= 0x1100 and <= 0x11ff or >= 0x2e80 and <= 0x2fdf or >= 0x3041 and <= 0x31ff or
        >= 0x3400 and <= 0x4dbf or >= 0x4e00 and <= 0x9fff or >= 0xa960 and <= 0xa97f or
        >= 0xac00 and <= 0xd7ff or >= 0xf900 and <= 0xfaff or >= 0xff66 and <= 0xffdc or
        >= 0x1aff0 and <= 0x1b16f or >= 0x20000 and <= 0x2fa1f or >= 0x30000 and <= 0x33fff;

    [GeneratedRegex(@"\A[a-zA-Z]{2,3}(?:-[a-zA-Z0-9]{2,8})*\z", RegexOptions.NonBacktracking)]
    private static partial Regex LanguageCode();
}
