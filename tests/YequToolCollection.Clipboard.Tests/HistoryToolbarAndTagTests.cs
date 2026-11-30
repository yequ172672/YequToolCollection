using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class HistoryToolbarAndTagTests
{
    [Fact]
    public async Task ManualSessionEditPreservesAnnotationsAndMovesSelectionToDurableRow()
    {
        using var fixture = new TestProfile();
        await using var profile = await fixture.Open();
        var session = new SessionClipboardHistory(profile.Settings, fixture.Clock);
        var workspace = new HistoryWorkspace(profile.History, session);
        long id = await session.SaveAsync(new() { Content = "old", Note = "note", Tags = ["tag"] });
        using var model = new HistoryViewModel(workspace.BrowseAsync, workspace.GetAsync);
        await model.ShowAsync();
        var original = Assert.IsType<ClipboardEntry>(model.Detail);
        Assert.Equal(id, await workspace.SaveManualEditAsync(original, original));
        long saved = await workspace.SaveManualEditAsync(original, original with { Content = "new" });
        model.PreferSelection(saved, original);
        await model.RefreshAsync();
        Assert.True(saved > 0);
        Assert.Null(await workspace.GetAsync(id));
        var card = Assert.Single(model.Items);
        Assert.Equal("new", card.Preview);
        Assert.Equal("note", card.Note);
        Assert.Equal(["tag"], card.Tags);
        Assert.Equal(saved, model.Selected?.Id);
        Assert.Equal("new", model.Detail?.Content);
    }

    [Fact]
    public void ToolbarClearScopeProtectsNotesAndRecognizesTagPillsAndExactSearch()
    {
        Assert.Equal(new HistoryClearFilter(ClipboardContentType.Text, PreserveNotes: true),
            HistoryWorkspace.ToolbarClearFilter(ClipboardContentType.Text, null, "unrelated search"));
        Assert.Equal(new HistoryClearFilter(ClipboardContentType.Url, "常用网站"),
            HistoryWorkspace.ToolbarClearFilter(ClipboardContentType.Url, "常用网站", ""));
        Assert.Equal(new HistoryClearFilter(Tag: "端口"), HistoryWorkspace.ToolbarClearFilter(null, null, " TAG: 端口 "));
        Assert.Equal(new HistoryClearFilter(Tag: "Work"), HistoryWorkspace.ToolbarClearFilter(null, "Work", "tag:work"));
        Assert.Null(HistoryWorkspace.ToolbarClearFilter(null, "端口", "tag:常用网站"));
        Assert.Null(HistoryWorkspace.ToolbarClearFilter(null, null, "tag:"));
    }

    [Fact]
    public async Task ToolbarClearDeletesOnlyEligibleClipsInBothStores()
    {
        using var fixture = new TestProfile();
        await using var profile = await fixture.Open();
        var session = new SessionClipboardHistory(profile.Settings, fixture.Clock);
        var workspace = new HistoryWorkspace(profile.History, session);
        var clips = new ClipboardEntry[]
        {
            new() { Content = "eligible", ContentType = ClipboardContentType.Text },
            new() { Content = "keep note", Note = "annotation" },
            new() { Content = "forced", Note = "annotation", Tags = ["Port", "work"] },
            new() { Content = "keep other tag", Tags = ["work"] },
            new() { Content = "keep other type", ContentType = ClipboardContentType.Code, Tags = ["Port"] },
            new() { Content = "keep pin", IsPinned = true, Tags = ["Port"] }
        };
        var ids = new List<long[]>();
        foreach (IClipboardPipelineHistory store in new IClipboardPipelineHistory[] { profile.History, session })
        {
            var stored = new List<long>();
            foreach (var clip in clips)
                stored.Add(await store.SaveAsync(clip, deduplicate: false));
            ids.Add(stored.ToArray());
        }

        var normal = HistoryWorkspace.ToolbarClearFilter(ClipboardContentType.Text, null, "")!;
        Assert.Equal(2, await workspace.ClearAsync(normal));
        foreach (var stored in ids)
        {
            Assert.Null(await workspace.GetAsync(stored[0]));
            foreach (long id in stored.Skip(1))
                Assert.NotNull(await workspace.GetAsync(id));
        }

        var forced = HistoryWorkspace.ToolbarClearFilter(ClipboardContentType.Text, "port", "")!;
        Assert.Equal(2, await workspace.ClearAsync(forced));
        foreach (var stored in ids)
        {
            Assert.Null(await workspace.GetAsync(stored[2]));
            foreach (int index in new[] { 1, 3, 4, 5 })
                Assert.NotNull(await workspace.GetAsync(stored[index]));
        }
        Assert.Contains(await workspace.TagUsagesAsync(), tag => tag.Name == "Port" && tag.Count == 4);
    }

    [Fact]
    public async Task TagCatalogIncludesEmptySavedTagsAndAllMembersAndSupportsOperations()
    {
        using var fixture = new TestProfile();
        await using var profile = await fixture.Open();
        var session = new SessionClipboardHistory(profile.Settings, fixture.Clock);
        var workspace = new HistoryWorkspace(profile.History, session);
        await workspace.SaveTagAsync(new("常用网站", "#D74F53"));
        long disk = await profile.History.SaveAsync(new() { Content = "durable item", Tags = ["端口", "命令"] });
        long local = await session.SaveAsync(new() { Content = "session item", Tags = ["端口", "mod链接"] });
        for (int i = 0; i < 55; i++)
            await profile.History.SaveAsync(new() { Content = $"later clip {i}" });

        var loaded = await workspace.TagUsagesAsync();
        Assert.Contains(new TagUsage("常用网站", "#D74F53", 0), loaded);
        Assert.Contains(new TagUsage("端口", null, 2), loaded);
        Assert.Contains(new TagUsage("命令", null, 1), loaded);
        Assert.Contains(new TagUsage("mod链接", null, 1), loaded);
        Assert.Contains(loaded, tag => tag.Name == "密码");

        await workspace.SaveTagAsync(new("端口", "#4983D4"));
        await workspace.ChangeTagAsync("端口", "端口号");
        Assert.Contains(new TagUsage("端口号", "#4983D4", 2), await workspace.TagUsagesAsync());
        await workspace.SaveTagAsync(new("端口号"));
        Assert.Contains(new TagUsage("端口号", null, 2), await workspace.TagUsagesAsync());

        await workspace.ChangeTagAsync("端口号", "命令", merge: true);
        Assert.DoesNotContain(await workspace.TagUsagesAsync(), tag => tag.Name == "端口号");
        Assert.Contains(new TagUsage("命令", null, 2), await workspace.TagUsagesAsync());
        Assert.Equal(["命令"], (await workspace.GetAsync(disk))!.Tags);
        Assert.Equal(["命令", "mod链接"], (await workspace.GetAsync(local))!.Tags);

        await workspace.ChangeTagAsync("命令", null);
        Assert.DoesNotContain(await workspace.TagUsagesAsync(), tag => tag.Name == "命令");
        Assert.Empty((await workspace.GetAsync(disk))!.Tags);
        Assert.Equal(["mod链接"], (await workspace.GetAsync(local))!.Tags);
        await Assert.ThrowsAsync<InvalidOperationException>(() => workspace.ChangeTagAsync("密码", null));
    }
}
