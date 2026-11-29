using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Clipboard.Tests;

internal sealed class TestProfile : IDisposable
{
    public string DirectoryPath { get; } = Directory.CreateTempSubdirectory("ClipboardPlus-test-").FullName;
    public string DatabasePath => Path.Combine(DirectoryPath, "clipboard.db");
    public string KeyPath => Path.Combine(DirectoryPath, "master.key.dpapi");
    public TestClock Clock { get; } = new();
    public Task<TierStorage> Open(bool portable = true) =>
        TierStorage.OpenAsync(DirectoryPath, createIfMissing: true, portable: portable, clock: Clock);
    public SqliteConnection Connect(SqliteOpenMode mode = SqliteOpenMode.ReadWriteCreate) =>
        TierStorage.OpenConnection(DatabasePath, mode);

    public int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Connect();
        using var tx = connection.BeginTransaction();
        int changed = tx.Execute(sql, parameters);
        tx.Commit();
        return changed;
    }

    public T Scalar<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = Connect(SqliteOpenMode.ReadOnly);
        using var tx = connection.BeginTransaction(deferred: true);
        return (T)tx.Scalar(sql, parameters)!;
    }

    public void CreateTierFixture(int version)
    {
        using var resource = typeof(TestProfile).Assembly.GetManifestResourceStream("YequToolCollection.Clipboard.Tests.TierV20.sql");
        using var reader = new StreamReader(resource!);
        Execute("PRAGMA auto_vacuum=FULL; " + reader.ReadToEnd());
        Execute("""
            WITH RECURSIVE ledger(v) AS (SELECT 1 UNION ALL SELECT v+1 FROM ledger WHERE v<$version)
            INSERT INTO schema_migrations(version) SELECT v FROM ledger
            """, ("$version", version));

        if (version < 20)
            Execute("DROP INDEX idx_clipboard_history_recent");
        if (version < 15)
            Execute("ALTER TABLE clipboard_history DROP COLUMN tags_updated_at");
        if (version < 14)
            Execute("""
                DROP INDEX idx_clipboard_history_sort_order;
                DROP INDEX idx_clipboard_history_type_sort_order;
                ALTER TABLE clipboard_history DROP COLUMN sort_at;
                ALTER TABLE clipboard_history DROP COLUMN created_at;
                """);
        if (version < 13)
            Execute("""
                DROP INDEX idx_clipboard_history_last_used_at;
                DROP INDEX idx_clipboard_history_item_hotkey;
                ALTER TABLE clipboard_history DROP COLUMN move_to_group_hotkey_global;
                ALTER TABLE clipboard_history DROP COLUMN move_to_group_hotkey;
                ALTER TABLE clipboard_history DROP COLUMN last_used_at;
                ALTER TABLE clipboard_history DROP COLUMN item_hotkey_global;
                ALTER TABLE clipboard_history DROP COLUMN item_hotkey;
                """);
        if (version < 12)
            Execute("DROP INDEX idx_clipboard_history_type_list_order; DROP INDEX idx_clipboard_history_list_order");
        if (version < 11)
            Execute("ALTER TABLE clipboard_history DROP COLUMN note");
        if (version < 9)
            Execute("ALTER TABLE clipboard_history DROP COLUMN source_app_path");
        if (version < 8)
            Execute("DROP TABLE cloud_sync_local_index");
        if (version < 7)
            Execute("DROP TABLE cloud_sync_tombstones");
        if (version < 6)
            Execute("DROP TABLE entry_tags");
        if (version < 5)
            Execute("""
                DROP INDEX idx_clipboard_history_pinned_order_time;
                DROP INDEX idx_clipboard_history_type_hash;
                DROP INDEX idx_clipboard_history_timestamp;
                """);
        if (version < 4)
            Execute("DROP TABLE saved_tags");
        if (version < 3)
            Execute("ALTER TABLE clipboard_history DROP COLUMN is_external");
        if (version < 2)
            Execute("""
                ALTER TABLE clipboard_history DROP COLUMN html_content;
                ALTER TABLE clipboard_history DROP COLUMN content_hash;
                ALTER TABLE clipboard_history DROP COLUMN pinned_order;
                ALTER TABLE clipboard_history DROP COLUMN use_count;
                ALTER TABLE clipboard_history DROP COLUMN tags;
                ALTER TABLE clipboard_history DROP COLUMN is_pinned;
                """);
    }

    public void Dispose() => Directory.Delete(DirectoryPath, recursive: true);
}

internal sealed class TestClock : IClock
{
    public long UnixTimeMilliseconds { get; set; } = 1_700_000_000_000;
}
