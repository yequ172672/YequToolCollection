using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class AttachmentTests
{
    private static byte[] Gif(byte value) => [.. "GIF89a"u8, value, 1, 2, 3];
    private static string Data(byte[] bytes) => "data:image/png;base64," + Convert.ToBase64String(bytes);

    [Fact]
    public async Task Magic_bytes_and_limits_control_content_addressed_attachment_publication()
    {
        using var profile = new TestProfile();
        var store = new TierAttachmentStore(profile.DirectoryPath);
        byte[] bytes = Gif(42);
        string path = await store.SaveImageAsync(bytes);
        Assert.Equal(Path.Combine(profile.DirectoryPath, "attachments", $"img_{TierHash.Bytes(bytes):x}.gif"), path);
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Equal(path, await store.SaveImageAsync(bytes));
        File.WriteAllBytes(path, [1]);
        Assert.Equal(path, await store.SaveImageAsync(bytes));
        Assert.Equal(bytes, File.ReadAllBytes(path));
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!));
        Assert.Equal("png", TierAttachmentStore.DetectExtension([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]));
        Assert.Equal("jpg", TierAttachmentStore.DetectExtension([0xff, 0xd8, 0xff]));
        Assert.Equal("webp", TierAttachmentStore.DetectExtension("RIFFxxxxWEBP"u8));
        Assert.Equal("bmp", TierAttachmentStore.DetectExtension("BM"u8));
        await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveImageAsync(new byte[] { 1, 2, 3 }));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveImageAsync(new byte[TierAttachmentStore.MaximumImageBytes + 1]));
    }

    [Fact]
    public async Task Shared_rows_rich_html_and_markers_protect_the_file_until_last_delete()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open(portable: false);
        var history = storage.History;
        byte[] bytes = Gif(8);
        long a = await history.SaveAsync(new() { ContentType = ClipboardContentType.Image, Content = Data(bytes) });
        long b = await history.SaveAsync(new() { ContentType = ClipboardContentType.Image, Content = Data(bytes) }, deduplicate: false);
        string path = (await history.GetAsync(a))!.Content;
        Assert.EndsWith(".gif", path);
        Assert.Equal(path, (await history.GetAsync(b))!.Content);
        Assert.True((await history.GetAsync(a))!.IsExternal);
        Assert.Equal(unchecked((long)TierHash.Bytes(bytes)), (await history.GetAsync(a))!.ContentHash);
        long c = await history.SaveAsync(new()
        {
            ContentType = ClipboardContentType.RichText, Content = "rich",
            HtmlContent = $"""<p>rich<img src="{new Uri(path).AbsoluteUri}"></p>""", Tags = ["密码"]
        });
        long d = await history.SaveAsync(new()
        {
            ContentType = ClipboardContentType.RichText, Content = "fallback",
            HtmlContent = "<b>fallback</b><!--TIEZ_RICH_FORMATS:Zm9v--><!--TIEZ_RICH_IMAGE:" + Data(bytes) + "-->"
        });
        string html = (await history.GetAsync(d))!.HtmlContent!;
        Assert.Contains("<!--TIEZ_RICH_FORMATS:Zm9v-->", html);
        Assert.Contains("<!--TIEZ_RICH_IMAGE:" + path + "-->", html);

        await history.DeleteAsync(a);
        Assert.True(File.Exists(path));
        Assert.Equal(TierHash.Fnv1a(bytes), profile.Scalar<long>("SELECT content_hash FROM cloud_sync_tombstones WHERE content_type='image'"));
        await history.DeleteAsync(b);
        Assert.True(File.Exists(path));
        await history.DeleteAsync(c);
        Assert.True(File.Exists(path));
        await history.DeleteAsync(d);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Promotes_session_assets_and_never_deletes_originals_or_relocated_source()
    {
        using var original = new TestProfile();
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        byte[] bytes = Gif(51);
        string session = await storage.Attachments.SaveImageAsync(bytes, session: true);
        long id = await storage.History.SaveAsync(new()
        {
            Id = -1, ContentType = ClipboardContentType.Image, Content = session, IsPinned = true
        });
        Assert.True(id > 0);
        string promoted = (await storage.History.GetAsync(id))!.Content;
        Assert.NotEqual(session, promoted);
        Assert.Equal(bytes, File.ReadAllBytes(promoted));
        await storage.History.SweepAttachmentsAsync(liveSession: []);
        Assert.False(File.Exists(session));
        Assert.True(File.Exists(promoted));

        string oldAttachment = await new TierAttachmentStore(original.DirectoryPath).SaveImageAsync(bytes);
        profile.Execute("UPDATE clipboard_history SET content=$source WHERE id=$id", ("$source", oldAttachment), ("$id", id));
        Assert.Equal(promoted, (await storage.History.GetAsync(id))!.Content);
        long richId = await storage.History.SaveAsync(new() { ContentType = ClipboardContentType.RichText, Content = "relocated" });
        string storedHtml = $"""<img src="{new Uri(oldAttachment).AbsoluteUri}"><!--TIEZ_RICH_IMAGE:{oldAttachment}-->""";
        profile.Execute("UPDATE clipboard_history SET html_content=$html WHERE id=$id", ("$html", storedHtml), ("$id", richId));
        var rich = (await storage.History.GetAsync(richId))!;
        Assert.Equal($"""<img src="{new Uri(promoted).AbsoluteUri}"><!--TIEZ_RICH_IMAGE:{promoted}-->""", rich.HtmlContent);
        Assert.Equal(storedHtml, profile.Scalar<string>("SELECT html_content FROM clipboard_history WHERE id=$id", ("$id", richId)));
        await storage.History.DeleteAsync(id);
        Assert.True(File.Exists(promoted));
        await storage.History.DeleteAsync(richId);
        Assert.False(File.Exists(promoted));
        Assert.True(File.Exists(oldAttachment));

        string externalDrop = Path.Combine(original.DirectoryPath, "original.gif");
        File.WriteAllBytes(externalDrop, bytes);
        long fileId = await storage.History.SaveAsync(new() { ContentType = ClipboardContentType.File, Content = externalDrop, IsExternal = true });
        await storage.History.DeleteAsync(fileId);
        Assert.True(File.Exists(externalDrop));
    }

    [Fact]
    public async Task Failed_insert_keeps_staged_orphan_and_gc_retains_it_while_a_reference_is_unreadable()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        profile.Execute("""
            CREATE TRIGGER fail_insert BEFORE INSERT ON clipboard_history BEGIN SELECT RAISE(ABORT,'failed'); END
            """);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => storage.History.SaveAsync(
            new() { ContentType = ClipboardContentType.Image, Content = Data(Gif(22)) }));
        string path = Assert.Single(Directory.GetFiles(Path.Combine(profile.DirectoryPath, "attachments")));
        Assert.Equal(0L, profile.Scalar<long>("SELECT COUNT(*) FROM clipboard_history"));
        profile.Execute("""
            DROP TRIGGER fail_insert;
            INSERT INTO clipboard_history(content_type,content,source_app,timestamp,preview,html_content)
                VALUES('rich_text','plain','test',0,'test','enc1:broken')
            """);
        await storage.History.SweepAttachmentsAsync(durableOrphanCutoffUtc: DateTime.UtcNow.AddMinutes(1));
        Assert.True(File.Exists(path));
        profile.Execute("UPDATE clipboard_history SET html_content=NULL");
        await storage.History.SweepAttachmentsAsync(durableOrphanCutoffUtc: DateTime.UtcNow.AddMinutes(1));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public async Task Image_retention_uses_creation_age_preserves_tagged_pinned_and_honors_keep_images()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        long now = profile.Clock.UnixTimeMilliseconds;
        long cutoff = now - 3_600_000;
        var history = storage.History;
        long old = await Add(1, cutoff, []);
        long fresh = await Add(2, cutoff + 1, []);
        long tagged = await Add(3, cutoff, ["keep"]);
        long pinned = await Add(4, cutoff, []);
        await history.SetPinnedAsync(pinned, true);
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["app.image_retention_hours"] = "0",
            ["app.keep_images"] = "true"
        });
        Assert.Equal(0, await history.ExpireImagesAsync());
        await storage.Settings.SaveAsync(new Dictionary<string, string> { ["app.keep_images"] = "false" });
        Assert.Equal(1, await history.ExpireImagesAsync());
        Assert.Null(await history.GetAsync(old));
        Assert.NotNull(await history.GetAsync(fresh));
        Assert.NotNull(await history.GetAsync(tagged));
        Assert.NotNull(await history.GetAsync(pinned));
        Assert.Equal(TierHash.Fnv1a(Gif(1)), profile.Scalar<long>("SELECT content_hash FROM cloud_sync_tombstones"));

        Task<long> Add(byte image, long created, string[] tags) => history.SaveAsync(new()
        {
            ContentType = ClipboardContentType.Image, Content = Data(Gif(image)), CreatedAt = created, SortAt = now, Tags = tags
        });
    }
}
