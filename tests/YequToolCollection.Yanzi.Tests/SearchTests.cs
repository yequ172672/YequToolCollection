using Xunit;
using YequToolCollection.Features.Yanzi.Commands;
using YequToolCollection.Features.Yanzi.Search;

namespace YequToolCollection.Yanzi.Tests;

public sealed class SearchTests
{
    [Theory]
    [InlineData("  GG\t中文 + &  ", "gg", "中文 + &")]
    [InlineData("gg", "gg", "")]
    [InlineData("谷歌教程", "谷歌", "教程")]
    [InlineData("ggg term", "ggg", "term")]
    [InlineData("calendar", null, null)]
    [InlineData("", null, null)]
    public void ParsesLongestPrefix(string input, string? prefix, string? argument)
    {
        var result = PrefixQuery.Parse(input, ["g", "gg", "ggg", "谷歌"]);
        Assert.Equal(prefix, result?.Prefix);
        Assert.Equal(argument, result?.Argument);
    }

    [Theory]
    [InlineData("微信")]
    [InlineData("信")]
    [InlineData("wx")]
    [InlineData("WEI XIN")]
    public async Task MatchesLiteralChineseAndPinyin(string query)
    {
        var commands = new[] { new CommandDescriptor("chat", "微信"), new CommandDescriptor("other", "Terminal") };
        var result = Assert.Single(await new SearchPipeline().SearchAsync(query, commands));
        Assert.Equal("chat", result.Command.Id);
    }

    [Theory]
    [InlineData("北京", "bj")]
    [InlineData("广州", "gz")]
    [InlineData("计算器", "jsq")]
    [InlineData("燕子启动器", "yanziqidongqi")]
    public void PinyinWorksForDesktopNames(string name, string query) =>
        Assert.NotNull(SearchRanking.Match(new("unknown", name), query));

    [Fact]
    public async Task PrefixQueryEscapesReservedAndUnicodeCharactersOnce()
    {
        var shorter = new CommandDescriptor("short", "Short") { QueryPrefixes = ["g"] };
        var command = new CommandDescriptor("web", "Search")
        {
            QueryPrefixes = ["gg"],
            QueryTargetTemplate = "https://example.test/?q={query}&copy={query}",
            OpenTarget = "https://example.test/"
        };
        var pipeline = new SearchPipeline();
        var result = Assert.Single(await pipeline.SearchAsync("GG a+b /雪?%&=#", [shorter, command]));
        Assert.Equal("a+b /雪?%&=#", result.Argument);
        Assert.Equal("https://example.test/?q=a%2Bb%20%2F%E9%9B%AA%3F%25%26%3D%23&copy=a%2Bb%20%2F%E9%9B%AA%3F%25%26%3D%23",
            result.ResolveTarget());
        var prefixOnly = Assert.Single(await pipeline.SearchAsync("gg", [shorter, command]));
        Assert.Equal("", prefixOnly.Argument);
        Assert.Equal("https://example.test/", prefixOnly.ResolveTarget());
    }

    [Fact]
    public async Task CombinesProvidersRanksAndDeduplicatesWithinSource()
    {
        var app = new CommandDescriptor("example", "Notes", CommandKind.Application);
        var file = new CommandDescriptor("example", "Notes.txt", CommandKind.File);
        var extension = new CommandDescriptor("example", "Notes utility");
        var pipeline = new SearchPipeline(new Applications(app), new Files(file));
        var results = await pipeline.SearchAsync("notes", [extension, extension], limit: 3);
        Assert.Equal([CommandKind.Application, CommandKind.Extension, CommandKind.File],
            results.Select(item => item.Command.Kind));
        Assert.Equal(["Notes", "Notes utility", "Notes.txt"], results.Select(item => item.Command.Title));
    }

    [Fact]
    public async Task SkipsFileSearchForBlankAndRecognizedPrefixes()
    {
        var files = new Files(new("example", "File", CommandKind.File));
        var pipeline = new SearchPipeline(files: files);
        var ext = new CommandDescriptor("query", "Query") { QueryPrefixes = ["q"] };
        await pipeline.SearchAsync("", [ext]);
        var hit = Assert.Single(await pipeline.SearchAsync("q text", [ext]));
        Assert.Equal("text", hit.Argument);
        Assert.False(files.Called);
    }

    [Fact]
    public async Task HonorsCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new SearchPipeline().SearchAsync("notes", [], cancellationToken: cancellation.Token));
    }

    private sealed class Applications(CommandDescriptor app) : IApplicationCatalog
    {
        public Task<IReadOnlyList<CommandDescriptor>> GetApplicationsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<CommandDescriptor>>([app]);
    }

    private sealed class Files(CommandDescriptor file) : IFileSearchProvider
    {
        public bool Called { get; private set; }

        public Task<IReadOnlyList<CommandDescriptor>> SearchAsync(string query, int limit, CancellationToken cancellationToken)
        {
            Called = true;
            return Task.FromResult<IReadOnlyList<CommandDescriptor>>([file]);
        }
    }
}
