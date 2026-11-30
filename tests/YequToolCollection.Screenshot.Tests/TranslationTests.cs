using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Xunit;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;
using YequToolCollection.Features.Screenshot.Translation;

namespace YequToolCollection.Screenshot.Tests;

public sealed class TranslationTests
{
    [Fact]
    public async Task BatchesOutOfOrderWithBoundedConcurrencyAndCachesUniquePhrasesPerLanguage()
    {
        var provider = new GatedProvider();
        var service = new ImageTranslationService([provider]);
        var image = TestImages.Solid(50, 50, TestImages.Gray(255));
        var phrases = Enumerable.Range(0, 29).Select(i => $"phrase {i}").Append("phrase 0").ToArray();
        var recognition = Recognize(phrases);
        var settings = new ScreenshotSettings { Provider = provider.Kind, MaxConcurrentBatches = 2 };
        var translation = service.TranslateAsync(image, recognition, settings, default);
        await provider.TwoStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, provider.Calls.Count);
        provider.ReleaseSecond.TrySetResult();
        await provider.ThirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        provider.ReleaseFirst.TrySetResult();
        var output = await translation.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(3, provider.Calls.Count);
        Assert.Equal(29, provider.Calls.Sum(batch => batch.Length));
        Assert.Equal(phrases, output.Blocks.Select(block => block.OriginalText));
        Assert.Equal(phrases.Select(phrase => "en:" + phrase), output.Blocks.Select(block => block.TranslatedText));
        Assert.Same(image, output.Original);
        Assert.NotSame(image, output.Translated);
        Assert.Equal(string.Join("\n\n", phrases.Select(phrase => "en:" + phrase)), output.TranslatedText);

        await service.TranslateAsync(image, recognition, settings, default);
        Assert.Equal(3, provider.Calls.Count);
        await service.TranslateAsync(image, recognition, settings with { TargetLanguage = "de" }, default);
        Assert.Equal(6, provider.Calls.Count);
        await service.TranslateAsync(image, recognition with { Language = "it" }, settings, default);
        Assert.Equal(9, provider.Calls.Count);
    }

    [Fact]
    public async Task IncompleteBatchesAreRejectedWithoutCachingAndCancellationPropagates()
    {
        int calls = 0;
        var provider = new DelegateProvider(async (texts, token) =>
        {
            switch (Interlocked.Increment(ref calls))
            {
                case 1: return [];
                case 2: return texts.Select(value => value + "!").ToArray();
                default:
                    await Task.Delay(Timeout.InfiniteTimeSpan, token);
                    return [];
            }
        });
        var service = new ImageTranslationService([provider]);
        var settings = new ScreenshotSettings { Provider = provider.Kind };
        var image = TestImages.Solid(30, 30, TestImages.Gray(255));
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            service.TranslateAsync(image, Recognize(["phrase"]), settings, default));
        var retry = await service.TranslateAsync(image, Recognize(["phrase"]), settings, default);
        Assert.Equal("phrase!", retry.TranslatedText);
        using var stop = new CancellationTokenSource();
        var pending = service.TranslateAsync(image, Recognize(["other"]), settings, stop.Token);
        await stop.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task EmptyOcrReturnsCopyWithoutResolvingOrCallingProvider()
    {
        var image = TestImages.Solid(1, 1, TestImages.Gray(120));
        var result = await new ImageTranslationService(Array.Empty<ITranslationProvider>())
            .TranslateAsync(image, new("", "", []), new(), default);
        Assert.Empty(result.Blocks);
        Assert.Equal("", result.TranslatedText);
        Assert.Equal(image.Pixels, result.Translated.Pixels);
        Assert.NotSame(image.Pixels, result.Translated.Pixels);
    }

    [Theory]
    [InlineData(24, 255)]
    [InlineData(239, 0)]
    public void RenderingReplacesSourceInkUsesContrastAndWrapsWithinBgraCopy(int background, int ink)
    {
        var bg = TestImages.Gray((byte)background);
        var highContrast = TestImages.Gray((byte)ink);
        var image = TestImages.Make(135, 90, (x, y) => x is >= 12 and <= 82 && y == 63 ? highContrast : bg, padding: 12);
        var old = (byte[])image.Pixels.Clone();
        var bounds = new PixelRect(10, 10, 83, 56);
        var rendered = BgraTranslationRenderer.Render(image, [new(bounds, "Source", "Clear text wraps onto several lines.")]);
        Assert.Equal(old, image.Pixels);
        Assert.Equal((image.Stride, image.DpiX, image.DpiY), (rendered.Stride, rendered.DpiX, rendered.DpiY));
        Assert.Equal(bg, TestImages.At(rendered, 80, 63));
        Assert.True(HasInk(12, 28));
        Assert.True(HasInk(30, 53));
        for (int y = 0; y < image.Height; y++)
        {
            for (int x = 0; x < image.Width; x++)
                if (x < 10 || x >= 93 || y < 10 || y >= 66)
                    Assert.Equal(TestImages.At(image, x, y), TestImages.At(rendered, x, y));
            int paddingStart = y * image.Stride + image.Width * 4;
            Assert.Equal(old.AsSpan(paddingStart, 12).ToArray(), rendered.Pixels.AsSpan(paddingStart, 12).ToArray());
        }

        bool HasInk(int low, int high) => Enumerable.Range(low, high - low).Any(y =>
            Enumerable.Range(12, 75).Any(x => Math.Abs(TestImages.At(rendered, x, y).B - ink) < 20));
    }

    [Fact]
    public void RendererHandlesClippedMultilingualBoxesAndPreservesUnchangedText()
    {
        var image = TestImages.Solid(198, 55, TestImages.Gray(240));
        var output = BgraTranslationRenderer.Render(image, [
            new(new(-5, 1, 185, 40), "source", "翻译文本 العربية 日本語"),
            new(new(183, 2, 12, 29), "same", "same"),
            new(new(300, 300, 4, 10), "offscreen", "ignore")
        ]);
        Assert.True(output.Pixels.Where((value, index) => index % 4 == 0 && value < 50).Count() > 30);
        Assert.Equal(image.Pixels.AsSpan(48 * image.Stride).ToArray(), output.Pixels.AsSpan(48 * output.Stride).ToArray());
        Assert.Equal(TestImages.At(image, 189, 10), TestImages.At(output, 189, 10));
    }

    [Fact]
    public async Task FreeProviderUsesGoogleThenBingAndReusesBingSession()
    {
        int bingPageCalls = 0, bingPosts = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path == "/translate_a/single")
            {
                Assert.Equal("translate.googleapis.com", request.RequestUri.Host);
                Assert.Contains("sl=zh-CN", request.RequestUri.Query);
                Assert.Contains("tl=en", request.RequestUri.Query);
                return request.RequestUri.Query.Contains("plain", StringComparison.Ordinal)
                    ? Json("""[[["good ","plain"],["day","plain"]]]""")
                    : new(HttpStatusCode.ServiceUnavailable);
            }
            if (path == "/translator")
            {
                bingPageCalls++;
                return Json("""
                    <html><script>_G={IG:"ABC123"};var params_AbusePreventionHelper = [42,"temp",3600000];</script>
                    <div data-iid="translator.5028"></div></html>
                    """);
            }
            bingPosts++;
            Assert.Contains("IG=ABC123", request.RequestUri.Query);
            Assert.Contains("IID=translator.5028", request.RequestUri.Query);
            string form = await request.Content!.ReadAsStringAsync(token);
            Assert.Contains("fromLang=zh-Hans", form);
            Assert.Contains("token=temp", form);
            return Json("""[{"translations":[{"text":"fallback"}]}]""");
        }));
        var provider = new FreeHttpTranslationProvider(client);
        var result = await provider.TranslateBatchAsync(["plain", "一", "二"], "zh-Hans", "en-US", default);
        Assert.Equal(["good day", "fallback", "fallback"], result);
        Assert.Equal(1, bingPageCalls);
        Assert.Equal(2, bingPosts);
    }

    [Fact]
    public async Task FreeProviderRefreshesBingSessionOnceAfterRejectionAndDoesNotFallbackOnCancellation()
    {
        int pages = 0, posts = 0, calls = 0;
        using var client = new HttpClient(new Handler((request, token) =>
        {
            calls++;
            return Task.FromResult(request.RequestUri!.AbsolutePath switch
            {
                "/translate_a/single" => Json("{}"),
                "/translator" => Json($"""<div data-iid="translator.5028"></div><script>IG:"ABC123";params_AbusePreventionHelper=[{++pages},"temp",3600000];</script>"""),
                _ => ++posts == 1 ? Json("""{"statusCode":401}""") : Json("""[{"translations":[{"text":"ok"}]}]""")
            });
        }));
        var provider = new FreeHttpTranslationProvider(client);
        Assert.Equal("ok", Assert.Single(await provider.TranslateBatchAsync(["phrase"], null, "en", default)));
        Assert.Equal((2, 2), (pages, posts));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            provider.TranslateBatchAsync(["phrase"], null, "en", new(true)));
        Assert.Equal(5, calls);
    }

    [Fact]
    public async Task FreeProviderSplitsLongInputsWithoutLosingTextOrReorderingPhrases()
    {
        string input = string.Join(' ', Enumerable.Repeat("long phrase", 130));
        int requests = 0;
        using var client = new HttpClient(new Handler((request, _) =>
        {
            requests++;
            Assert.Equal("/translate_a/single", request.RequestUri!.AbsolutePath);
            string text = Uri.UnescapeDataString(request.RequestUri.Query.Split("&q=")[1]);
            Assert.InRange(text.Length, 1, 1000);
            return Task.FromResult(Json(JsonSerializer.Serialize(new[] { new[] { new[] { text.ToUpperInvariant() } } })));
        }));
        var provider = new FreeHttpTranslationProvider(client);
        Assert.Equal([input.ToUpperInvariant(), "LAST"],
            await provider.TranslateBatchAsync([input, "last"], null, "en", default));
        Assert.Equal(3, requests);
    }

    [Fact]
    public async Task OpenAiBatchesIndexedItemsAndRestoresOrderEvenWithIdenticalInputs()
    {
        int calls = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal("/proxy/v1/chat/completions", request.RequestUri!.AbsolutePath);
            Assert.Equal("Bearer unit-test", request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("selected-model", body.RootElement.GetProperty("model").GetString());
            using var input = JsonDocument.Parse(body.RootElement.GetProperty("messages")[1].GetProperty("content").GetString()!);
            Assert.Equal("ja", input.RootElement.GetProperty("targetLanguage").GetString());
            Assert.Equal(1, input.RootElement.GetProperty("items")[1].GetProperty("id").GetInt32());
            string message = ++calls == 1 ? """{"items":[{"id":1,"text":"second"},{"id":0,"text":"first"}]}"""
                : """{"items":[{"id":0,"text":"one"},{"id":0,"text":"duplicate"}]}""";
            return Json(JsonSerializer.Serialize(new { choices = new[] { new { message = new { content = message } } } }));
        }));
        var provider = new OpenAiTranslationProvider(client, "selected-model", new("https://example.test/proxy/v1"), "unit-test");
        Assert.Equal(["first", "second"], await provider.TranslateBatchAsync(["same", "same"], null, "ja", default));
        await Assert.ThrowsAsync<InvalidDataException>(() => provider.TranslateBatchAsync(["a", "b"], null, "ja", default));
    }

    [Fact]
    public async Task DeepLUsesFreeHostRegionalTagsAndPreservesProviderOrder()
    {
        int calls = 0;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            Assert.Equal("https://api-free.deepl.com/v2/translate", request.RequestUri!.ToString());
            Assert.Equal("DeepL-Auth-Key unit-test:fx", request.Headers.Authorization?.ToString());
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(token));
            Assert.Equal("EN", body.RootElement.GetProperty("source_lang").GetString());
            Assert.Equal("ZH-HANT", body.RootElement.GetProperty("target_lang").GetString());
            var translations = body.RootElement.GetProperty("text").EnumerateArray()
                .Select(value => new { text = value.GetString() + "!" }).ToArray();
            Assert.Equal(++calls == 1 ? 50 : 2, translations.Length);
            return Json(JsonSerializer.Serialize(new { translations }));
        }));
        var provider = new DeepLTranslationProvider(client, "unit-test:fx");
        var phrases = Enumerable.Range(1, 52).Select(i => $"{i}").ToArray();
        Assert.Equal(phrases.Select(text => text + "!"),
            await provider.TranslateBatchAsync(phrases, "en-US", "zh-TW", default));
    }

    private static OcrResult Recognize(string[] phrases) => new("", "fr-FR", phrases.Select((text, i) =>
        new OcrLine(text, new(2, i * 30, 35, 12), [])).ToArray());

    private static HttpResponseMessage Json(string value) => new(HttpStatusCode.OK) { Content = new StringContent(value) };

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            handler(request, cancellationToken);
    }

    private sealed class DelegateProvider(Func<IReadOnlyList<string>, CancellationToken, Task<IReadOnlyList<string>>> run)
        : ITranslationProvider
    {
        public TranslationProviderKind Kind => TranslationProviderKind.DeepL;
        public Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string? sourceLanguage,
            string targetLanguage, CancellationToken cancellationToken) => run(texts, cancellationToken);
    }

    private sealed class GatedProvider : ITranslationProvider
    {
        private int count;
        public TranslationProviderKind Kind => TranslationProviderKind.OpenAiCompatible;
        public ConcurrentQueue<string[]> Calls { get; } = new();
        public TaskCompletionSource TwoStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseSecond { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ThirdStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<string>> TranslateBatchAsync(IReadOnlyList<string> texts, string? sourceLanguage,
            string targetLanguage, CancellationToken cancellationToken)
        {
            Calls.Enqueue(texts.ToArray());
            int call = Interlocked.Increment(ref count);
            if (call == 1) await ReleaseFirst.Task.WaitAsync(cancellationToken);
            if (call == 2)
            {
                TwoStarted.TrySetResult();
                await ReleaseSecond.Task.WaitAsync(cancellationToken);
            }
            if (call == 3) ThirdStarted.TrySetResult();
            return texts.Select(text => targetLanguage + ":" + text).ToArray();
        }
    }
}
