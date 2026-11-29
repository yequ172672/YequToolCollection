using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class HistoryStoreTests
{
    [Fact]
    public async Task Concurrent_recopies_keep_one_id_and_preserve_metadata_and_rich_content()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var history = storage.History;
        long start = profile.Clock.UnixTimeMilliseconds;
        long id = await history.SaveAsync(new ClipboardEntry
        {
            ContentType = ClipboardContentType.RichText, Content = " Lorem\r\n中文 ", HtmlContent = "<b> Lorem<br>中文 </b>",
            ItemHotkey = "Ctrl+1", ItemHotkeyGlobal = true, MoveToGroupHotkey = "Ctrl+2", MoveToGroupHotkeyGlobal = true,
            SourceApp = "Word", SourceAppPath = @"C:\word.exe"
        });
        profile.Clock.UnixTimeMilliseconds++;
        await history.SetPinnedAsync(id, true);
        await history.ReorderPinsAsync(new Dictionary<long, long> { [id] = 30 });
        await history.SetTagsAsync(id, [" work ", "", "work", "客户"]);
        await history.SetNoteAsync(id, "the note");
        await history.RecordUseAsync(id, moveToTop: false);
        var metadata = (await history.GetAsync(id))!;
        profile.Clock.UnixTimeMilliseconds++;
        var copies = Enumerable.Range(0, 16).Select(_ => history.SaveAsync(new()
        {
            Content = " Lorem\n中文 ", SourceApp = "Editor", SourceAppPath = @"C:\editor.exe"
        }));
        Assert.All(await Task.WhenAll(copies), actual => Assert.Equal(id, actual));

        var entry = Assert.IsType<ClipboardEntry>(await history.GetAsync(id));
        Assert.Equal(ClipboardContentType.RichText, entry.ContentType);
        Assert.Equal("<b> Lorem<br>中文 </b>", entry.HtmlContent);
        Assert.Equal(" Lorem\n中文 ", entry.Content);
        Assert.Equal("Editor", entry.SourceApp);
        Assert.Equal(@"C:\editor.exe", entry.SourceAppPath);
        Assert.Equal(start, entry.CreatedAt);
        Assert.Equal(profile.Clock.UnixTimeMilliseconds, entry.SortAt);
        Assert.Equal(entry.SortAt, entry.Timestamp);
        Assert.Equal(metadata.LastUsedAt, entry.LastUsedAt);
        Assert.Equal(metadata.TagsUpdatedAt, entry.TagsUpdatedAt);
        Assert.Equal(17, entry.UseCount);
        Assert.Equal("the note", entry.Note);
        Assert.Equal(new[] { "work", "客户" }, entry.Tags);
        Assert.Equal("""["work","客户"]""", profile.Scalar<string>("SELECT tags FROM clipboard_history"));
        Assert.Equal(2L, profile.Scalar<long>("SELECT COUNT(*) FROM entry_tags"));
        Assert.True(entry.IsPinned);
        Assert.Equal(30, entry.PinnedOrder);
        Assert.Equal("Ctrl+1", entry.ItemHotkey);
        Assert.True(entry.ItemHotkeyGlobal);
        Assert.Equal("Ctrl+2", entry.MoveToGroupHotkey);
        Assert.True(entry.MoveToGroupHotkeyGlobal);

        long differentHtml = await history.SaveAsync(entry with { Id = 0, HtmlContent = "<i> Lorem<br>中文 </i>", IsPinned = false, Tags = [] });
        Assert.NotEqual(id, differentHtml);
        Assert.Equal(id, (await history.QueryAsync(new(PageSize: 1))).Entries.Single().Id);

        const string share = "通过网盘分享的文件：年度报告\n链接: https://pan.baidu.com/s/tiez_2026?pwd=abcd";
        long shareId = await history.SaveAsync(new() { Content = share });
        var shared = (await history.GetAsync(shareId))!;
        Assert.Equal(ClipboardContentType.Url, shared.ContentType);
        Assert.Equal("年度报告", shared.Note);
        Assert.Equal(share, shared.Content);
    }

    [Fact]
    public async Task Searches_tier_rank_and_fallback_decrypts_rows_and_paginates_past_unavailable()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open(portable: false);
        var history = storage.History;
        long id = await history.SaveAsync(new()
        {
            Content = "secret body",
            Note = "回帖模板",
            Tags = ["password", "Work_%"]
        });
        string ciphertext = profile.Scalar<string>("SELECT content FROM clipboard_history WHERE id=$id", ("$id", id));
        Assert.StartsWith("enc1:", ciphertext);
        long exact = await history.SaveAsync(new() { Content = "body 2", Note = "mb" });
        long ordinary = await history.SaveAsync(new() { Content = "mb" });
        long bodyRanking = await history.SaveAsync(new() { Content = "secret body with suffix" });
        long broken = profile.Scalar<long>("SELECT max(id)+1 FROM clipboard_history");
        profile.Execute("""
            INSERT INTO clipboard_history(id,content_type,content,source_app,timestamp,preview,sort_at)
            VALUES($id,'text','enc1:broken','app',9999999999999,'broken',9999999999999)
            """, ("$id", broken));

        var mb = await history.QueryAsync(new("mb", PageSize: 1));
        Assert.Equal(exact, Assert.Single(mb.Entries).Id);
        Assert.NotNull(mb.Next);
        var mbSecond = await history.QueryAsync(new("mb", PageSize: 1, After: mb.Next));
        Assert.Equal(id, Assert.Single(mbSecond.Entries).Id);
        Assert.Null(mbSecond.Next);
        Assert.DoesNotContain(mb.Entries, value => value.Id == ordinary);
        Assert.Equal(id, Assert.Single((await history.QueryAsync(new(" note: htmb "))).Entries).Id);
        Assert.Equal(id, Assert.Single((await history.QueryAsync(new("note:huitiemoban"))).Entries).Id);
        Assert.Equal(new[] { exact, id }, (await history.QueryAsync(new("note:"))).Entries.Select(row => row.Id));
        Assert.Equal(id, Assert.Single((await history.QueryAsync(new("TAG: work_%"))).Entries).Id);
        Assert.Empty((await history.QueryAsync(new("tag: work"))).Entries);
        Assert.Empty((await history.QueryAsync(new("tag:"))).Entries);
        Assert.Equal(new[] { id, bodyRanking }, (await history.QueryAsync(new("secret body"))).Entries.Select(row => row.Id));
        Assert.Empty((await history.QueryAsync(new("secret body", ContentType: ClipboardContentType.Image))).Entries);

        var page = await history.QueryAsync(new(PageSize: 2, Sort: HistorySort.Recent));
        Assert.Contains(broken, page.UnavailableIds);
        Assert.Equal(new[] { bodyRanking, ordinary }, page.Entries.Select(row => row.Id));
        Assert.NotNull(page.Next);
        Assert.Equal(new[] { exact, id },
            (await history.QueryAsync(new(PageSize: 2, Sort: HistorySort.Recent, After: page.Next))).Entries.Select(row => row.Id));
        Assert.True((await history.GetAsync(broken))!.IsUnavailable);
        await Assert.ThrowsAsync<InvalidDataException>(() => history.SetTagsAsync(broken, ["sensitive"]));
        Assert.Equal("enc1:broken", profile.Scalar<string>("SELECT content FROM clipboard_history WHERE id=$id", ("$id", broken)));
        Assert.Equal(ciphertext, profile.Scalar<string>("SELECT content FROM clipboard_history WHERE id=$id", ("$id", id)));

        await history.SetTagsAsync(id, []);
        Assert.Equal("secret body", profile.Scalar<string>("SELECT content FROM clipboard_history WHERE id=$id", ("$id", id)));
    }

    [Fact]
    public async Task Tag_management_keeps_json_palette_and_sensitive_fields_in_the_same_transaction()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open(portable: false);
        var history = storage.History;
        long id = await history.SaveAsync(new()
        {
            ContentType = ClipboardContentType.RichText, Content = "enc1:literal",
            Preview = "literal preview", HtmlContent = "<b>保留</b>", Tags = ["old", "target"]
        });
        Assert.Equal("plain:enc1:literal", profile.Scalar<string>("SELECT content FROM clipboard_history"));
        await history.SaveTagAsync(new("empty", null));
        await history.SaveTagAsync(new("old", "#123456"));
        await history.SaveTagAsync(new("target", "#abcdef"));
        await history.RenameTagAsync("old", "target");
        Assert.Equal(new[] { "target" }, (await history.GetAsync(id))!.Tags);
        Assert.Contains(new SavedTag("target", "#abcdef"), await history.GetSavedTagsAsync());
        Assert.Contains(new SavedTag("empty", null), await history.GetSavedTagsAsync());
        Assert.DoesNotContain(await history.GetSavedTagsAsync(), tag => tag.Name == "old");

        profile.Clock.UnixTimeMilliseconds += 500;
        await history.RenameTagAsync("target", "PaSsWoRd");
        Assert.Equal("#abcdef", (await history.GetSavedTagsAsync()).Single(tag => tag.Name == "PaSsWoRd").Color);
        Assert.Equal("""["PaSsWoRd"]""", profile.Scalar<string>("SELECT tags FROM clipboard_history"));
        Assert.Equal("PaSsWoRd", profile.Scalar<string>("SELECT tag FROM entry_tags"));
        Assert.Equal(profile.Clock.UnixTimeMilliseconds, profile.Scalar<long>("SELECT tags_updated_at FROM clipboard_history"));
        foreach (string field in new[] { "content", "preview", "html_content" })
            Assert.StartsWith("enc1:", profile.Scalar<string>($"SELECT {field} FROM clipboard_history"));
        var entry = (await history.GetAsync(id))!;
        Assert.Equal("enc1:literal", entry.Content);
        Assert.Equal("literal preview", entry.Preview);
        Assert.Equal("<b>保留</b>", entry.HtmlContent);

        await history.DeleteTagAsync("PaSsWoRd");
        Assert.Equal("plain:enc1:literal", profile.Scalar<string>("SELECT content FROM clipboard_history"));
        Assert.Equal("<b>保留</b>", profile.Scalar<string>("SELECT html_content FROM clipboard_history"));
        Assert.Empty((await history.GetAsync(id))!.Tags);
        Assert.Equal(0L, profile.Scalar<long>("SELECT COUNT(*) FROM entry_tags"));
    }

    [Fact]
    public async Task Local_limit_respects_pin_tag_image_and_uses_sort_time_without_leaving_tombstones()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var history = storage.History;
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["app.persistent_limit_enabled"] = "false",
            ["app.persistent_limit"] = "1"
        });
        long evict = await history.SaveAsync(new() { Content = "oldest by sort", SortAt = 10, CreatedAt = 100 });
        long keep = await history.SaveAsync(new() { Content = "newest by sort", SortAt = 20, CreatedAt = 2 });
        long pinned = await history.SaveAsync(new() { Content = "pinned", SortAt = 1, IsPinned = true });
        long tagged = await history.SaveAsync(new() { Content = "tagged", SortAt = 2, Tags = ["keep"] });
        long image = await history.SaveAsync(new() { ContentType = ClipboardContentType.Image, Content = "missing.png", SortAt = 3 });
        Assert.Equal(0, await history.EnforceLimitAsync());
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.persistent_limit_enabled"] = "true" });
        Assert.Equal(1, await history.EnforceLimitAsync());
        Assert.Null(await history.GetAsync(evict));
        Assert.Equal(0L, profile.Scalar<long>("SELECT COUNT(*) FROM cloud_sync_tombstones"));
        Assert.Equal(new[] { pinned, keep, image, tagged }, (await history.QueryAsync(new())).Entries.Select(row => row.Id));

        Assert.Equal(1, await history.ClearFilteredAsync(new(Tag: "KEEP")));
        Assert.Null(await history.GetAsync(tagged));
        Assert.Equal(TierHash.Sync(ClipboardContentType.Text, "tagged"), profile.Scalar<long>("SELECT content_hash FROM cloud_sync_tombstones"));
        Assert.Equal(0L, profile.Scalar<long>("SELECT COUNT(*) FROM entry_tags"));
    }

    [Fact]
    public async Task User_delete_edit_and_readd_update_the_two_tombstone_identities()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var history = storage.History;
        long id = await history.SaveAsync(new() { Content = "hello", Tags = ["work"] });
        await history.EditAsync(id, ClipboardContentType.Text, "something else");
        Assert.Equal(1335831723L, profile.Scalar<long>("SELECT content_hash FROM cloud_sync_tombstones"));
        Assert.Equal(id.ToString(), (await storage.Settings.LoadAsync()).Get("cloud_sync_edited_ids"));
        Assert.Equal("something else", (await history.GetAsync(id))!.Content);
        Assert.Equal(new[] { "work" }, (await history.GetAsync(id))!.Tags);

        long now = profile.Clock.UnixTimeMilliseconds;
        profile.Execute("INSERT INTO cloud_sync_tombstones(content_type,content_hash,deleted_at) VALUES('text',$hash,$now)",
            ("$hash", unchecked((long)TierHash.Text("hello"))), ("$now", now - 1));
        await history.SaveAsync(new() { Content = "hello" });
        Assert.Equal(0L, profile.Scalar<long>("SELECT COUNT(*) FROM cloud_sync_tombstones"));
        long wireHash = TierHash.Sync(ClipboardContentType.Text, "something else");
        profile.Execute("INSERT INTO cloud_sync_tombstones(content_type,content_hash,deleted_at) VALUES('text',$hash,$now)",
            ("$hash", wireHash), ("$now", now + 1));
        await history.DeleteAsync(id);
        Assert.Equal(now + 1, profile.Scalar<long>("SELECT deleted_at FROM cloud_sync_tombstones"));
        Assert.Equal(wireHash, profile.Scalar<long>("SELECT content_hash FROM cloud_sync_tombstones"));
        Assert.Null(await history.GetAsync(id));
    }

    [Fact]
    public async Task Page_order_uses_pin_order_and_each_sort_mode_with_an_id_tiebreaker()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var history = storage.History;
        long p1 = await history.SaveAsync(new() { Content = "pin 1", IsPinned = true, PinnedOrder = 1, SortAt = 10 });
        long p2 = await history.SaveAsync(new() { Content = "pin 2", IsPinned = true, PinnedOrder = 2, SortAt = 11 });
        long a = await history.SaveAsync(new() { Content = "a", SortAt = 20, CreatedAt = 19, LastUsedAt = 50, UseCount = 8 });
        long b = await history.SaveAsync(new() { Content = "b", SortAt = 20, CreatedAt = 12, LastUsedAt = 40, UseCount = 12 });
        Assert.Equal(new[] { p2, p1, b, a }, await All(HistorySort.Activity));
        Assert.Equal(new[] { p2, p1, a, b }, await All(HistorySort.Created));
        Assert.Equal(new[] { p2, p1, a, b }, await All(HistorySort.LastUsed));
        Assert.Equal(new[] { p2, p1, b, a }, await All(HistorySort.Usage));
        Assert.Equal(new[] { p2, p1, b, a }, await All(HistorySort.Manual));
        Assert.Equal(new[] { b, a, p2, p1 }, await All(HistorySort.Recent));

        async Task<long[]> All(HistorySort sort)
        {
            var result = new List<long>();
            HistoryCursor? cursor = null;
            do
            {
                var page = await history.QueryAsync(new(PageSize: 1, Sort: sort, After: cursor));
                result.Add(Assert.Single(page.Entries).Id);
                cursor = page.Next;
            } while (cursor is not null);
            return result.ToArray();
        }
    }

    [Fact]
    public async Task Query_scans_beyond_a_full_unavailable_batch_and_caps_ranked_search_at_500()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        profile.Execute("""
            WITH RECURSIVE samples(n) AS (SELECT 1 UNION ALL SELECT n+1 FROM samples WHERE n<660)
            INSERT INTO clipboard_history(content_type,content,source_app,timestamp,preview,sort_at)
            SELECT 'text',CASE WHEN n>520 THEN 'enc1:bad' ELSE 'hit' END,'test',n,'preview',n FROM samples
            """);
        var page = await storage.History.QueryAsync(new(PageSize: 3, Sort: HistorySort.Recent));
        Assert.Equal(140, page.UnavailableIds.Count);
        Assert.Equal(new long[] { 520, 519, 518 }, page.Entries.Select(value => value.Id));
        Assert.All(page.Entries, value => Assert.Empty(value.Content));
        var first = await storage.History.QueryAsync(new("hit", PageSize: 499, IncludePayload: true));
        Assert.Equal(499, first.Entries.Count);
        Assert.Equal("hit", first.Entries[0].Content);
        Assert.NotNull(first.Next);
        var second = await storage.History.QueryAsync(new("hit", PageSize: 5, After: first.Next));
        Assert.Equal(21L, Assert.Single(second.Entries).Id);
        Assert.Null(second.Next);
        using var canceled = new CancellationTokenSource();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => storage.History.QueryAsync(new("hit"), canceled.Token));
    }

    [Fact]
    public async Task The_profile_has_one_writer_and_disposal_drains_accepted_writes()
    {
        using var profile = new TestProfile();
        var storage = await profile.Open();
        try
        {
            await Assert.ThrowsAsync<IOException>(() => profile.Open());
            var writes = Enumerable.Range(0, 24).Select(i => storage.History.SaveAsync(new() { Content = $"value {i}" })).ToArray();
            await storage.DisposeAsync();
            Assert.Equal(24, (await Task.WhenAll(writes)).Distinct().Count());
            await Assert.ThrowsAsync<ObjectDisposedException>(() => storage.History.SaveAsync(new() { Content = "after exit" }));
        }
        finally
        {
            await storage.DisposeAsync();
        }
        await using var reopened = await profile.Open();
        Assert.Equal(24, (await reopened.History.QueryAsync(new())).Entries.Count);
    }
}
