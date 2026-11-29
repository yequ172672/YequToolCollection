using System.Collections.Concurrent;
using System.Threading.Channels;
using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class TierStorage : IAsyncDisposable
{
    private static readonly ConcurrentDictionary<string, byte> OpenProfiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Channel<Action<SqliteConnection>> queue = Channel.CreateUnbounded<Action<SqliteConnection>>(
        new UnboundedChannelOptions { SingleReader = true, AllowSynchronousContinuations = false });
    private readonly Task worker;
    private readonly TierSecretProtector protector;
    private int leaseReleased;

    public string DirectoryPath { get; }
    public string DatabasePath { get; }
    public int AutoVacuumMode { get; }
    public TierAttachmentStore Attachments { get; }
    public EmojiFavoritesStore EmojiFavorites { get; }
    public SqliteHistoryStore History { get; }
    public SqliteSettingsStore Settings { get; }

    private TierStorage(string directory, SqliteConnection writer, IClock clock, bool portable)
    {
        DirectoryPath = directory;
        DatabasePath = Path.Combine(directory, "clipboard.db");
        AutoVacuumMode = Convert.ToInt32(Pragma(writer, "PRAGMA auto_vacuum"));
        using (var tx = writer.BeginTransaction(deferred: true))
        {
            bool hasCiphertext = tx.Scalar("""
                SELECT 1 WHERE EXISTS(SELECT 1 FROM clipboard_history
                    WHERE substr(content,1,5)='enc1:' OR substr(preview,1,5)='enc1:' OR substr(html_content,1,5)='enc1:')
                    OR EXISTS(SELECT 1 FROM settings WHERE substr(value,1,5)='enc1:'
                      AND lower(key) IN ('mqtt_password','mqtt_username','ai_profiles',
                      'cloud_sync_api_key','cloud_sync_webdav_password','e2e_key'))
                """) is not null;
            protector = new(directory, portable, allowKeyCreation: !hasCiphertext);
        }

        Attachments = new(directory);
        EmojiFavorites = new(directory, Attachments.Gate);
        Settings = new(this, protector);
        History = new(this, protector, Attachments, clock);
        worker = Task.Run(async () =>
        {
            using (writer)
            {
                await foreach (var work in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                    work(writer);
            }
        });
    }

    /// <summary>Opens an explicitly selected profile for writing. Existing profiles are identified read-only first.</summary>
    public static Task<TierStorage> OpenAsync(string profileDirectory, bool createIfMissing = false,
        bool portable = false, IClock? clock = null, CancellationToken cancellationToken = default) =>
        OpenProfileAsync(profileDirectory, createIfMissing, portable, clock, null, cancellationToken, discoverDefault: true);

    internal static Task<TierStorage> OpenProfileAsync(string profileDirectory, bool createIfMissing, bool portable,
        IClock? clock, ProfileCandidate? importSource, CancellationToken cancellationToken, bool discoverDefault = false)
    {
        string directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(profileDirectory));
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!OpenProfiles.TryAdd(directory, 0))
                throw new IOException("This profile already has a ClipboardPlus writer.");
            try
            {
                ProfileSnapshot.EnsureRealPath(directory);
                if (createIfMissing && !File.Exists(Path.Combine(directory, "clipboard.db")))
                {
                    var source = importSource;
                    if (discoverDefault)
                    {
                        var locator = new TierProfileLocator();
                        if (directory.Equals(locator.DefaultDirectory, StringComparison.OrdinalIgnoreCase))
                            source = locator.FindImportSource(locator.Discover());
                    }
                    if (source is { Exists: true } && !source.Directory.Equals(directory, StringComparison.OrdinalIgnoreCase))
                    {
                        ProfileSnapshot.EnsureSeparate(source.Directory, directory);
                        using var database = OpenConnection(source.DatabasePath, SqliteOpenMode.ReadOnly);
                        ProfileSnapshot.Copy(database, source.Directory, directory, upgrade: true, cancellationToken, startup: true);
                    }
                }
                portable |= File.Exists(Path.Combine(directory, "master.key")) &&
                    !File.Exists(Path.Combine(directory, "master.key.dpapi"));
                return OpenSelectedProfile(directory, createIfMissing, portable, clock, cancellationToken);
            }
            catch
            {
                OpenProfiles.TryRemove(directory, out _);
                throw;
            }
        }, cancellationToken);
    }

    private static TierStorage OpenSelectedProfile(string directory, bool createIfMissing, bool portable,
        IClock? clock, CancellationToken cancellationToken)
    {
        string path = Path.Combine(directory, "clipboard.db");
        bool exists = File.Exists(path);
        if (!exists && !createIfMissing)
            throw new FileNotFoundException("Select an existing profile or explicitly create a new one.", path);
        if (TierProfileLocator.IsInUseByTier(directory))
            throw new IOException("TieZ is running against this profile. Close TieZ or select another profile.");

        int version = 0;
        if (exists)
        {
            using var probe = OpenConnection(path, SqliteOpenMode.ReadOnly);
            version = TierMigrations.Inspect(probe);
            if (version is > 0 and < TierMigrations.Current || TierMigrations.NeedsNoteRepair(probe, version))
                BackupProfile(probe, directory);
            if (version == 0 && !createIfMissing)
                throw new InvalidDataException("An empty database requires explicit profile creation.");
        }
        else
            Directory.CreateDirectory(directory);

        cancellationToken.ThrowIfCancellationRequested();
        var writer = OpenConnection(path, exists ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate);
        try
        {
            // Identify again on the writer in case another process changed the file during opening.
            if (TierMigrations.Inspect(writer) != version)
                throw new InvalidDataException("The profile changed while it was being opened.");
            if (version == 0)
                Pragma(writer, "PRAGMA auto_vacuum=FULL");
            if (!string.Equals((string?)Pragma(writer, "PRAGMA journal_mode=WAL"), "wal", StringComparison.OrdinalIgnoreCase))
                throw new IOException("The profile could not enable SQLite WAL.");
            Pragma(writer, "PRAGMA synchronous=NORMAL");
            TierMigrations.Apply(writer, version);
            TierMigrations.Inspect(writer);
            TierMigrations.Seed(writer);
            return new TierStorage(directory, writer, clock ?? new SystemClock(), portable);
        }
        catch
        {
            writer.Dispose();
            throw;
        }
    }

    internal Task<T> WriteAsync<T>(Func<SqliteConnection, T> action, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return Task.FromCanceled<T>(token);
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!queue.Writer.TryWrite(connection =>
        {
            if (token.IsCancellationRequested)
            {
                completion.SetCanceled(token);
                return;
            }

            try { completion.SetResult(action(connection)); }
            catch (Exception error) { completion.SetException(error); }
        }))
            completion.SetException(new ObjectDisposedException(nameof(TierStorage)));
        return completion.Task;
    }

    internal Task<T> ReadAsync<T>(Func<SqliteTransaction, T> action, CancellationToken token) =>
        Task.Run(() => Read(action), token);

    internal T Read<T>(Func<SqliteTransaction, T> action)
    {
        using var connection = OpenConnection(DatabasePath, SqliteOpenMode.ReadOnly);
        using var transaction = connection.BeginTransaction(deferred: true);
        return action(transaction);
    }

    internal void BackupBeforeLegacyRewrite()
    {
        string backup = Path.Combine(DirectoryPath, "clipboard.db.pre-encryption-v1.bak");
        // TieZ may already own this filename. Never replace its backup.
        string ownBackup = backup + ".clipboardplus";
        if (File.Exists(ownBackup))
            return;
        using var source = OpenConnection(DatabasePath, SqliteOpenMode.ReadOnly);
        WriteSnapshot(source, ownBackup);
    }

    private static void BackupProfile(SqliteConnection probe, string directory)
    {
        string backup = Path.Combine(directory, $"pre-upgrade-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}");
        ProfileSnapshot.Copy(probe, directory, backup, upgrade: false);
    }

    public Task BackupAsync(string destination, CancellationToken cancellationToken = default)
    {
        string target = ProfileSnapshot.Normalize(destination);
        ProfileSnapshot.EnsureSeparate(DirectoryPath, target);
        return WriteAsync(connection =>
        {
            lock (Attachments.Gate)
                ProfileSnapshot.Copy(connection, DirectoryPath, target, upgrade: false, cancellationToken);
            return true;
        }, cancellationToken);
    }

    internal static void WriteSnapshot(SqliteConnection source, string destination)
    {
        string temporary = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var target = OpenConnection(temporary, SqliteOpenMode.ReadWriteCreate))
                source.BackupDatabase(target);
            File.Move(temporary, destination);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    internal static void ValidateSnapshot(string path, bool upgrade)
    {
        using var connection = OpenConnection(path, SqliteOpenMode.ReadWrite);
        if (!string.Equals((string?)Pragma(connection, "PRAGMA journal_mode=DELETE"), "delete", StringComparison.OrdinalIgnoreCase))
            throw new IOException("The snapshot could not be finalized as a self-contained database.");
        if (!string.Equals((string?)Pragma(connection, "PRAGMA quick_check"), "ok", StringComparison.Ordinal))
            throw new InvalidDataException("The SQLite snapshot failed its integrity check.");
        int version = TierMigrations.Inspect(connection);
        if (version == 0)
            throw new InvalidDataException("The SQLite snapshot does not contain a Tier profile.");
        if (!upgrade)
            return;

        TierMigrations.Apply(connection, version);
        TierMigrations.Inspect(connection);
        TierMigrations.Seed(connection);
    }

    internal static SqliteConnection OpenConnection(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = mode,
            Pooling = false,
            DefaultTimeout = 5
        }.ToString());
        try
        {
            connection.Open();
            Pragma(connection, "PRAGMA busy_timeout=5000; PRAGMA mmap_size=268435456; PRAGMA temp_store=MEMORY; PRAGMA cache_size=-64000");
            if (mode == SqliteOpenMode.ReadOnly)
                Pragma(connection, "PRAGMA query_only=ON");
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static object? Pragma(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public async ValueTask DisposeAsync()
    {
        queue.Writer.TryComplete();
        try { await worker.ConfigureAwait(false); }
        finally
        {
            protector.Dispose();
            if (Interlocked.Exchange(ref leaseReleased, 1) == 0)
                OpenProfiles.TryRemove(DirectoryPath, out _);
        }
    }
}
