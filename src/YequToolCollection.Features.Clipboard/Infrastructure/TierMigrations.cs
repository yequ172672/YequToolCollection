using System.Text.RegularExpressions;
using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class TierMigrations
{
    internal const int Current = 20;
    private const string ContentPreferences = """{"text":true,"image":true,"file_path":true,"emoji":true}""";
    private static readonly Lazy<Schema[]> Expected = new(BuildSignatures);
    private static readonly string[] HistoryV2 =
    [
        "is_pinned INTEGER NOT NULL DEFAULT 0", "tags TEXT NOT NULL DEFAULT '[]'",
        "use_count INTEGER NOT NULL DEFAULT 0", "pinned_order INTEGER NOT NULL DEFAULT 0",
        "content_hash INTEGER NOT NULL DEFAULT 0", "html_content TEXT"
    ];
    private static readonly string[] HistoryV13 =
    [
        "item_hotkey TEXT NOT NULL DEFAULT ''", "item_hotkey_global INTEGER NOT NULL DEFAULT 0",
        "last_used_at INTEGER NOT NULL DEFAULT 0", "move_to_group_hotkey TEXT NOT NULL DEFAULT ''",
        "move_to_group_hotkey_global INTEGER NOT NULL DEFAULT 0"
    ];

    internal static int Inspect(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        if (!HasObject(transaction, "table", "schema_migrations"))
        {
            if ((long)transaction.Scalar("SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%'")! != 0)
                throw new InvalidDataException("A populated database is missing schema_migrations.");
            return 0;
        }

        var versions = transaction.Read("SELECT version FROM schema_migrations ORDER BY version", row => row.GetInt64(0));
        if (versions.Count > 0 && (versions[0] < 1 || versions[^1] > Current))
            throw new InvalidDataException($"Unsupported Tier migration ledger ({versions[0]} through {versions[^1]}).");
        int latest = versions.Count == 0 ? 0 : (int)versions[^1];
        if (!versions.SequenceEqual(Enumerable.Range(1, latest).Select(value => (long)value)) &&
            !(latest > 11 && !HasColumn(transaction, "note") &&
                versions.SequenceEqual(Enumerable.Range(1, latest).Where(value => value != 11).Select(value => (long)value))))
            throw new InvalidDataException("The Tier migration ledger has an unexplained gap.");

        Validate(transaction, latest);
        return latest;
    }

    internal static bool NeedsNoteRepair(SqliteConnection connection, int version)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        return version >= 11 && !HasColumn(transaction, "note");
    }

    internal static void Apply(SqliteConnection connection, int start, int target = Current)
    {
        if (start >= 11 && NeedsNoteRepair(connection, start))
            Step(11, repair: true);
        for (int version = start + 1; version <= target; version++)
            Step(version, repair: false);

        void Step(int version, bool repair)
        {
            try
            {
                using var transaction = connection.BeginTransaction();
                if (version == 1)
                    CreateLedger(transaction);
                ApplyStep(transaction, version);
                transaction.Execute(repair ? "INSERT OR IGNORE INTO schema_migrations(version) VALUES($version)" :
                    "INSERT INTO schema_migrations(version) VALUES($version)", ("$version", version));
                transaction.Commit();
            }
            catch (Exception error) when (error is SqliteException or InvalidDataException)
            {
                throw new InvalidDataException($"Tier migration {version} failed and was rolled back.", error);
            }
        }
    }

    internal static void Seed(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        bool fresh = transaction.Scalar("SELECT value FROM settings WHERE key='app.hotkey'") is null;
        foreach (var (key, value) in AppSettings.SeedDefaults(fresh))
            transaction.Execute("INSERT OR IGNORE INTO settings(key,value) VALUES($key,$value)", ("$key", key), ("$value", value));

        transaction.Execute("""
            UPDATE settings SET value=''
            WHERE ((key='mqtt_server' AND value='tiez.name666.top')
                OR (key='mqtt_username' AND value='tiezpublic')
                OR (key='mqtt_password' AND value='tiezmessage'))
              AND COALESCE((SELECT value FROM settings WHERE key='mqtt_enabled'),'false')='false'
            """);
        transaction.Commit();
    }

    private static void CreateLedger(SqliteTransaction transaction) =>
        transaction.Execute("""
            CREATE TABLE IF NOT EXISTS schema_migrations(
                version INTEGER PRIMARY KEY, applied_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP)
            """);

    private static void ApplyStep(SqliteTransaction transaction, int version)
    {
        switch (version)
        {
            case 1:
                transaction.Execute("""
                    CREATE TABLE IF NOT EXISTS clipboard_history(
                        id INTEGER PRIMARY KEY, content_type TEXT NOT NULL, content TEXT NOT NULL,
                        source_app TEXT NOT NULL, timestamp INTEGER NOT NULL, preview TEXT NOT NULL);
                    CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY, value TEXT NOT NULL);
                    """);
                break;
            case 2:
                AddColumns(transaction, HistoryV2);
                break;
            case 3:
                AddColumns(transaction, "is_external INTEGER NOT NULL DEFAULT 0");
                break;
            case 4:
                transaction.Execute("""
                    CREATE TABLE IF NOT EXISTS saved_tags(name TEXT PRIMARY KEY, color TEXT);
                    INSERT OR IGNORE INTO saved_tags(name) VALUES('sensitive'),('密码');
                    """);
                break;
            case 5:
                transaction.Execute("""
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_pinned_order_time ON clipboard_history(is_pinned,pinned_order,timestamp);
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_type_hash ON clipboard_history(content_type,content_hash);
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_timestamp ON clipboard_history(timestamp);
                    """);
                break;
            case 6:
                transaction.Execute("""
                    CREATE TABLE IF NOT EXISTS entry_tags(entry_id INTEGER NOT NULL,tag TEXT NOT NULL,PRIMARY KEY(entry_id,tag));
                    CREATE INDEX IF NOT EXISTS idx_entry_tags_tag ON entry_tags(tag);
                    CREATE INDEX IF NOT EXISTS idx_entry_tags_entry ON entry_tags(entry_id);
                    """);
                foreach (var (id, tags) in transaction.Read("SELECT id,tags FROM clipboard_history",
                             row => (row.GetInt64(0), row.IsDBNull(1) ? "[]" : row.GetString(1))))
                {
                    foreach (string tag in TagPolicy.ReadJson(tags).Where(tag => !string.IsNullOrWhiteSpace(tag)))
                        transaction.Execute("INSERT OR IGNORE INTO entry_tags(entry_id,tag) VALUES($id,$tag)", ("$id", id), ("$tag", tag));
                }
                break;
            case 7:
                transaction.Execute("""
                    CREATE TABLE IF NOT EXISTS cloud_sync_tombstones(content_type TEXT NOT NULL,content_hash INTEGER NOT NULL,
                        deleted_at INTEGER NOT NULL,PRIMARY KEY(content_type,content_hash));
                    CREATE INDEX IF NOT EXISTS idx_cloud_sync_tombstones_deleted_at ON cloud_sync_tombstones(deleted_at);
                    """);
                break;
            case 8:
                transaction.Execute("CREATE TABLE IF NOT EXISTS cloud_sync_local_index(sync_key TEXT PRIMARY KEY,digest TEXT NOT NULL)");
                break;
            case 9:
                AddColumns(transaction, "source_app_path TEXT");
                break;
            case 10:
                transaction.Execute("INSERT OR IGNORE INTO settings(key,value) VALUES('cloud_sync_content_prefs',$value)",
                    ("$value", ContentPreferences));
                break;
            case 11:
                AddColumns(transaction, "note TEXT NOT NULL DEFAULT ''");
                break;
            case 12:
                transaction.Execute("""
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_list_order
                        ON clipboard_history(is_pinned DESC,pinned_order DESC,timestamp DESC,id DESC);
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_type_list_order
                        ON clipboard_history(content_type,is_pinned DESC,pinned_order DESC,timestamp DESC,id DESC);
                    """);
                break;
            case 13:
                AddColumns(transaction, HistoryV13);
                transaction.Execute("""
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_last_used_at ON clipboard_history(last_used_at DESC);
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_item_hotkey ON clipboard_history(item_hotkey) WHERE item_hotkey <> '';
                    """);
                break;
            case 14:
                AddColumns(transaction, "created_at INTEGER NOT NULL DEFAULT 0", "sort_at INTEGER NOT NULL DEFAULT 0");
                transaction.Execute("""
                    UPDATE clipboard_history SET
                      created_at=CASE WHEN created_at<=0 THEN timestamp ELSE created_at END,
                      sort_at=CASE WHEN sort_at<=0 THEN timestamp ELSE sort_at END;
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_sort_order
                        ON clipboard_history(is_pinned DESC,pinned_order DESC,sort_at DESC,id DESC);
                    CREATE INDEX IF NOT EXISTS idx_clipboard_history_type_sort_order
                        ON clipboard_history(content_type,is_pinned DESC,pinned_order DESC,sort_at DESC,id DESC);
                    """);
                break;
            case 15:
                AddColumns(transaction, "tags_updated_at INTEGER NOT NULL DEFAULT 0");
                break;
            case 16:
                transaction.Execute("""
                    UPDATE settings SET value=CAST(MIN(CAST(value AS REAL),100.0)/100.0 AS TEXT)
                    WHERE key='app.sound_volume' AND CAST(value AS REAL)>1.0
                    """);
                break;
            case 17:
                transaction.Execute("UPDATE settings SET value='false' WHERE key='app.rich_text_snapshot_preview'");
                break;
            case 18:
                transaction.Execute("UPDATE settings SET value='auto' WHERE key='app.paste_method' AND value='shift_insert'");
                break;
            case 19:
                transaction.Execute("""
                    INSERT INTO settings(key,value)
                      SELECT 'app.plain_paste_hotkey',value FROM settings WHERE key='app.rich_paste_hotkey'
                      ON CONFLICT(key) DO UPDATE SET value=excluded.value
                      WHERE trim(settings.value)='';
                    DELETE FROM settings WHERE key='app.rich_paste_hotkey';
                    """);
                break;
            case 20:
                if (HasColumn(transaction, "sort_at"))
                    transaction.Execute("CREATE INDEX IF NOT EXISTS idx_clipboard_history_recent ON clipboard_history(sort_at DESC,id DESC)");
                break;
        }
    }

    private static void AddColumns(SqliteTransaction transaction, params string[] definitions)
    {
        foreach (string definition in definitions)
        {
            if (!HasColumn(transaction, definition[..definition.IndexOf(' ')]))
                transaction.Execute($"ALTER TABLE clipboard_history ADD COLUMN {definition}");
        }
    }

    private static bool HasColumn(SqliteTransaction transaction, string name) =>
        transaction.Scalar("SELECT 1 FROM pragma_table_info('clipboard_history') WHERE name=$name", ("$name", name)) is not null;

    private static bool HasObject(SqliteTransaction transaction, string type, string name) =>
        transaction.Scalar("SELECT 1 FROM sqlite_schema WHERE type=$type AND name=$name", ("$type", type), ("$name", name)) is not null;

    private static void Validate(SqliteTransaction transaction, int version)
    {
        var expected = Expected.Value[version];
        var full = Expected.Value[Current];
        var objects = transaction.Read("SELECT type,name,tbl_name,sql FROM sqlite_schema",
            row => new SchemaObject(row.GetString(0), row.GetString(1), row.GetString(2), row.IsDBNull(3) ? "" : row.GetString(3)));
        foreach (var (name, pendingTable) in full.Tables)
        {
            bool required = expected.Tables.TryGetValue(name, out var expectedTable);
            var tableObject = objects.FirstOrDefault(candidate => candidate.Name == name);
            if (!required && tableObject is null)
                continue;
            if (tableObject is null || tableObject.Type != "table")
                throw Incompatible(name, "missing or incompatible table");

            var actual = ReadTable(transaction, name, tableObject.Sql);
            var requiredTable = expectedTable ?? pendingTable;
            var permittedColumns = pendingTable.Columns.ToDictionary(column => column.Name);
            var requiredColumns = requiredTable.Columns
                .Where(column => !(name == "clipboard_history" && column.Name == "note")).ToArray();
            if (actual.Columns.Any(column => !permittedColumns.TryGetValue(column.Name, out var known) || column != known) ||
                !actual.Columns.Where(column => requiredColumns.Any(requiredColumn => requiredColumn.Name == column.Name))
                    .SequenceEqual(requiredColumns) ||
                actual.SpecialConstraints != requiredTable.SpecialConstraints ||
                objects.Any(candidate => candidate.Type == "trigger" && candidate.Table == name))
                throw Incompatible(name, "column order, constraints or trigger");

            foreach (var (indexName, index) in actual.Indexes)
            {
                if (pendingTable.Indexes.TryGetValue(indexName, out var signature))
                {
                    if (index.Header != signature.Header || !index.Keys.SequenceEqual(signature.Keys))
                        throw Incompatible(indexName, "index definition");
                }
                else if (index.Header.Unique != 0)
                    throw Incompatible(indexName, "unexpected uniqueness constraint");
            }
            foreach (string indexName in requiredTable.Indexes.Keys)
            {
                if (!actual.Indexes.ContainsKey(indexName))
                    throw Incompatible(indexName, "missing index");
            }
            // A future index name on a different table would make CREATE INDEX IF NOT EXISTS a silent no-op.
            foreach (string indexName in pendingTable.Indexes.Keys)
            {
                if (objects.Any(candidate => candidate.Name == indexName &&
                    (candidate.Type != "index" || candidate.Table != name)))
                    throw Incompatible(indexName, "index name belongs to a different object");
            }
        }
        if (version == 0 && objects.Any(candidate => candidate.Type == "table" && candidate.Name != "schema_migrations"))
            throw Incompatible("schema_migrations", "empty ledger on a populated database");
    }

    private static InvalidDataException Incompatible(string name, string reason) =>
        new($"Incompatible Tier schema object '{name}': {reason}. Inspect a copy before enabling writes.");

    private static Schema[] BuildSignatures()
    {
        using var connection = new SqliteConnection("Data Source=:memory:");
        connection.Open();
        using (var transaction = connection.BeginTransaction())
        {
            CreateLedger(transaction);
            transaction.Commit();
        }
        var signatures = new Schema[Current + 1];
        for (int version = 0; version <= Current; version++)
        {
            if (version > 0)
                Apply(connection, version - 1, version);
            using var transaction = connection.BeginTransaction();
            var tableNames = transaction.Read("SELECT name,sql FROM sqlite_schema WHERE type='table'",
                row => (row.GetString(0), row.GetString(1)));
            signatures[version] = new(tableNames.ToDictionary(table => table.Item1,
                table => ReadTable(transaction, table.Item1, table.Item2)));
        }
        return signatures;
    }

    private static Table ReadTable(SqliteTransaction transaction, string name, string sql)
    {
        var columns = transaction.Read("""SELECT name,type,"notnull",dflt_value,pk,hidden FROM pragma_table_xinfo($table) ORDER BY cid""",
            row => new Column(row.GetString(0), row.GetString(1).ToUpperInvariant(), row.GetInt32(2),
                row.IsDBNull(3) ? null : NormalizeSql(row.GetString(3)), row.GetInt32(4), row.GetInt32(5)), ("$table", name));
        var headers = transaction.Read("""SELECT name,"unique",origin,partial FROM pragma_index_list($table)""",
            row => (row.GetString(0), new IndexHeader(row.GetInt32(1), row.GetString(2), row.GetInt32(3))),
            ("$table", name));
        var indexes = headers.ToDictionary(item => item.Item1, item =>
        {
            var keys = transaction.Read("""SELECT name,"desc",coll,"key" FROM pragma_index_xinfo($index) ORDER BY seqno""",
                row => new IndexKey(row.IsDBNull(0) ? null : row.GetString(0), row.GetInt32(1),
                    row.IsDBNull(2) ? null : row.GetString(2).ToUpperInvariant(), row.GetInt32(3)), ("$index", item.Item1));
            var header = item.Item2;
            if (header.Partial != 0)
            {
                var indexSql = (string?)transaction.Scalar("SELECT sql FROM sqlite_schema WHERE name=$index", ("$index", item.Item1));
                if (indexSql is null || !Regex.IsMatch(indexSql, @"\bWHERE\s+item_hotkey\s*<>\s*''\s*;?\s*$", RegexOptions.IgnoreCase))
                    header = header with { Partial = -1 };
            }
            return new Index(header, keys);
        });
        const string special = @"\b(CHECK|REFERENCES|COLLATE|AUTOINCREMENT|GENERATED|STRICT)\b|\b(WITHOUT\s+ROWID|ON\s+CONFLICT|PRIMARY\s+KEY\s+DESC)\b";
        string withoutLiterals = Regex.Replace(sql, "'(?:[^']|'')*'|--[^\r\n]*|/\\*[\\s\\S]*?\\*/", "");
        return new(columns, indexes, Regex.IsMatch(withoutLiterals, special, RegexOptions.IgnoreCase));
    }

    private static string NormalizeSql(string value) =>
        value.StartsWith('\'') ? value : value.ToUpperInvariant();

    private sealed record Schema(Dictionary<string, Table> Tables);
    private sealed record Table(List<Column> Columns, Dictionary<string, Index> Indexes, bool SpecialConstraints);
    private sealed record Column(string Name, string Type, int Required, string? Default, int PrimaryKey, int Hidden);
    private sealed record Index(IndexHeader Header, List<IndexKey> Keys);
    private sealed record IndexHeader(int Unique, string Origin, int Partial);
    private sealed record IndexKey(string? Name, int Descending, string? Collation, int Key);
    private sealed record SchemaObject(string Type, string Name, string Table, string Sql);
}

internal static class SqliteCommands
{
    internal static SqliteCommand Command(this SqliteTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in values)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    internal static int Execute(this SqliteTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        using var command = transaction.Command(sql, values);
        return command.ExecuteNonQuery();
    }

    internal static object? Scalar(this SqliteTransaction transaction, string sql, params (string Name, object? Value)[] values)
    {
        using var command = transaction.Command(sql, values);
        object? result = command.ExecuteScalar();
        return result is DBNull ? null : result;
    }

    internal static List<T> Read<T>(this SqliteTransaction transaction, string sql, Func<SqliteDataReader, T> map,
        params (string Name, object? Value)[] values)
    {
        using var command = transaction.Command(sql, values);
        using var rows = command.ExecuteReader();
        var result = new List<T>();
        while (rows.Read())
            result.Add(map(rows));
        return result;
    }
}
