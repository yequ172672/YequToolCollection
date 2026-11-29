using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Microsoft.Data.Sqlite;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public class TierSchemaReaderTests
{
    [Fact]
    public void Reads_the_ledger_independently_of_the_header()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Pooling = false
            }.ToString()))
            {
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = """
                    CREATE TABLE schema_migrations(version INTEGER PRIMARY KEY, applied_at TIMESTAMP DEFAULT CURRENT_TIMESTAMP);
                    INSERT INTO schema_migrations(version) VALUES (1), (20);
                    """;
                command.ExecuteNonQuery();
            }
            Assert.Equal(new TierSchemaVersion(0, 20), TierSchemaReader.Read(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
