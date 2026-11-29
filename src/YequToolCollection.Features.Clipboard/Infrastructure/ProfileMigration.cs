using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class ProfileMigration
{
    internal static async Task<TierStorage> OpenAsync(string directory, IEnumerable<ProfileCandidate> sources,
        CancellationToken token)
    {
        bool fresh = !File.Exists(Path.Combine(directory, "clipboard.db"));
        var profile = await TierStorage.OpenProfileAsync(directory, true, false, null, null, token)
            .ConfigureAwait(false);
        try
        {
            await Task.Run(async () =>
            {
                var pending = new List<(ProfileCandidate Source, bool HasHistory, DateTime Modified)>();
                foreach (var source in sources.Where(source => source.Exists)
                    .DistinctBy(source => source.Directory, StringComparer.OrdinalIgnoreCase))
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        if (source.Directory.Equals(profile.DirectoryPath, StringComparison.OrdinalIgnoreCase))
                            continue;
                        ProfileSnapshot.EnsureSeparate(source.Directory, profile.DirectoryPath);
                        ProfileSnapshot.EnsureRealPath(source.Directory);
                        if (await profile.History.HasMigratedAsync(source.Directory, token).ConfigureAwait(false))
                            continue;
                        var modified = File.GetLastWriteTimeUtc(source.DatabasePath);
                        var wal = new FileInfo(source.DatabasePath + "-wal");
                        if (wal.Exists && wal.Length > 32 && wal.LastWriteTimeUtc > modified)
                            modified = wal.LastWriteTimeUtc;
                        using var db = TierStorage.OpenConnection(source.DatabasePath, SqliteOpenMode.ReadOnly);
                        if (TierMigrations.Inspect(db) == 0)
                            continue;
                        using var tx = db.BeginTransaction(deferred: true);
                        bool hasHistory = tx.Scalar("SELECT 1 FROM clipboard_history LIMIT 1") is not null;
                        pending.Add((source, hasHistory, modified));
                    }
                    catch (Exception error) when (IsSourceError(error)) { Log(error); }
                }

                foreach (var candidate in pending.OrderByDescending(item => item.HasHistory)
                    .ThenByDescending(item => item.Modified))
                {
                    var source = candidate.Source;
                    string snapshot = Path.Combine(Path.GetTempPath(), $"YequToolCollection-migration-{Guid.NewGuid():N}");
                    try
                    {
                        await ProfileSnapshot.RestoreAsync(source.Directory, snapshot, token).ConfigureAwait(false);
                        await using var copy = await TierStorage.OpenProfileAsync(snapshot, false, false, null, null, token)
                            .ConfigureAwait(false);
                        await profile.History.MergeProfileAsync(copy, source.Directory, fresh, token).ConfigureAwait(false);
                        fresh = false;
                    }
                    catch (Exception error) when (IsSourceError(error)) { Log(error); }
                    finally
                    {
                        try { if (Directory.Exists(snapshot)) Directory.Delete(snapshot, recursive: true); }
                        catch (Exception error) when (IsSourceError(error)) { Log(error); }
                    }
                }
            }, token).ConfigureAwait(false);
            return profile;
        }
        catch
        {
            await profile.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool IsSourceError(Exception error) =>
        error is IOException or UnauthorizedAccessException or SqliteException or InvalidDataException or ArgumentException
            or System.Security.Cryptography.CryptographicException;

    private static void Log(Exception error) =>
        Trace.TraceWarning("Clipboard profile migration deferred: {0}", error.GetType().Name);
}
