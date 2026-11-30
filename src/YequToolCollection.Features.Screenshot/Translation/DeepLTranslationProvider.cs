using System.Net.Http.Headers;
using System.Text.Json;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Translation;

public sealed class DeepLTranslationProvider : ITranslationProvider
{
    private readonly HttpClient client;
    private readonly Uri endpoint;
    private readonly string apiKey;

    public DeepLTranslationProvider(HttpClient client, string apiKey, Uri? endpoint = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentException.ThrowIfNullOrWhiteSpace(apiKey);
        this.client = client;
        this.apiKey = apiKey;
        this.endpoint = TranslationHttp.Endpoint(endpoint, apiKey.EndsWith(":fx", StringComparison.Ordinal)
            ? "https://api-free.deepl.com/v2/translate" : "https://api.deepl.com/v2/translate", "translate");
    }

    public TranslationProviderKind Kind => TranslationProviderKind.DeepL;

    public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts,
        string? sourceLanguage, string targetLanguage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var output = new List<string>(texts.Count);
        // Most OCR tags are regional. DeepL takes the base language for source detection hints.
        string? source = string.IsNullOrWhiteSpace(sourceLanguage) || sourceLanguage.Equals("auto", StringComparison.OrdinalIgnoreCase)
            ? null : sourceLanguage.Split('-')[0].ToUpperInvariant();
        string target = targetLanguage.ToUpperInvariant() switch
        {
            "ZH-CN" or "ZH-SG" => "ZH-HANS",
            "ZH-TW" or "ZH-HK" or "ZH-MO" => "ZH-HANT",
            var tag => tag
        };

        foreach (var batch in texts.Chunk(50))
        {
            using var request = TranslationHttp.Post(endpoint, new { text = batch, source_lang = source, target_lang = target });
            request.Headers.Authorization = new AuthenticationHeaderValue("DeepL-Auth-Key", apiKey);
            using var response = await TranslationHttp.SendAsync(client, request, cancellationToken).ConfigureAwait(false);
            try
            {
                var items = response.RootElement.GetProperty("translations");
                if (items.GetArrayLength() != batch.Length)
                    throw new InvalidDataException("DeepL returned a different number of translations from the input count.");
                foreach (var item in items.EnumerateArray())
                    output.Add(TranslationHttp.String(item.GetProperty("text")));
            }
            catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException)
            {
                throw new InvalidDataException("The DeepL translation response has an invalid format.", error);
            }
        }
        return output.AsReadOnly();
    }
}
