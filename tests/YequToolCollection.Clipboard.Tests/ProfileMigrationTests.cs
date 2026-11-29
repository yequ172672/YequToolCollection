using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class ProfileMigrationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_run_copies_committed_wal_and_managed_assets_and_upgrades_only_the_copy(bool redirect)
    {
        using var fixture = new TestProfile();
        string release = Path.Combine(fixture.DirectoryPath, "com.tiez.app");
        string source = redirect ? Path.Combine(fixture.DirectoryPath, "relocated") : release;
        string executable = Path.Combine(fixture.DirectoryPath, "program", "tiez-app.exe");
        Directory.CreateDirectory(release);
        if (redirect)
            await File.WriteAllTextAsync(Path.Combine(release, "datapath.txt"), source + "\n");
        string originalDatabase = Path.Combine(source, "clipboard.db");
        long id;
        var image = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///yH5BAEAAAAALAAAAAABAAEAAAIBRAA7");
        await using (var initial = await TierStorage.OpenAsync(source, createIfMissing: true))
        {
            id = await initial.History.SaveAsync(new() { Content = "private", Tags = ["sensitive"] });
            await initial.History.SaveAsync(new()
            {
                ContentType = ClipboardContentType.Image,
                Content = "data:image/gif;base64," + Convert.ToBase64String(image)
            });
        }
        string emoji = Path.Combine(source, "emoji_favorites", "example.gif");
        Directory.CreateDirectory(Path.GetDirectoryName(emoji)!);
        await File.WriteAllBytesAsync(emoji, image);
        byte[] original = await File.ReadAllBytesAsync(originalDatabase);
        string key = Path.Combine(source, "master.key.dpapi");
        byte[] originalKey = await File.ReadAllBytesAsync(key);

        // Hold a Tier-style WAL writer open so the captured v19 ledger and setting are in WAL.
        using var tier = TierStorage.OpenConnection(originalDatabase, SqliteOpenMode.ReadWrite);
        using (var tx = tier.BeginTransaction())
        {
            tx.Execute("""
                DROP INDEX idx_clipboard_history_recent;
                DELETE FROM schema_migrations WHERE version=20;
                INSERT INTO settings(key,value) VALUES('wal-only','committed');
                """);
            tx.Commit();
        }
        Assert.Equal(original, ReadShared(originalDatabase));
        string wal = originalDatabase + "-wal";
        byte[] originalWal = ReadShared(wal);

        var locator = new TierProfileLocator(fixture.DirectoryPath, fixture.DirectoryPath);
        locator.SaveSelection(source); // Old versions could point the app directly at TieZ.
        string own = Path.Combine(fixture.DirectoryPath, "ClipboardPlus");
        await using (var copy = await locator.OpenActiveAsync(executable))
        {
            Assert.Equal(own, copy.DirectoryPath);
            Assert.Equal("committed", (await copy.Settings.LoadAsync()).Get("wal-only"));
            Assert.Equal("private", (await copy.History.GetAsync(id))!.Content);
            Assert.Equal(originalKey, await File.ReadAllBytesAsync(Path.Combine(own, "master.key.dpapi")));
            Assert.Equal(image, await File.ReadAllBytesAsync(Path.Combine(own, "emoji_favorites", "example.gif")));
            var clips = await copy.History.QueryAsync(new(ContentType: ClipboardContentType.Image, IncludePayload: true));
            var importedImage = Assert.Single(clips.Entries);
            Assert.StartsWith(Path.Combine(own, "attachments") + Path.DirectorySeparatorChar, importedImage.Content);
            Assert.Equal(image, await File.ReadAllBytesAsync(importedImage.Content));
            await copy.History.DeleteAsync(importedImage.Id);
            Assert.True(File.Exists(Path.Combine(source, "attachments", Path.GetFileName(importedImage.Content))));
            Assert.Equal(20L, copy.Read(tx => tx.Scalar("SELECT MAX(version) FROM schema_migrations")));
        }

        Assert.Equal(original, ReadShared(originalDatabase));
        Assert.Equal(originalWal, ReadShared(wal));
        using var read = tier.BeginTransaction(deferred: true);
        Assert.Equal(19L, read.Scalar("SELECT MAX(version) FROM schema_migrations"));
        await using var reopened = await locator.OpenActiveAsync(executable);
        Assert.Empty((await reopened.History.QueryAsync(new(ContentType: ClipboardContentType.Image))).Entries);
    }

    private static byte[] ReadShared(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var bytes = new MemoryStream();
        file.CopyTo(bytes);
        return bytes.ToArray();
    }

    [Fact]
    public async Task Backup_restore_and_settings_migration_select_only_a_complete_profile()
    {
        using var fixture = new TestProfile();
        var locator = new TierProfileLocator(fixture.DirectoryPath, fixture.DirectoryPath);
        string executable = Path.Combine(fixture.DirectoryPath, "program", "tiez-app.exe");
        string backup = Path.Combine(fixture.DirectoryPath, "backup");
        string moved = Path.Combine(fixture.DirectoryPath, "moved");
        string restored = Path.Combine(fixture.DirectoryPath, "restored");
        long id;
        await using (var own = await locator.OpenActiveAsync(executable))
        {
            id = await own.History.SaveAsync(new() { Content = "before backup" });
            await own.BackupAsync(backup);
            await own.History.EditAsync(id, ClipboardContentType.Text, "after backup");
            await Assert.ThrowsAsync<IOException>(() => locator.MigrateAsync(own, backup));
            await locator.MigrateAsync(own, moved);
        }

        await using (var migrated = await locator.OpenActiveAsync(executable))
        {
            Assert.Equal(moved, migrated.DirectoryPath);
            Assert.Equal("after backup", (await migrated.History.GetAsync(id))!.Content);
        }
        await locator.RestoreAsync(backup, restored);
        await using var active = await locator.OpenActiveAsync(executable);
        Assert.Equal(restored, active.DirectoryPath);
        Assert.Equal("before backup", (await active.History.GetAsync(id))!.Content);
    }

    [Fact]
    public async Task Invalid_source_does_not_publish_a_database_and_disposable_override_ignores_it()
    {
        using var fixture = new TestProfile();
        string release = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "com.tiez.app")).FullName;
        await File.WriteAllTextAsync(Path.Combine(release, "clipboard.db"), "invalid database");
        var locator = new TierProfileLocator(fixture.DirectoryPath, fixture.DirectoryPath);
        string executable = Path.Combine(fixture.DirectoryPath, "program", "tiez-app.exe");
        await Assert.ThrowsAsync<SqliteException>(() => locator.OpenActiveAsync(executable));
        Assert.False(File.Exists(Path.Combine(fixture.DirectoryPath, "ClipboardPlus", "clipboard.db")));
        string isolated = Path.Combine(fixture.DirectoryPath, "isolated");
        await using var profile = await locator.OpenActiveAsync(executable, testProfileDirectory: isolated);
        Assert.Equal(isolated, profile.DirectoryPath);
        Assert.Empty((await profile.History.QueryAsync(new())).Entries);
    }

    [Fact]
    public async Task First_run_validates_and_upgrades_a_v1_copy_and_leaves_an_existing_profile_authoritative()
    {
        using var fixture = new TestProfile();
        using var source = new TestProfile();
        source.CreateTierFixture(1);
        source.Execute("""
            INSERT INTO clipboard_history(id,content_type,content,source_app,timestamp,preview)
            VALUES(44,'text','old Tier row','Tier',1234,'old Tier row')
            """);
        string release = Directory.CreateDirectory(Path.Combine(fixture.DirectoryPath, "com.tiez.app")).FullName;
        await File.WriteAllTextAsync(Path.Combine(release, "datapath.txt"), source.DirectoryPath);
        var locator = new TierProfileLocator(fixture.DirectoryPath, fixture.DirectoryPath);
        string executable = Path.Combine(fixture.DirectoryPath, "program", "tiez-app.exe");
        byte[] original = await File.ReadAllBytesAsync(source.DatabasePath);
        await using (var migrated = await locator.OpenActiveAsync(executable))
        {
            Assert.Equal(Path.Combine(fixture.DirectoryPath, "ClipboardPlus"), migrated.DirectoryPath);
            var row = await migrated.History.GetAsync(44);
            Assert.NotNull(row);
            Assert.Equal(("old Tier row", 1234L, 1234L), (row.Content, row.CreatedAt, row.SortAt));
            Assert.Equal(20L, migrated.Read(tx => tx.Scalar("SELECT COUNT(*) FROM schema_migrations")));
            await migrated.History.EditAsync(44, ClipboardContentType.Text, "local edit");
        }
        Assert.Equal(original, await File.ReadAllBytesAsync(source.DatabasePath));
        await File.WriteAllTextAsync(source.DatabasePath, "now invalid");
        await using var reopened = await locator.OpenActiveAsync(executable);
        Assert.Equal("local edit", (await reopened.History.GetAsync(44))!.Content);
    }
}
