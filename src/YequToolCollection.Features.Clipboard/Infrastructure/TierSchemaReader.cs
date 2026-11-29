using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public static class TierSchemaReader
{
    /// <summary>Checks the Tier ledger and required schema using a query-only connection.</summary>
    public static int InspectCompatibility(string databasePath)
    {
        using var connection = TierStorage.OpenConnection(databasePath, SqliteOpenMode.ReadOnly);
        return TierMigrations.Inspect(connection);
    }

    /// <summary>Inspects an existing Tier ledger. Write compatibility also requires a structural check.</summary>
    public static TierSchemaVersion Read(string databasePath)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        };

        using var connection = new SqliteConnection(options.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT user_version, (SELECT COALESCE(MAX(version), 0) FROM schema_migrations)
            FROM pragma_user_version
            """;
        using var row = command.ExecuteReader();
        row.Read();
        return new TierSchemaVersion(row.GetInt32(0), row.GetInt64(1));
    }
}
