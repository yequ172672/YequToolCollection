using System.Security.Cryptography;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class TierMigrationsTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(5)]
    [InlineData(13)]
    [InlineData(19)]
    public async Task Upgrades_reference_fixtures_and_preserves_existing_data(int version)
    {
        using var profile = new TestProfile();
        profile.CreateTierFixture(version);
        Assert.Equal(version, TierSchemaReader.InspectCompatibility(profile.DatabasePath));
        profile.Execute("""
            INSERT INTO clipboard_history(id,content_type,content,source_app,timestamp,preview)
              VALUES(9,'text','  preserve me  ','Tier',123,'preview');
            INSERT INTO settings(key,value) VALUES('app.hotkey',''),('unknown','opaque'),
                ('app.sound_volume','70'),('app.rich_text_snapshot_preview','true'),('app.paste_method','shift_insert'),
                ('app.rich_paste_hotkey',''),('app.plain_paste_hotkey','   ');
            """);
        if (version == 5)
            profile.Execute("""
                UPDATE clipboard_history SET tags='["work","work","   "," 客户 "]';
                INSERT INTO clipboard_history(id,content_type,content,source_app,timestamp,preview,tags)
                  VALUES(10,'text','malformed tags','Tier',124,'bad','["discard",null]');
                """);
        if (version >= 13)
            profile.Execute("""
                UPDATE clipboard_history SET item_hotkey='Ctrl+1',item_hotkey_global=1,
                   move_to_group_hotkey='Ctrl+2',move_to_group_hotkey_global=1,last_used_at=800;
                """);
        if (version == 19)
            profile.Execute("UPDATE clipboard_history SET created_at=100,sort_at=123");

        await Verify();
        await Verify();
        Assert.Equal("ok", profile.Scalar<string>("PRAGMA integrity_check"));
        Assert.Equal("1,2,3,4,5,6,7,8,9,10,11,12,13,14,15,16,17,18,19,20",
            profile.Scalar<string>("SELECT group_concat(version,',') FROM (SELECT version FROM schema_migrations ORDER BY version)"));
        Assert.Equal(new TierSchemaVersion(0, 20), TierSchemaReader.Read(profile.DatabasePath));
        Assert.Single(Directory.GetDirectories(profile.DirectoryPath, "pre-upgrade-*"));
        string backup = Path.Combine(Directory.GetDirectories(profile.DirectoryPath, "pre-upgrade-*")[0], "clipboard.db");
        Assert.Equal(version, TierSchemaReader.InspectCompatibility(backup));

        async Task Verify()
        {
            await using var storage = await profile.Open();
            var settings = await storage.Settings.LoadAsync();
            Assert.Equal("", settings.Get("app.hotkey"));
            Assert.Equal("opaque", settings.Get("unknown"));
            Assert.False(settings.Enabled("app.persistent"));
            Assert.False(settings.Enabled("app.arrow_key_selection"));
            Assert.True(settings.Enabled("app.move_to_top_after_paste"));
            Assert.True(settings.Enabled("app.privacy_protection"));
            Assert.True(settings.Enabled("app.follow_mouse"));
            Assert.False(await storage.Settings.ConsumeAutostartPendingAsync());
            Assert.Equal(version < 16 ? "0.7" : "70", settings.Get("app.sound_volume"));
            Assert.Equal(version >= 17, settings.Enabled("app.rich_text_snapshot_preview"));
            Assert.Equal(version < 18 ? "auto" : "shift_insert", settings.Get("app.paste_method"));
            Assert.Equal(version < 19 ? "" : "   ", settings.Get("app.plain_paste_hotkey"));
            Assert.Equal(version >= 19 ? "" : null, settings.Get("app.rich_paste_hotkey"));
            var entry = Assert.IsType<ClipboardEntry>(await storage.History.GetAsync(9));
            Assert.Equal("  preserve me  ", entry.Content);
            Assert.Equal(version == 19 ? 100 : 123, entry.CreatedAt);
            Assert.Equal(123, entry.Timestamp);
            Assert.Equal(123, entry.SortAt);
            Assert.Equal(version >= 13 ? 800 : 0, entry.LastUsedAt);
            Assert.Equal(version >= 13 ? "Ctrl+1" : "", entry.ItemHotkey);
            Assert.Equal(version >= 13, entry.ItemHotkeyGlobal);
            Assert.Equal(version >= 13 ? "Ctrl+2" : "", entry.MoveToGroupHotkey);
            Assert.Equal(version >= 13, entry.MoveToGroupHotkeyGlobal);
            if (version == 5)
            {
                Assert.Equal(2L, profile.Scalar<long>("SELECT COUNT(*) FROM entry_tags"));
                Assert.Equal(" 客户 ", profile.Scalar<string>("SELECT tag FROM entry_tags WHERE tag<>'work'"));
            }
        }
    }

    [Fact]
    public async Task Fresh_schema_matches_independent_v20_contract_and_seeds_once()
    {
        using var fixture = new TestProfile();
        fixture.CreateTierFixture(20);
        var digest = SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath));
        Assert.Equal(20, TierSchemaReader.InspectCompatibility(fixture.DatabasePath));
        Assert.Equal(digest, SHA256.HashData(File.ReadAllBytes(fixture.DatabasePath)));

        using var profile = new TestProfile();
        await using (var storage = await profile.Open())
        {
            Assert.Equal(1, storage.AutoVacuumMode);
            Assert.Equal("wal", profile.Scalar<string>("PRAGMA journal_mode"));
            Assert.Equal("ok", profile.Scalar<string>("PRAGMA integrity_check"));
            var settings = await storage.Settings.LoadAsync();
            Assert.Equal(79, settings.Values.Count);
            Assert.DoesNotContain(settings.Values.Keys, key => key.StartsWith("ai_", StringComparison.Ordinal));
            Assert.True(settings.Enabled("app.persistent"));
            Assert.True(settings.Enabled("app.arrow_key_selection"));
            Assert.False(settings.Enabled("app.move_to_top_after_paste"));
            Assert.False(settings.Enabled("app.privacy_protection"));
            Assert.False(settings.Enabled("app.follow_mouse"));
            Assert.Equal("mica", settings.Get("app.theme"));
            Assert.Equal("Alt+C", settings.Get("app.hotkey"));
            Assert.Equal("Alt+V", settings.Get("app.sequential_hotkey"));
            Assert.Equal("Alt+Shift+V", settings.Get("app.plain_paste_hotkey"));
            Assert.Equal("Alt+F", settings.Get("app.search_hotkey"));
            Assert.Equal("""{"text":true,"image":true,"file_path":true,"emoji":true}""", settings.Get("cloud_sync_content_prefs"));
            Assert.Equal("auto", settings.Get("app.paste_method"));
            Assert.Equal(new[] { "sensitive", "密码" }, (await storage.History.GetSavedTagsAsync()).Select(tag => tag.Name));
            Assert.True(await storage.Settings.ConsumeAutostartPendingAsync());
            Assert.False(await storage.Settings.ConsumeAutostartPendingAsync());
        }

        await using var reopened = await profile.Open();
        Assert.False(await reopened.Settings.ConsumeAutostartPendingAsync());
        Assert.Equal(Schema(fixture), Schema(profile));

        static string[] Schema(TestProfile source)
        {
            using var conn = source.Connect(SqliteOpenMode.ReadOnly);
            using var tx = conn.BeginTransaction(deferred: true);
            var tables = tx.Read("SELECT name FROM sqlite_schema WHERE type='table' ORDER BY name", row => row.GetString(0));
            var data = new List<string>();
            foreach (string table in tables)
            {
                data.Add(table);
                data.AddRange(tx.Read("""SELECT cid,name,type,"notnull",dflt_value,pk FROM pragma_table_info($table)""",
                    Row, ("$table", table)));
                var indexes = tx.Read("""SELECT name,"unique",origin,partial FROM pragma_index_list($table) ORDER BY name""",
                    Row, ("$table", table));
                foreach (string index in indexes)
                {
                    data.Add(index);
                    data.AddRange(tx.Read("""SELECT seqno,cid,name,"desc",coll,"key" FROM pragma_index_xinfo($index)""",
                        Row, ("$index", index.Split('|')[0])));
                }
            }
            return data.ToArray();
        }

        static string Row(SqliteDataReader row) =>
            string.Join('|', Enumerable.Range(0, row.FieldCount).Select(i => row.IsDBNull(i) ? "<null>" : row.GetValue(i)));
    }

    [Theory]
    [InlineData("DELETE FROM schema_migrations WHERE version=12", "gap")]
    [InlineData("INSERT INTO schema_migrations(version) VALUES(21)", "Unsupported")]
    [InlineData("DROP TABLE schema_migrations", "missing")]
    [InlineData("DROP INDEX idx_clipboard_history_recent; CREATE INDEX idx_clipboard_history_recent ON clipboard_history(sort_at,id)", "idx_clipboard_history_recent")]
    [InlineData("CREATE UNIQUE INDEX added_constraint ON clipboard_history(content)", "added_constraint")]
    [InlineData("DROP INDEX idx_clipboard_history_item_hotkey; CREATE INDEX idx_clipboard_history_item_hotkey ON clipboard_history(item_hotkey) WHERE item_hotkey != 'x'", "idx_clipboard_history_item_hotkey")]
    public async Task Refuses_unrecognized_schemas_without_touching_the_file(string modification, string error)
    {
        using var profile = new TestProfile();
        profile.CreateTierFixture(20);
        profile.Execute(modification);
        var before = SHA256.HashData(File.ReadAllBytes(profile.DatabasePath));
        Assert.Contains(error, (await Assert.ThrowsAsync<InvalidDataException>(() => profile.Open())).Message);
        Assert.Equal(before, SHA256.HashData(File.ReadAllBytes(profile.DatabasePath)));
    }

    [Fact]
    public async Task Repairs_only_the_documented_note_ledger_drift()
    {
        using var profile = new TestProfile();
        profile.CreateTierFixture(20);
        profile.Execute("ALTER TABLE clipboard_history DROP COLUMN note; DELETE FROM schema_migrations WHERE version=11");
        await using (var storage = await profile.Open())
            Assert.Equal(1L, profile.Scalar<long>("SELECT COUNT(*) FROM schema_migrations WHERE version=11"));
        await using var reopened = await profile.Open();
        Assert.Equal(20, TierSchemaReader.InspectCompatibility(profile.DatabasePath));
    }

    [Fact]
    public void A_failed_ledger_insert_rolls_back_the_same_step()
    {
        using var profile = new TestProfile();
        profile.CreateTierFixture(3);
        profile.Execute("""
            CREATE TRIGGER reject_step BEFORE INSERT ON schema_migrations
            WHEN NEW.version=4 BEGIN SELECT RAISE(ABORT,'test failure'); END
            """);
        using var conn = profile.Connect();
        Assert.Contains("migration 4", Assert.Throws<InvalidDataException>(() => TierMigrations.Apply(conn, 3)).Message);
        Assert.Equal(0L, profile.Scalar<long>("SELECT COUNT(*) FROM sqlite_schema WHERE name='saved_tags'"));
        Assert.Equal(3L, profile.Scalar<long>("SELECT MAX(version) FROM schema_migrations"));
    }
}
