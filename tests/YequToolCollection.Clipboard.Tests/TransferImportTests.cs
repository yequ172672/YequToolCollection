using System.IO.Compression;
using System.Text;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class TransferImportTests
{
    private const string Password = "long-tier-password";

    [Fact]
    public void Transfer_v1_matches_independent_aes_gcm_vector()
    {
        byte[] independent = Convert.FromHexString(
            "5449455a58465201000102030405060708090a0b0c0d0e0f101112131415161718191a1b976ec0a76a7dba19e560288de3e55ca57b6f4f15af07bf55501eff610ba0");
        Assert.Equal("Tier v1 验证", Encoding.UTF8.GetString(TiezxTransfer.Unseal(independent, Password)));
        foreach (int offset in new[] { 7, 8, 24, 36, independent.Length - 1 })
        {
            byte[] changed = (byte[])independent.Clone();
            changed[offset] ^= 1;
            Assert.Throws<InvalidDataException>(() => TiezxTransfer.Unseal(changed, Password));
        }
        Assert.Throws<ArgumentException>(() => TiezxTransfer.Seal("short"u8, "short"));
    }

    [Fact]
    public async Task Transfer_round_trip_keeps_v1_metadata_and_rolls_back_a_failed_insert()
    {
        using var from = new TestProfile();
        using var to = new TestProfile();
        await using var source = await from.Open(portable: false);
        await using var target = await to.Open(portable: false);
        string archive = Path.Combine(from.DirectoryPath, "history.tiezx");
        string html = RichClipboardFormats.Pack("<p>第一个</p>", [new("Rich Text Format", "{\\rtf1 test}"u8.ToArray())]);
        await source.History.SaveAsync(new()
        {
            Content = "enc1:literal", ContentType = ClipboardContentType.RichText, HtmlContent = html,
            Preview = "plain:literal", Tags = ["sensitive", "work"], Note = "note", ItemHotkey = "Ctrl+F3",
            SourceApp = "Office", SourceAppPath = @"C:\Office.exe", IsPinned = true, PinnedOrder = 77,
            CreatedAt = 100, SortAt = 200, LastUsedAt = 250, UseCount = 3
        });
        await source.History.SaveAsync(new() { Content = "second" });
        await source.History.SaveAsync(new() { Content = @"D:\example.txt", ContentType = ClipboardContentType.File, IsExternal = true });

        var exporter = new TiezxTransfer(source);
        Assert.Equal(new(2, 1), await exporter.ExportAsync(archive, Password));
        var bytes = await File.ReadAllBytesAsync(archive);
        using var plain = JsonDocument.Parse(TiezxTransfer.Unseal(bytes, Password));
        var row = plain.RootElement.GetProperty("entries")[0];
        Assert.Equal(0, row.GetProperty("id").GetInt64());
        Assert.Equal("enc1:literal", row.GetProperty("content").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("source_app_path").ValueKind);
        Assert.False(row.TryGetProperty("item_hotkey", out _));
        await Assert.ThrowsAsync<IOException>(() => exporter.ExportAsync(archive, Password));
        Assert.Equal(bytes, await File.ReadAllBytesAsync(archive));

        var importer = new TiezxTransfer(target);
        await Assert.ThrowsAsync<InvalidOperationException>(() => importer.ImportAsync(archive, Password, false));
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportAsync(archive, "wrong-tier-password", true));
        to.Execute("""
            CREATE TRIGGER reject_second BEFORE INSERT ON clipboard_history
            WHEN NEW.content='second' BEGIN SELECT RAISE(ABORT,'fixture'); END;
            """);
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => importer.ImportAsync(archive, Password, true));
        Assert.Empty((await target.History.QueryAsync(new())).Entries);
        to.Execute("DROP TRIGGER reject_second");
        Assert.Equal(new(2, 1), await importer.ImportAsync(archive, Password, true));
        var imported = Assert.Single((await target.History.QueryAsync(new(Tag: "work", IncludePayload: true))).Entries);
        Assert.Equal("enc1:literal", imported.Content);
        Assert.Equal("plain:literal", imported.Preview);
        Assert.Equal(html, imported.HtmlContent);
        Assert.Equal(("note", 100L, 200L, 250L, 3L, 77L),
            (imported.Note, imported.CreatedAt, imported.SortAt, imported.LastUsedAt, imported.UseCount, imported.PinnedOrder));
        Assert.StartsWith("enc1:", to.Scalar<string>("SELECT content FROM clipboard_history WHERE id=$id", ("$id", imported.Id)));
    }

    [Fact]
    public async Task Authenticated_archive_with_unsupported_row_is_rejected_before_import()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        string archive = Path.Combine(fixture.DirectoryPath, "invalid.tiezx");
        byte[] content = TiezxTransfer.Seal("""
            {"entries":[
              {"id":0,"content_type":"text","content":"valid","source_app":"TieZ","timestamp":100,"preview":"valid","is_pinned":false},
              {"id":0,"content_type":"file","content":"external path","source_app":"TieZ","timestamp":100,"preview":"unsupported","is_pinned":false}
            ],"excluded":0}
            """u8, Password);
        await File.WriteAllBytesAsync(archive, content);
        await Assert.ThrowsAsync<InvalidDataException>(() => new TiezxTransfer(storage).ImportAsync(archive, Password, true));
        Assert.Empty((await storage.History.QueryAsync(new())).Entries);
    }

    [Fact]
    public void Ditto_discovery_validates_supported_extensions_schema_and_order_without_modifying_sources()
    {
        using var fixture = new TestProfile();
        string[] paths = ["Ditto.DB", "portable.db3", "selected.dto", "unrelated.db", "damaged.dto", "skipped.sqlite"];
        for (int i = 0; i < paths.Length; i++)
            paths[i] = Path.Combine(fixture.DirectoryPath, paths[i]);
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        foreach (int index in new[] { 0, 1, 2, 3, 5 })
        {
            using (var db = TierStorage.OpenConnection(paths[index], SqliteOpenMode.ReadWriteCreate))
            using (var sql = db.CreateCommand())
            {
                sql.CommandText = index == 3 ? "CREATE TABLE Main(other TEXT);" : """
                    CREATE TABLE Main(lID INTEGER PRIMARY KEY, mText TEXT);
                    CREATE TABLE Data(lParentID INTEGER, strClipBoardFormat TEXT, ooData BLOB);
                    """;
                sql.ExecuteNonQuery();
            }
            File.SetLastWriteTimeUtc(paths[index], baseTime.AddMinutes(index));
        }
        File.WriteAllText(paths[4], "not SQLite");
        byte[][] original = paths.Select(File.ReadAllBytes).ToArray();
        Assert.Equal([paths[2], paths[1], paths[0]], DittoImporter.DiscoverLocations(
            [fixture.DirectoryPath, paths[0], Path.Combine(fixture.DirectoryPath, "missing.db3")]));
        for (int i = 0; i < paths.Length; i++)
            Assert.Equal(original[i], File.ReadAllBytes(paths[i]));
    }

    [Fact]
    public async Task Ditto_reads_hierarchy_clipboard_formats_times_pins_and_shortcuts()
    {
        using var from = new TestProfile();
        using var to = new TestProfile();
        from.Execute("""
            CREATE TABLE Main(lID INTEGER PRIMARY KEY,mText TEXT,lDate INTEGER,lDontAutoDelete INTEGER,bIsGroup INTEGER,
              lParentID INTEGER,stickyClipOrder REAL,stickyClipGroupOrder REAL,QuickPasteText TEXT,lShortCut INTEGER,
              globalShortCut INTEGER,lastPasteDate INTEGER,MoveToGroupShortCut INTEGER,GlobalMoveToGroupShortCut INTEGER);
            CREATE TABLE Data(lID INTEGER PRIMARY KEY,lParentID INTEGER,strClipBoardFormat TEXT,ooData BLOB);
            INSERT INTO Main(lID,mText,bIsGroup,lParentID) VALUES(1,'Work',1,-1),(2,'Daily',1,1);
            INSERT INTO Main VALUES(3,'description',1700000000,0,0,2,NULL,2.5,' quick ',577,1,1700000010,1090,0);
            INSERT INTO Main(lID,mText,bIsGroup,lParentID) VALUES(4,'files',0,-1),(5,'unsupported',0,-1);
            """);
        Add(3, "CF_UNICODETEXT", Encoding.Unicode.GetBytes(" 保留空格 \0"));
        Add(3, "HTML Format", CfHtmlCodec.Encode("<div>保留空格</div>"));
        byte[] named = [0, 37, 255];
        Add(3, "Vendor.Format", named);
        Add(4, "CF_HDROP", Win32ClipboardCodecs.EncodeDropFiles([@"C:\demo.txt", @"C:\demo.mp4"]));
        Add(5, "CF_BITMAP", [1]);
        byte[] original = await File.ReadAllBytesAsync(from.DatabasePath);

        await using var target = await to.Open();
        var importer = new DittoImporter(target);
        var report = await importer.ImportAsync(from.DatabasePath);
        Assert.Equal((3, 3, 0, 1), (report.Scanned, report.Imported, report.Duplicates, report.Unsupported));
        Assert.Single(report.Warnings);
        var page = await target.History.QueryAsync(new(IncludePayload: true));
        var rich = Assert.Single(page.Entries, row => row.ContentType == ClipboardContentType.RichText);
        Assert.Equal(" 保留空格 ", rich.Content);
        Assert.Equal("Ditto · Work / Daily", Assert.Single(rich.Tags));
        Assert.Equal("quick", rich.Note);
        Assert.True(rich.IsPinned);
        Assert.Equal((2500000L, 1700000000000L, 1700000010000L), (rich.PinnedOrder, rich.CreatedAt, rich.LastUsedAt));
        Assert.Equal(("Ctrl+A", true, "Alt+B", false),
            (rich.ItemHotkey, rich.ItemHotkeyGlobal, rich.MoveToGroupHotkey, rich.MoveToGroupHotkeyGlobal));
        var custom = Assert.Single(RichClipboardFormats.Unpack(rich.HtmlContent!).Formats);
        Assert.Equal("Vendor.Format", custom.Name);
        Assert.Equal(named, custom.Bytes.ToArray());
        Assert.Contains(page.Entries, row => row.ContentType == ClipboardContentType.File && row.Content == @"C:\demo.txt");
        Assert.Contains(page.Entries, row => row.ContentType == ClipboardContentType.Video && row.Content == @"C:\demo.mp4");
        var again = await importer.ImportAsync(from.DatabasePath);
        Assert.Equal((0, 3), (again.Imported, again.Duplicates));
        Assert.Equal(original, await File.ReadAllBytesAsync(from.DatabasePath));

        void Add(int parent, string label, byte[] bytes) => from.Execute(
            "INSERT INTO Data(lParentID,strClipBoardFormat,ooData) VALUES($id,$format,$bytes)",
            ("$id", parent), ("$format", label), ("$bytes", bytes));
    }

    [Fact]
    public async Task Ditto_supports_compressed_export_and_rejects_other_schemas()
    {
        using var from = new TestProfile();
        using var to = new TestProfile();
        from.Execute("""
            CREATE TABLE Main(lID INTEGER PRIMARY KEY,mText TEXT,lVersion INTEGER);
            CREATE TABLE Data(lID INTEGER PRIMARY KEY,lParentID INTEGER,strClipBoardFormat TEXT,ooData BLOB,lOriginalSize INTEGER);
            INSERT INTO Main VALUES(1,'compressed',1);
            """);
        byte[] text = Encoding.Unicode.GetBytes("compressed\0");
        using var buffer = new MemoryStream();
        using (var compression = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
            compression.Write(text);
        from.Execute("INSERT INTO Data VALUES(1,1,'CF_UNICODETEXT',$blob,$length)",
            ("$blob", buffer.ToArray()), ("$length", text.Length));

        await using var target = await to.Open();
        var importer = new DittoImporter(target);
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.ImportAsync(to.DatabasePath));
        Assert.Equal(1, (await importer.ImportAsync(from.DatabasePath)).Imported);
        Assert.Equal("compressed", Assert.Single((await target.History.QueryAsync(new(IncludePayload: true))).Entries).Content);
    }

    [Fact]
    public async Task Ditto_rolls_back_staged_images_if_a_later_row_fails_and_retries_cleanly()
    {
        using var from = new TestProfile();
        using var to = new TestProfile();
        from.Execute("""
            CREATE TABLE Main(lID INTEGER PRIMARY KEY,mText TEXT,lDate INTEGER);
            CREATE TABLE Data(lID INTEGER PRIMARY KEY,lParentID INTEGER,strClipBoardFormat TEXT,ooData BLOB);
            INSERT INTO Main VALUES(1,'image',1700000000),(2,'text',1700000001);
            """);
        byte[] png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aGBsAAAAASUVORK5CYII=");
        from.Execute("""
            INSERT INTO Data VALUES(1,1,'PNG',$png),(2,2,'CF_UNICODETEXT',$text)
            """, ("$png", png), ("$text", Encoding.Unicode.GetBytes("reject this row\0")));
        byte[] original = await File.ReadAllBytesAsync(from.DatabasePath);

        await using var destination = await to.Open();
        to.Execute("""
            CREATE TRIGGER reject_ditto_text BEFORE INSERT ON clipboard_history
            WHEN NEW.content_type='text' BEGIN SELECT RAISE(ABORT,'fixture'); END;
            """);
        var importer = new DittoImporter(destination);
        await Assert.ThrowsAsync<SqliteException>(() => importer.ImportAsync(from.DatabasePath));
        Assert.Empty((await destination.History.QueryAsync(new())).Entries);
        string attachments = Path.Combine(to.DirectoryPath, "attachments");
        Assert.True(Directory.Exists(attachments));
        Assert.Empty(Directory.EnumerateFiles(attachments));

        to.Execute("DROP TRIGGER reject_ditto_text");
        Assert.Equal(2, (await importer.ImportAsync(from.DatabasePath)).Imported);
        var row = Assert.Single((await destination.History.QueryAsync(new(ContentType: ClipboardContentType.Image, IncludePayload: true))).Entries);
        Assert.True(row.IsExternal);
        Assert.Equal(Assert.Single(Directory.EnumerateFiles(attachments)), row.Content);
        Assert.Equal(png, await File.ReadAllBytesAsync(row.Content));
        Assert.Equal(original, await File.ReadAllBytesAsync(from.DatabasePath));
    }
}
