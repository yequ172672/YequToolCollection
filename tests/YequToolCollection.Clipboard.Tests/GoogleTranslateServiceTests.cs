using System.Net;
using System.Net.Http;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class GoogleTranslateServiceTests
{
    [Theory]
    [InlineData("hello & + café? #", "auto", "zh-CN")]
    [InlineData("Hello 中文", "auto", "en")]
    [InlineData("𠀀", "auto", "en")]
    [InlineData("こんにちは", "auto", "en")]
    [InlineData("안녕하세요", "auto", "en")]
    [InlineData("中文", "zh-CN", "zh-CN")]
    [InlineData("中文", "zh-TW", "zh-TW")]
    [InlineData("hello", "en", "en")]
    [InlineData("中文", "ja", "ja")]
    [InlineData("中文", "ko", "ko")]
    public async Task Translation_selects_the_target_encodes_the_query_and_joins_segments(string text, string target, string expected)
    {
        using var http = new HttpClient(new FixtureHttp((request, _) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://translate.googleapis.com/translate_a/single?client=gtx&sl=auto&tl=" + expected +
                "&dt=t&q=" + Uri.EscapeDataString(text), request.RequestUri!.AbsoluteUri);
            Assert.Null(request.Headers.Authorization);
            return Task.FromResult(Json("""[[["First\n","source"],null,[null,"metadata"],["second!","source"]],null,"en"]"""));
        }));
        ITranslateService service = new GoogleTranslateService(http);
        Assert.Equal("First\nsecond!", await service.TranslateAsync(text, target));
    }

    [Fact]
    public async Task Translation_preserves_long_unicode_text_across_bounded_requests()
    {
        string text = string.Join(' ', Enumerable.Repeat("𠀀😀", 550));
        int requests = 0;
        using var http = new HttpClient(new FixtureHttp((request, _) =>
        {
            requests++;
            string query = request.RequestUri!.Query;
            Assert.Contains("&tl=en&", query);
            string value = query[(query.IndexOf("&q=", StringComparison.Ordinal) + 3)..];
            Assert.InRange(value.Length, 1, 6000);
            string translated = Uri.UnescapeDataString(value);
            return Task.FromResult(Json(System.Text.Json.JsonSerializer.Serialize(new[] { new[] { new[] { translated } } })));
        }));
        Assert.Equal(text, await new GoogleTranslateService(http).TranslateAsync(text));
        Assert.True(requests > 1);
    }

    [Theory]
    [InlineData("unparseable")]
    [InlineData("[[[null]],null,\"en\"]")]
    [InlineData("{\"unexpected\":true}")]
    public async Task Malformed_or_empty_google_results_produce_a_safe_error(string response)
    {
        using var http = new HttpClient(new FixtureHttp((_, _) => Task.FromResult(Json(response))));
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => new GoogleTranslateService(http).TranslateAsync("private input"));
        Assert.DoesNotContain("private input", error.ToString());
    }

    [Fact]
    public async Task Translation_distinguishes_http_errors_timeouts_and_caller_cancellation()
    {
        using var badHttp = new HttpClient(new FixtureHttp((_, _) =>
            Task.FromException<HttpResponseMessage>(new HttpRequestException("private input", null, HttpStatusCode.TooManyRequests))));
        var failure = await Assert.ThrowsAsync<HttpRequestException>(() => new GoogleTranslateService(badHttp).TranslateAsync("private input"));
        Assert.Equal(HttpStatusCode.TooManyRequests, failure.StatusCode);
        Assert.Contains("rate limited", failure.Message);
        Assert.DoesNotContain("private input", failure.ToString());
        using var slowHttp = new HttpClient(new FixtureHttp(async (_, token) =>
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("The request should have been canceled.");
        }));
        await Assert.ThrowsAsync<TimeoutException>(() => new GoogleTranslateService(slowHttp, TimeSpan.FromMilliseconds(20)).TranslateAsync("test"));
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new GoogleTranslateService(slowHttp).TranslateAsync("test", cancellationToken: cancelled.Token));
    }

    [Fact]
    public async Task Blank_text_and_invalid_target_codes_do_not_send_requests()
    {
        using var http = new HttpClient(new FixtureHttp((_, _) => throw new InvalidOperationException("Unexpected request.")));
        var service = new GoogleTranslateService(http);
        Assert.Equal(" \n", await service.TranslateAsync(" \n"));
        await Assert.ThrowsAsync<ArgumentException>(() => service.TranslateAsync("hello", "en&sl=ja"));
    }

    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
}
