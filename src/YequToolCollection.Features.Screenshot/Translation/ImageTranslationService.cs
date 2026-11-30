using System.Collections.Concurrent;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Translation;

public sealed class ImageTranslationService : IImageTranslationService
{
    private const int CacheCapacity = 2048;
    private readonly Func<ScreenshotSettings, ITranslationProvider> resolveProvider;
    private readonly ConcurrentDictionary<PhraseKey, string> cache = new();
    private readonly Queue<PhraseKey> cacheOrder = new();
    private readonly SemaphoreSlim requestLimit = new(16);

    public ImageTranslationService(IEnumerable<ITranslationProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);
        var registered = providers.ToDictionary(provider => provider.Kind);
        resolveProvider = settings => registered.TryGetValue(settings.Provider, out var provider)
            ? provider
            : throw new InvalidOperationException($"No translation provider is registered for {settings.Provider}.");
    }

    // Credentials are supplied by the caller and never written to screenshot settings.
    public ImageTranslationService(HttpClient client, string? openAiApiKey = null, string? deepLApiKey = null)
    {
        ArgumentNullException.ThrowIfNull(client);
        var free = new FreeHttpTranslationProvider(client);
        resolveProvider = settings => settings.Provider switch
        {
            TranslationProviderKind.FreeHttp => free,
            TranslationProviderKind.OpenAiCompatible => new OpenAiTranslationProvider(client,
                settings.TranslationModel ?? throw new InvalidOperationException("Set a translation model first."),
                settings.TranslationEndpoint, openAiApiKey),
            TranslationProviderKind.DeepL => new DeepLTranslationProvider(client,
                deepLApiKey ?? throw new InvalidOperationException("A DeepL API key is required."),
                settings.TranslationEndpoint),
            _ => throw new ArgumentOutOfRangeException(nameof(settings))
        };
    }

    public async Task<TranslationResult> TranslateAsync(BgraImage image, OcrResult recognition,
        ScreenshotSettings settings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(image);
        ArgumentNullException.ThrowIfNull(settings);
        cancellationToken.ThrowIfCancellationRequested();

        var paragraphs = OcrParagraphGrouper.Group(recognition);
        if (paragraphs.Count == 0)
            return new(image, BgraTranslationRenderer.Render(image, [], cancellationToken), [], "");

        var provider = resolveProvider(settings);
        string? source = string.IsNullOrWhiteSpace(recognition.Language)
            || recognition.Language.Equals("und", StringComparison.OrdinalIgnoreCase)
            ? null : recognition.Language.Trim();
        string target = settings.TargetLanguage?.Trim()
            ?? throw new ArgumentException("A target language is required.", nameof(settings));
        ArgumentException.ThrowIfNullOrWhiteSpace(target);
        var scope = new ProviderScope(settings.Provider, settings.TranslationEndpoint, settings.TranslationModel,
            source?.ToLowerInvariant(), target.ToLowerInvariant());

        var translations = new ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var paragraph in paragraphs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!seen.Add(paragraph.Text)) continue;
            if (cache.TryGetValue(new(scope, paragraph.Text), out var value))
                translations[paragraph.Text] = value;
            else missing.Add(paragraph.Text);
        }

        if (missing.Count > 0)
        {
            // The free provider has one web request per phrase. Use a one-item batch so
            // the same concurrency limit applies to it and the native batching providers.
            var batches = Batch(missing, provider is FreeHttpTranslationProvider ? 1 : 12);
            int concurrency = Math.Clamp(settings.MaxConcurrentBatches, 1, 16);
            using var gate = new SemaphoreSlim(concurrency);
            await Task.WhenAll(batches.Select(TranslateBatch)).ConfigureAwait(false);

            async Task TranslateBatch(string[] batch)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    await requestLimit.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        var result = await provider.TranslateBatchAsync(batch, source, target, cancellationToken)
                            .ConfigureAwait(false);
                        cancellationToken.ThrowIfCancellationRequested();
                        if (result.Count != batch.Length || result.Any(string.IsNullOrWhiteSpace))
                            throw new InvalidDataException("The translation provider returned an incomplete batch.");

                        for (int i = 0; i < batch.Length; i++)
                        {
                            translations[batch[i]] = result[i];
                            Remember(new(scope, batch[i]), result[i]);
                        }
                    }
                    finally { requestLimit.Release(); }
                }
                finally { gate.Release(); }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        var blocks = paragraphs.Select(paragraph => new TranslationBlock(paragraph.Bounds, paragraph.Text,
            translations[paragraph.Text])).ToArray();
        var translated = BgraTranslationRenderer.Render(image, blocks, paragraphs, cancellationToken);
        return new(image, translated, Array.AsReadOnly(blocks),
            string.Join("\n\n", blocks.Select(block => block.TranslatedText)));
    }

    private void Remember(PhraseKey key, string translation)
    {
        lock (cacheOrder)
        {
            if (!cache.TryAdd(key, translation)) return;
            cacheOrder.Enqueue(key);
            if (cacheOrder.Count > CacheCapacity) cache.TryRemove(cacheOrder.Dequeue(), out _);
        }
    }

    private static IEnumerable<string[]> Batch(List<string> phrases, int limit)
    {
        const int characterBudget = 6000;
        var batch = new List<string>(limit);
        int size = 0;
        foreach (string phrase in phrases)
        {
            if (batch.Count > 0 && (batch.Count == limit || phrase.Length > characterBudget - size))
            {
                yield return batch.ToArray();
                batch.Clear();
                size = 0;
            }
            batch.Add(phrase);
            size += phrase.Length;
        }
        if (batch.Count > 0) yield return batch.ToArray();
    }

    private readonly record struct ProviderScope(TranslationProviderKind Kind, Uri? Endpoint, string? Model,
        string? Source, string Target);
    private readonly record struct PhraseKey(ProviderScope Scope, string Text);
}
