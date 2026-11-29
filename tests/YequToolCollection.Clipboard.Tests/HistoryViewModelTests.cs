using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class HistoryViewModelTests
{
    [Fact]
    public async Task SearchDebouncesAndCancelsThePreviousKeystroke()
    {
        var delays = new List<(TimeSpan Duration, CancellationToken Token, TaskCompletionSource Gate)>();
        var searches = new List<HistoryQuery>();
        using var model = new HistoryViewModel(
            (query, _) =>
            {
                searches.Add(query);
                return Task.FromResult(Page(Item(1, query.Search)));
            },
            (_, _) => Task.FromResult<ClipboardEntry?>(null),
            (duration, token) =>
            {
                var gate = new TaskCompletionSource();
                delays.Add((duration, token, gate));
                return gate.Task.WaitAsync(token);
            });
        await model.ShowAsync();
        var stale = model.SearchAsync("no");
        var current = model.SearchAsync("note:客户");
        Assert.Single(searches);
        Assert.Equal(TimeSpan.FromMilliseconds(120), delays[1].Duration);
        Assert.True(delays[0].Token.IsCancellationRequested);
        delays[1].Gate.SetResult();
        await Task.WhenAll(stale, current);

        Assert.Equal(["", "note:客户"], searches.Select(query => query.Search));
        Assert.Equal("note:客户", Assert.Single(model.Items).Preview);
    }

    [Fact]
    public async Task StaleUncooperativeQueryCannotOverwriteImeCommitOrNewFilters()
    {
        var held = new TaskCompletionSource<HistoryPage>();
        var queries = new List<HistoryQuery>();
        using var model = new HistoryViewModel((query, _) =>
        {
            queries.Add(query);
            return query.Search == "obsolete" ? held.Task : Task.FromResult(Page(Item(1, query.Search)));
        }, (_, _) => Task.FromResult<ClipboardEntry?>(null), (_, _) => Task.CompletedTask);
        await model.ShowAsync();
        var old = model.SearchAsync("obsolete");

        model.BeginComposition();
        await model.SearchAsync("ke preedit");
        await model.FilterAsync(ClipboardContentType.Url, "客户");
        Assert.Equal(2, queries.Count);
        await model.EndCompositionAsync("tag:客户");
        held.SetResult(Page(Item(2, "obsolete")));
        await old;

        Assert.Collection(queries,
            initial => Assert.Equal("", initial.Search),
            stale => Assert.Equal("obsolete", stale.Search),
            committed =>
            {
                Assert.Equal("tag:客户", committed.Search);
                Assert.Equal(ClipboardContentType.Url, committed.ContentType);
                Assert.Equal("客户", committed.Tag);
                Assert.False(committed.IncludePayload);
            });
        Assert.Equal(1L, Assert.Single(model.Items).Id);
    }

    [Fact]
    public async Task SelectionSurvivesPagingAndRefreshAndRevealResetsOnHide()
    {
        var first = Item(1, "first");
        var secret = Item(2, "secret") with { Tags = ["password"] };
        var cursor = new HistoryCursor(0, 0, 0, 10, 1);
        using var model = new HistoryViewModel((query, _) => Task.FromResult(query.After is null
            ? new HistoryPage([first], cursor, []) : Page(first, secret)),
            (id, _) => Task.FromResult<ClipboardEntry?>(id == 1 ? first : secret));

        await model.ShowAsync();
        Assert.Equal(1L, model.Selected?.Id);
        await model.LoadMoreAsync();
        Assert.Equal([1L, 2L], model.Items.Select(item => item.Id));
        Assert.Equal(1L, model.Selected?.Id);
        await model.SelectAsync(secret);
        model.Reveal();
        Assert.Equal(2L, model.RevealedId);

        await model.RefreshAsync();
        Assert.Equal(2L, model.Selected?.Id);
        Assert.Equal(2L, model.RevealedId);
        model.Hide();
        Assert.Null(model.RevealedId);
        Assert.Null(model.Detail);
    }

    [Fact]
    public async Task SelectionCancelsDetailEvenIfProviderCompletesOutOfOrder()
    {
        var first = Item(1, "first");
        var second = Item(2, "second");
        var held = new TaskCompletionSource<ClipboardEntry?>();
        CancellationToken previous = default;
        using var model = new HistoryViewModel((_, _) => Task.FromResult(Page(first, second)), (id, token) =>
        {
            if (id == 2)
                return Task.FromResult<ClipboardEntry?>(second);
            previous = token;
            return held.Task;
        });
        var opening = model.ShowAsync();
        await model.SelectAsync(second);
        Assert.True(previous.IsCancellationRequested);
        held.SetResult(first);
        await opening;
        Assert.Same(second, model.Detail);
    }

    private static ClipboardEntry Item(long id, string content) => new() { Id = id, Preview = content, Content = content };
    private static HistoryPage Page(params ClipboardEntry[] items) => new(items, null, []);
}
