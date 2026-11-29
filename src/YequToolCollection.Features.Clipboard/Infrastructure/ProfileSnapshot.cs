using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public static class ProfileSnapshot
{
    private const string Database = "clipboard.db";
    private const string ReadyName = ".clipboardplus-profile-ready";
    private const string SourceName = "source.txt";
    private static readonly string[] Keys = ["master.key.dpapi", "master.key"];
    private static readonly string[] Assets = ["attachments", "emoji_favorites"];

    public static Task RestoreAsync(string backup, string destination, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            string source = Normalize(backup);
            string target = Normalize(destination);
            EnsureSeparate(source, target);
            using var connection = TierStorage.OpenConnection(Path.Combine(source, Database), SqliteOpenMode.ReadOnly);
            Copy(connection, source, target, upgrade: true, cancellationToken);
        }, cancellationToken);

    internal static void Copy(SqliteConnection source, string sourceDirectory, string target, bool upgrade,
        CancellationToken token = default, bool startup = false)
    {
        token.ThrowIfCancellationRequested();
        EnsureRealPath(target);
        Directory.CreateDirectory(target);
        string database = Path.Combine(target, Database);
        string ready = Path.Combine(target, ReadyName);
        using var lease = new FileStream(Path.Combine(target, ".clipboardplus-profile-copy.lock"),
            FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

        if (startup && File.Exists(database))
            return;
        if (EntryExists(database) || EntryExists(database + "-wal") || EntryExists(database + "-shm") ||
            EntryExists(database + "-journal"))
            throw new IOException("The destination already contains a SQLite profile.");

        if (!EntryExists(ready))
        {
            foreach (string name in Keys.Concat(Assets))
                if (EntryExists(Path.Combine(target, name)))
                    throw new IOException("The destination already contains profile assets.");

            string staging = Path.Combine(target, $".clipboardplus-profile-{Guid.NewGuid():N}");
            Directory.CreateDirectory(staging);
            try
            {
                string snapshot = Path.Combine(staging, Database);
                TierStorage.WriteSnapshot(source, snapshot);
                foreach (string key in Keys)
                    CopyKey(Path.Combine(sourceDirectory, key), Path.Combine(staging, key));
                foreach (string asset in Assets)
                    CopyTree(new DirectoryInfo(Path.Combine(sourceDirectory, asset)), Path.Combine(staging, asset), token);
                TierStorage.ValidateSnapshot(snapshot, upgrade);
                File.WriteAllText(Path.Combine(staging, SourceName), sourceDirectory);
                token.ThrowIfCancellationRequested();
                Directory.Move(staging, ready);
            }
            finally
            {
                if (Directory.Exists(staging))
                    Directory.Delete(staging, recursive: true);
            }
        }

        // The ready directory exists only after all copy and validation work succeeds.
        // Publishing the database last also permits retrying an interrupted publication.
        EnsureRealPath(ready);
        if (!string.Equals(File.ReadAllText(Path.Combine(ready, SourceName)), sourceDirectory,
                StringComparison.OrdinalIgnoreCase))
            throw new IOException("An interrupted copy from a different source occupies the destination.");
        foreach (string name in Keys)
        {
            string from = Path.Combine(ready, name);
            if (EntryExists(from))
            {
                if ((File.GetAttributes(from) & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("A staged profile key points to a reparse point.");
                File.Move(from, Path.Combine(target, name));
            }
        }
        foreach (string name in Assets)
        {
            string from = Path.Combine(ready, name);
            if (EntryExists(from))
            {
                EnsureRealPath(from);
                Directory.Move(from, Path.Combine(target, name));
            }
        }
        File.Move(Path.Combine(ready, Database), database);
        File.Delete(Path.Combine(ready, SourceName));
        Directory.Delete(ready);
    }

    internal static string Normalize(string directory) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));

    internal static void EnsureSeparate(string source, string destination)
    {
        static bool IsSameOrChild(string path, string parent) =>
            path.Equals(parent, StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(Path.EndsInDirectorySeparator(parent) ? parent : parent + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase);

        if (IsSameOrChild(source, destination) || IsSameOrChild(destination, source))
            throw new IOException("The source and destination profiles must be in separate directory trees.");
    }

    private static bool EntryExists(string path)
    {
        try { _ = File.GetAttributes(path); return true; }
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
    }

    internal static void EnsureRealPath(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
            if (EntryExists(directory.FullName) && (directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A destination profile path points to a reparse point.");
    }

    private static void CopyKey(string source, string destination)
    {
        if (!EntryExists(source))
            return;
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A profile key points to a reparse point.");
        File.Copy(source, destination);
    }

    private static void CopyTree(DirectoryInfo source, string destination, CancellationToken token)
    {
        if (!EntryExists(source.FullName))
            return;
        if ((source.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("A profile asset directory points to a reparse point.");
        Directory.CreateDirectory(destination);
        foreach (var entry in source.EnumerateFileSystemInfos())
        {
            token.ThrowIfCancellationRequested();
            if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("A profile asset points to a reparse point.");
            string path = Path.Combine(destination, entry.Name);
            if (entry is DirectoryInfo directory)
                CopyTree(directory, path, token);
            else
                File.Copy(entry.FullName, path);
        }
    }
}
