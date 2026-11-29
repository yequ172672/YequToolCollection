using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;
using SyncItem = YequToolCollection.Features.Clipboard.Infrastructure.WebDavSync.SyncItem;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    private const string DriveSyncIndex = "clipboardplus_google_drive_sync_index";
    internal static System.Text.Json.JsonSerializerOptions TagJsonOptions => TagJson;
    internal sealed record SyncState(SyncItem[] Items, Dictionary<string, string> Digests);

    internal Task<SyncState> ReadSyncAsync(WebDavSync.Preferences preferences, CancellationToken token, bool googleDrive = false) =>
        storage.ReadAsync(tx =>
        {
            var items = new Dictionary<string, SyncItem>(StringComparer.Ordinal);
            using (var command = tx.Command($"SELECT {Columns} FROM clipboard_history ORDER BY sort_at,id"))
            using (var rows = command.ExecuteReader())
            {
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var raw = ReadRow(rows);
                    var entry = Decode(raw);
                    if (entry.IsUnavailable || TagPolicy.IsSensitive(entry.Tags))
                        continue;
                    var item = ToSyncItem(entry);
                    if (!preferences.Includes(item.ContentType) || string.IsNullOrWhiteSpace(item.Content))
                        continue;
                    items[item.Key] = item;
                }
            }
            foreach (var item in tx.Read("""
                SELECT content_type,content_hash,deleted_at FROM cloud_sync_tombstones ORDER BY deleted_at
                """, row => new SyncItem
                {
                    ContentType = row.GetString(0), ContentHash = row.GetInt64(1), DeletedAt = row.GetInt64(2), Timestamp = row.GetInt64(2)
                }))
            {
                if (preferences.Includes(item.ContentType) &&
                    (items.GetValueOrDefault(item.Key) is not { } live || item.DeletedAt >= Math.Max(live.SortAt, live.Timestamp)))
                    items[item.Key] = item;
            }
            string index = googleDrive ? DriveSyncIndex : "cloud_sync_local_index";
            var digests = googleDrive && tx.Scalar("SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name",
                ("$name", index)) is null ? new Dictionary<string, string>(StringComparer.Ordinal) :
                tx.Read($"SELECT sync_key,digest FROM {index}", row => (row.GetString(0), row.GetString(1)))
                    .ToDictionary(row => row.Item1, row => row.Item2, StringComparer.Ordinal);
            return new SyncState(items.Values.ToArray(), digests);
        }, token);

    internal Task<int> ApplySyncAsync(IReadOnlyList<SyncItem> incoming, IReadOnlyDictionary<string, string> published,
        IReadOnlyDictionary<string, string> checkpoints, bool resetIndex, CancellationToken token, bool googleDrive = false) =>
        Mutate((tx, candidates) =>
        {
            int count = 0;
            string index = googleDrive ? DriveSyncIndex : "cloud_sync_local_index";
            if (googleDrive)
                tx.Execute($"CREATE TABLE IF NOT EXISTS {index}(sync_key TEXT PRIMARY KEY,digest TEXT NOT NULL)");
            if (resetIndex)
                tx.Execute($"DELETE FROM {index}");
            foreach (var item in incoming.OrderBy(item => Math.Max(item.DeletedAt, Math.Max(item.SortAt, item.Timestamp))))
            {
                token.ThrowIfCancellationRequested();
                if (ClipboardContentTypes.FromStorage(item.ContentType) is not { } type || item.Content is null ||
                    item.Tags is null || TagPolicy.IsSensitive(item.Tags) || item.SourceApp is null || item.Preview is null)
                    continue;
                if (item.DeletedAt > 0)
                {
                    long when = Math.Max(item.DeletedAt, Math.Max(item.SortAt, item.Timestamp));
                    if (item.ContentHash == 0)
                        continue;
                    Tombstone(tx, type, item.ContentHash, when);
                    foreach (var victim in RemoteMatches(tx, type, item.ContentHash).Where(row =>
                        !TagPolicy.IsSensitive(row.Tags) && Math.Max(row.SortAt, row.Timestamp) <= when))
                    {
                        Delete(tx, victim, candidates);
                        count++;
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(item.Content) || type == ClipboardContentType.Image &&
                    (!item.Content.StartsWith("data:image/", StringComparison.Ordinal) || WebDavSync.ImageDataUrl(item.Content) is null))
                    continue;
                long sort = item.SortAt > 0 ? item.SortAt : item.Timestamp;
                if (sort <= 0)
                    continue;
                long wire = TierHash.Sync(type, item.Content);
                long deletion = (long?)tx.Scalar("""
                    SELECT deleted_at FROM cloud_sync_tombstones WHERE content_type=$kind AND content_hash=$hash
                    """, ("$kind", item.ContentType), ("$hash", wire)) ?? 0;
                if (deletion >= sort)
                    continue;
                var old = RemoteMatches(tx, type, wire).FirstOrDefault(entry =>
                    type == ClipboardContentType.Image || EqualText(entry.Content, item.Content));
                if (old is not null && TagPolicy.IsSensitive(old.Tags))
                    continue;

                var incomingEntry = new ClipboardEntry
                {
                    ContentType = type, Content = item.Content, ContentHash = unchecked((long)TierHash.Text(item.Content)),
                    HtmlContent = item.HtmlContent, SourceApp = item.SourceApp, Timestamp = sort, SortAt = sort,
                    CreatedAt = item.CreatedAt > 0 ? item.CreatedAt : sort, LastUsedAt = item.LastUsedAt,
                    Preview = item.Preview.Length > 0 ? item.Preview : ContentPolicy.Preview(type, item.Content, item.HtmlContent),
                    IsPinned = item.IsPinned, PinnedOrder = item.PinnedOrder, UseCount = item.UseCount,
                    Tags = TagPolicy.Normalize(item.Tags), TagsUpdatedAt = item.TagsUpdatedAt,
                    IsExternal = type is ClipboardContentType.Image or ClipboardContentType.File or ClipboardContentType.Video
                };
                if (old is null)
                {
                    if (type == ClipboardContentType.Image)
                        incomingEntry = Prepare(incomingEntry, sort);
                    Collect(incomingEntry, candidates);
                    long id = Insert(tx, incomingEntry);
                    SyncTags(tx, id, incomingEntry.Tags);
                    count++;
                }
                else if (MergeRemote(tx, old, incomingEntry))
                    count++;
                ClearTombstones(tx, incomingEntry, wire, sort);
            }
            foreach (var (key, digest) in published)
                tx.Execute($"""
                    INSERT INTO {index}(sync_key,digest) VALUES($key,$digest)
                    ON CONFLICT(sync_key) DO UPDATE SET digest=excluded.digest
                    """, ("$key", key), ("$digest", digest));
            foreach (var (key, value) in checkpoints)
                tx.Execute("""
                    INSERT INTO settings(key,value) VALUES($key,$value) ON CONFLICT(key) DO UPDATE SET value=excluded.value
                    """, ("$key", key), ("$value", value));
            token.ThrowIfCancellationRequested();
            return count;
        }, token);

    private ClipboardEntry[] RemoteMatches(SqliteTransaction tx, ClipboardContentType type, long wire) =>
        tx.Read($"SELECT {Columns} FROM clipboard_history WHERE content_type=$type ORDER BY sort_at DESC,id DESC",
                ReadRow, ("$type", type.ToStorage()))
            .Select(Decode).Where(row => !row.IsUnavailable && (row.ContentHash == wire || WireHash(row) == wire)).ToArray();

    private bool MergeRemote(SqliteTransaction tx, ClipboardEntry old, ClipboardEntry candidate)
    {
        bool newer = candidate.SortAt > Math.Max(old.SortAt, old.Timestamp);
        var tags = candidate.TagsUpdatedAt > old.TagsUpdatedAt ? candidate.Tags :
            old.TagsUpdatedAt == 0 && candidate.TagsUpdatedAt == 0 ? TagPolicy.Normalize(old.Tags.Concat(candidate.Tags)) : old.Tags;
        long tagStamp = Math.Max(old.TagsUpdatedAt, candidate.TagsUpdatedAt);
        long lastUsed = Math.Max(old.LastUsedAt, candidate.LastUsedAt);
        long useCount = Math.Max(old.UseCount, candidate.UseCount);
        if (!newer && tags.SequenceEqual(old.Tags) && lastUsed == old.LastUsedAt && useCount == old.UseCount &&
            tagStamp == old.TagsUpdatedAt)
            return false;
        var fields = (newer ? candidate : old) with
        {
            Id = old.Id, Tags = tags, TagsUpdatedAt = tagStamp, LastUsedAt = lastUsed, UseCount = useCount,
            Content = old.Content, ContentHash = old.ContentHash, IsExternal = old.IsExternal, SourceAppPath = old.SourceAppPath,
            Note = old.Note, CreatedAt = old.CreatedAt
        };
        SavePayload(tx, fields, recopy: false);
        tx.Execute("""
            UPDATE clipboard_history SET timestamp=$sort,last_used_at=$used,use_count=$count,is_pinned=$pinned,
                pinned_order=$order WHERE id=$id
            """, ("$id", old.Id), ("$sort", fields.SortAt), ("$used", fields.LastUsedAt), ("$count", fields.UseCount),
            ("$pinned", fields.IsPinned), ("$order", fields.PinnedOrder));
        SyncTags(tx, old.Id, tags);
        return true;
    }

    private SyncItem ToSyncItem(ClipboardEntry entry)
    {
        string? html = entry.HtmlContent;
        if (html is not null)
            html = RichClipboardFormats.RewriteImageSources(html, source => attachments.ManagedPath(source) is not null &&
                attachments.ResolveExistingPath(source) is { } resolved ? WebDavSync.ImageDataUrl(resolved) : null);
        string content = entry.ContentType == ClipboardContentType.Image ?
            attachments.ResolveExistingPath(entry.Content) ?? entry.Content : entry.Content;
        return new()
        {
            ContentType = entry.ContentType.ToStorage(), Content = content, ContentHash = WireHash(entry),
            HtmlContent = html, SourceApp = entry.SourceApp, Timestamp = entry.Timestamp,
            CreatedAt = entry.CreatedAt > 0 ? entry.CreatedAt : entry.Timestamp, LastUsedAt = entry.LastUsedAt,
            SortAt = entry.SortAt > 0 ? entry.SortAt : entry.Timestamp, Preview = entry.Preview,
            IsPinned = entry.IsPinned, Tags = entry.Tags.ToArray(), UseCount = entry.UseCount, PinnedOrder = entry.PinnedOrder,
            TagsUpdatedAt = entry.TagsUpdatedAt
        };
    }
}
