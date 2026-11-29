using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    private const string MigrationTable = "profile_imports";

    internal Task<bool> HasMigratedAsync(string source, CancellationToken token) =>
        storage.ReadAsync(tx =>
            tx.Scalar("SELECT 1 FROM sqlite_master WHERE type='table' AND name=$table", ("$table", MigrationTable)) is not null &&
            tx.Scalar($"SELECT 1 FROM {MigrationTable} WHERE source=$source", ("$source", source)) is not null,
            token);

    internal async Task MergeProfileAsync(TierStorage source, string sourceDirectory, bool fresh, CancellationToken token)
    {
        var (entries, tags, preferences) = await source.ReadAsync(tx =>
        {
            var entries = tx.Read($"SELECT {Columns} FROM clipboard_history ORDER BY sort_at DESC,id DESC", row =>
            {
                token.ThrowIfCancellationRequested();
                return source.History.RequireDecoded(ReadRow(row));
            });
            var tags = tx.Read("SELECT name,color FROM saved_tags", row => (row.GetString(0), NullableString(row, 1)));
            var preferences = tx.Read("SELECT key,value FROM settings WHERE key LIKE 'app.%'",
                row => (row.GetString(0), row.GetString(1)));
            return (entries, tags, preferences);
        }, token).ConfigureAwait(false);

        await Mutate((tx, candidates) =>
        {
            tx.Execute($"CREATE TABLE IF NOT EXISTS {MigrationTable}(source TEXT PRIMARY KEY COLLATE NOCASE)");
            if (tx.Scalar($"SELECT 1 FROM {MigrationTable} WHERE source=$source", ("$source", sourceDirectory)) is not null)
                return 0;

            int added = 0;
            foreach (var item in entries)
            {
                token.ThrowIfCancellationRequested();
                foreach (string reference in source.Attachments.References(item))
                {
                    if (source.Attachments.ResolveExistingPath(reference) is { } file)
                        candidates.Add(attachments.Save(TierAttachmentStore.ReadImage(file), source.Attachments.IsSessionPath(file)));
                }

                // Managed paths now resolve within the destination. Keep external file references.
                var entry = attachments.RelocateProfileEntry(item);
                if (entry.ContentType.IsText() && entry.ContentHash == 0)
                    entry = entry with { ContentHash = unchecked((long)TierHash.Text(entry.Content)) };
                if (FindDuplicate(tx, entry) is not { } match)
                {
                    SyncTags(tx, Insert(tx, entry), entry.Tags);
                    added++;
                    continue;
                }

                var old = RequireDecoded(match);
                var mergedTags = TagPolicy.Normalize(old.Tags.Concat(entry.Tags));
                if (!old.Tags.SequenceEqual(mergedTags) || (old.Note.Length == 0 && entry.Note.Length != 0))
                {
                    SavePayload(tx, old with { Tags = mergedTags, Note = old.Note.Length == 0 ? entry.Note : old.Note },
                        recopy: false);
                    SyncTags(tx, old.Id, mergedTags);
                }
                if (!old.IsPinned && entry.IsPinned)
                    tx.Execute("UPDATE clipboard_history SET is_pinned=1,pinned_order=$order WHERE id=$id",
                        ("$order", entry.PinnedOrder), ("$id", old.Id));
            }

            foreach (var (name, color) in tags)
                tx.Execute("INSERT OR IGNORE INTO saved_tags(name,color) VALUES($name,$color)", ("$name", name), ("$color", color));

            foreach (var (key, value) in preferences)
            {
                if (!IsPortablePreference(key))
                    continue;
                if (fresh)
                    tx.Execute("UPDATE settings SET value=$value WHERE key=$key", ("$key", key), ("$value", value));
                tx.Execute("INSERT OR IGNORE INTO settings(key,value) VALUES($key,$value)", ("$key", key), ("$value", value));
            }
            token.ThrowIfCancellationRequested();
            tx.Execute($"INSERT INTO {MigrationTable}(source) VALUES($source)", ("$source", sourceDirectory));
            return added;
        }, token).ConfigureAwait(false);
    }

    private static bool IsPortablePreference(string key) =>
        !key.StartsWith("app.update_", StringComparison.Ordinal) &&
        key is not (AppSettings.AutostartPendingKey or "app.idle_auto_update" or "app.custom_background" or
            "app.notice_v028_shown" or "app.hide_tray_icon" or "app.hide_dock_icon" or "app.silent_start" or
            "app.theme" or "app.color_mode" or "app.language" or "app.autostart");
}
