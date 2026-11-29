using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    private const long PasteAttachmentGraceMilliseconds = 120_000;
    private readonly Dictionary<string, long> pastedAttachments = new(StringComparer.OrdinalIgnoreCase);
    internal event Action? Mutated;
    public Task SetPinnedAsync(long id, bool pinned, CancellationToken cancellationToken = default) =>
        Mutate((tx, _) =>
        {
            Require(tx, id);
            tx.Execute("""
                UPDATE clipboard_history SET is_pinned=$pinned,
                    pinned_order=CASE WHEN $pinned THEN
                        (SELECT COALESCE(MAX(pinned_order),0)+1 FROM clipboard_history WHERE is_pinned=1) ELSE 0 END,
                    timestamp=$now,sort_at=$now WHERE id=$id AND is_pinned<>$pinned
                """, ("$pinned", pinned), ("$now", clock.UnixTimeMilliseconds), ("$id", id));
            return true;
        }, cancellationToken);

    public Task ReorderPinsAsync(IReadOnlyDictionary<long, long> orders, CancellationToken cancellationToken = default)
    {
        var snapshot = orders.ToArray();
        return Mutate((tx, _) =>
        {
            long now = clock.UnixTimeMilliseconds;
            foreach (var (id, order) in snapshot)
            {
                if (!Require(tx, id).Value.IsPinned)
                    throw new InvalidOperationException($"Clipboard entry {id} is not pinned.");
                tx.Execute("UPDATE clipboard_history SET pinned_order=$order,timestamp=$now,sort_at=$now WHERE id=$id",
                    ("$order", order), ("$now", now), ("$id", id));
            }
            return true;
        }, cancellationToken);
    }

    public Task SetNoteAsync(long id, string note, CancellationToken cancellationToken = default) =>
        Mutate((tx, _) =>
        {
            Require(tx, id);
            tx.Execute("UPDATE clipboard_history SET note=$note WHERE id=$id", ("$note", note), ("$id", id));
            return true;
        }, cancellationToken);

    public Task RecordUseAsync(long id, bool moveToTop, CancellationToken cancellationToken = default) =>
        Mutate((tx, _) =>
        {
            Require(tx, id);
            RecordUse(tx, id, moveToTop, clock.UnixTimeMilliseconds);
            return true;
        }, cancellationToken);

    public Task<bool> CompletePasteAsync(long id, bool moveToTop, bool deleteAfterPaste, CancellationToken cancellationToken = default) =>
        Mutate((tx, candidates) =>
        {
            var row = Find(tx, id);
            if (row is null)
                return false;
            long now = clock.UnixTimeMilliseconds;
            if (deleteAfterPaste && !row.Value.IsPinned && row.Value.Tags.Count == 0)
            {
                Delete(tx, RequireDecoded(row), candidates, now);
                return true;
            }
            RecordUse(tx, id, moveToTop, now);
            return false;
        }, cancellationToken, deferAttachmentRemoval: true);

    private static void RecordUse(SqliteTransaction tx, long id, bool moveToTop, long now) =>
        tx.Execute("""
            UPDATE clipboard_history SET use_count=use_count+1,last_used_at=$now,
              sort_at=CASE WHEN $move THEN $now ELSE sort_at END,
              timestamp=CASE WHEN $move THEN $now ELSE timestamp END WHERE id=$id
            """, ("$now", now), ("$move", moveToTop), ("$id", id));

    public Task SetTagsAsync(long id, IReadOnlyList<string> tags, CancellationToken cancellationToken = default)
    {
        var cleaned = TagPolicy.Normalize(tags);
        return Mutate((tx, _) =>
        {
            ReplaceTags(tx, Require(tx, id), cleaned);
            return true;
        }, cancellationToken);
    }

    public Task<IReadOnlyList<SavedTag>> GetSavedTagsAsync(CancellationToken cancellationToken = default) =>
        storage.ReadAsync<IReadOnlyList<SavedTag>>(tx => tx.Read("SELECT name,color FROM saved_tags ORDER BY name",
            row => new SavedTag(row.GetString(0), NullableString(row, 1))), cancellationToken);

    public Task<IReadOnlyList<TagUsage>> GetTagUsagesAsync(CancellationToken cancellationToken = default) =>
        storage.ReadAsync<IReadOnlyList<TagUsage>>(tx => tx.Read("""
            WITH usage AS (
                SELECT t.tag AS name, COUNT(*) AS total FROM entry_tags t
                JOIN clipboard_history h ON h.id=t.entry_id GROUP BY t.tag
            )
            SELECT s.name, s.color, COALESCE(u.total, 0) FROM saved_tags s LEFT JOIN usage u ON u.name=s.name
            UNION ALL
            SELECT u.name, NULL, u.total FROM usage u WHERE NOT EXISTS (SELECT 1 FROM saved_tags s WHERE s.name=u.name)
            """, row => new TagUsage(row.GetString(0), NullableString(row, 1), row.GetInt64(2))), cancellationToken);

    public Task SaveTagAsync(SavedTag tag, CancellationToken cancellationToken = default)
    {
        string name = TagName(tag.Name).Trim();
        return Mutate((tx, _) =>
        {
            tx.Execute("""
                INSERT INTO saved_tags(name,color) VALUES($name,$color)
                ON CONFLICT(name) DO UPDATE SET color=excluded.color
                """, ("$name", name), ("$color", tag.Color));
            return true;
        }, cancellationToken);
    }

    public Task RenameTagAsync(string oldName, string newName, CancellationToken cancellationToken = default) =>
        ChangeCategoryAsync(TagName(oldName), TagName(newName).Trim(), cancellationToken);

    public Task MergeTagAsync(string source, string destination, CancellationToken cancellationToken = default) =>
        RenameTagAsync(source, destination, cancellationToken);

    public Task DeleteTagAsync(string name, CancellationToken cancellationToken = default) =>
        ChangeCategoryAsync(TagName(name), null, cancellationToken);

    private Task ChangeCategoryAsync(string oldName, string? newName, CancellationToken token) =>
        Mutate((tx, _) =>
        {
            if (oldName == newName)
                return true;
            if (newName is not null)
            {
                var color = tx.Scalar("SELECT color FROM saved_tags WHERE name=$old", ("$old", oldName));
                tx.Execute("INSERT OR IGNORE INTO saved_tags(name,color) VALUES($new,$color)", ("$new", newName), ("$color", color));
            }
            foreach (long id in tx.Read("SELECT entry_id FROM entry_tags WHERE tag=$tag", row => row.GetInt64(0), ("$tag", oldName)))
            {
                var row = Find(tx, id);
                if (row is null)
                    continue;
                var tags = row.Value.Tags.Select(tag => tag == oldName ? newName : tag).OfType<string>();
                ReplaceTags(tx, row, TagPolicy.Normalize(tags));
            }
            tx.Execute("DELETE FROM entry_tags WHERE tag=$old", ("$old", oldName));
            tx.Execute("DELETE FROM saved_tags WHERE name=$old", ("$old", oldName));
            return true;
        }, token);

    private static string TagName(string value) => !string.IsNullOrWhiteSpace(value) ? value
        : throw new ArgumentException("Tag names must contain a non-whitespace character.", nameof(value));

    private void ReplaceTags(SqliteTransaction tx, RawEntry row, string[] tags)
    {
        bool sensitive = TagPolicy.IsSensitive(tags);
        if (TagPolicy.IsSensitive(row.Value.Tags) != sensitive)
        {
            var value = RequireDecoded(row);
            PreserveLegacy(row);
            tx.Execute("""
                UPDATE clipboard_history SET content=$content,preview=$preview,html_content=$html WHERE id=$id
                """, ("$content", Encode(value.Content, sensitive)), ("$preview", Encode(value.Preview, sensitive)),
                ("$html", value.HtmlContent is null ? null : Encode(value.HtmlContent, sensitive)), ("$id", value.Id));
        }

        tx.Execute("UPDATE clipboard_history SET tags=$tags,tags_updated_at=$now WHERE id=$id",
            ("$tags", JsonSerializer.Serialize(tags, TagJson)), ("$now", clock.UnixTimeMilliseconds), ("$id", row.Value.Id));
        SyncTags(tx, row.Value.Id, tags);
    }

    private static void SyncTags(SqliteTransaction tx, long id, IEnumerable<string> tags)
    {
        tx.Execute("DELETE FROM entry_tags WHERE entry_id=$id", ("$id", id));
        foreach (string tag in tags)
            tx.Execute("INSERT INTO entry_tags(entry_id,tag) VALUES($id,$tag)", ("$id", id), ("$tag", tag));
    }

    public Task DeleteAsync(long id, CancellationToken cancellationToken = default) =>
        Mutate((tx, candidates) =>
        {
            Delete(tx, RequireDecoded(Require(tx, id)), candidates, clock.UnixTimeMilliseconds);
            return true;
        }, cancellationToken);

    public Task<int> ClearFilteredAsync(HistoryClearFilter filter, CancellationToken cancellationToken = default) =>
        Mutate((tx, candidates) => ClearFiltered(tx, filter, candidates), cancellationToken);

    public Task<int> ExpireImagesAsync(CancellationToken cancellationToken = default) =>
        Mutate((tx, candidates) =>
        {
            long? cutoff = RetentionPolicy.ImageCutoff(storage.Settings.Load(tx), clock.UnixTimeMilliseconds);
            return cutoff is null ? 0 : ClearFiltered(tx, new(ClipboardContentType.Image, CreatedAtOrBefore: cutoff), candidates);
        }, cancellationToken);

    public Task<int> EnforceLimitAsync(CancellationToken cancellationToken = default) =>
        Mutate(EnforceLimit, cancellationToken);

    private int ClearFiltered(SqliteTransaction tx, HistoryClearFilter filter, HashSet<string> candidates)
    {
        long now = clock.UnixTimeMilliseconds;
        var rows = tx.Read($"""
            SELECT {Columns} FROM clipboard_history WHERE is_pinned=0 AND ($type IS NULL OR content_type=$type)
                AND ($cutoff IS NULL OR CASE WHEN created_at>0 THEN created_at ELSE timestamp END <= $cutoff)
                AND (($tag IS NULL AND (NOT $preserveNotes OR note='') AND NOT EXISTS(SELECT 1 FROM entry_tags WHERE entry_id=clipboard_history.id))
                  OR ($tag IS NOT NULL AND EXISTS(SELECT 1 FROM entry_tags
                     WHERE entry_id=clipboard_history.id AND tag=$tag COLLATE NOCASE)))
            """, ReadRow, ("$type", filter.ContentType?.ToStorage()), ("$cutoff", filter.CreatedAtOrBefore),
            ("$tag", filter.Tag), ("$preserveNotes", filter.PreserveNotes));
        int removed = 0;
        foreach (var row in rows)
        {
            var value = Decode(row);
            if (!value.IsUnavailable && RetentionPolicy.MatchesClear(value, filter))
            {
                Delete(tx, value, candidates, now);
                removed++;
            }
        }
        return removed;
    }

    private int EnforceLimit(SqliteTransaction tx, HashSet<string> candidates)
    {
        var settings = tx.Read("SELECT key,value FROM settings WHERE key IN ('app.hotkey','app.persistent_limit_enabled','app.persistent_limit')",
            row => new KeyValuePair<string, string>(row.GetString(0), row.GetString(1)));
        int? limit = RetentionPolicy.Limit(new(settings));
        if (limit is null)
            return 0;
        const string eligible = """
            is_pinned=0 AND content_type<>'image' AND tags='[]'
            AND NOT EXISTS(SELECT 1 FROM entry_tags WHERE entry_id=clipboard_history.id)
            """;
        long excess = (long)tx.Scalar($"SELECT COUNT(*) FROM clipboard_history WHERE {eligible}")! - limit.Value;
        if (excess <= 0)
            return 0;
        int removed = 0;
        long? sort = null;
        long? id = null;
        while (removed < excess)
        {
            var rows = tx.Read($"""
                SELECT {Columns} FROM clipboard_history WHERE {eligible}
                AND ($sort IS NULL OR (sort_at,id)>($sort,$id)) ORDER BY sort_at,id LIMIT $batch
                """, ReadRow, ("$sort", sort), ("$id", id), ("$batch", ReadBatchSize));
            foreach (var row in rows)
            {
                id = row.Value.Id;
                sort = row.Value.SortAt;
                var value = Decode(row);
                if (value.IsUnavailable || !RetentionPolicy.CanEvict(value))
                    continue;
                Delete(tx, value, candidates);
                if (++removed >= excess)
                    return removed;
            }
            if (rows.Count < ReadBatchSize)
                break;
        }
        return removed;
    }

    private void Delete(SqliteTransaction tx, ClipboardEntry value, HashSet<string> candidates, long? syncDeletionAt = null)
    {
        Collect(value, candidates);
        if (syncDeletionAt is long now)
            Tombstone(tx, value.ContentType, WireHash(value), now);
        tx.Execute("DELETE FROM entry_tags WHERE entry_id=$id", ("$id", value.Id));
        tx.Execute("DELETE FROM clipboard_history WHERE id=$id", ("$id", value.Id));
    }

    private void Collect(ClipboardEntry value, HashSet<string> candidates)
    {
        if (value.ContentType != ClipboardContentType.Image)
            value = value with { Content = "" }; // A file drop only holds a reference to its original.
        foreach (string path in attachments.References(value))
        {
            if (!attachments.IsSessionPath(path))
                candidates.Add(path);
        }
    }

    /// <summary>Sweeps durable leftovers and session files absent from the caller's current session snapshot.</summary>
    public Task SweepAttachmentsAsync(IEnumerable<ClipboardEntry>? liveSession = null,
        DateTime? durableOrphanCutoffUtc = null, CancellationToken cancellationToken = default)
    {
        var live = (liveSession ?? []).SelectMany(attachments.References).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (liveSession is not null)
        {
            // The caller owns the session deque and supplies its current live references.
            return Mutate((_, candidates) =>
            {
                candidates.UnionWith(attachments.EnumerateOrphans(true, DateTime.UtcNow).Where(path => !live.Contains(path)));
                AddDurable(candidates);
                return true;
            }, cancellationToken);
        }

        return Mutate((_, candidates) =>
        {
            AddDurable(candidates);
            return true;
        }, cancellationToken);

        void AddDurable(HashSet<string> candidates) =>
            candidates.UnionWith(attachments.EnumerateOrphans(false, durableOrphanCutoffUtc ?? DateTime.UtcNow.AddMinutes(-5))
                .Where(path => !live.Contains(path)));
    }

    private Task<T> Mutate<T>(Func<SqliteTransaction, HashSet<string>, T> action, CancellationToken token,
        bool deferAttachmentRemoval = false) =>
        Mutate(static () => default(ValueTuple), (transaction, candidates, _) => action(transaction, candidates), token,
            deferAttachmentRemoval);

    private Task<T> Mutate<TStaged, T>(Func<TStaged> stage,
        Func<SqliteTransaction, HashSet<string>, TStaged, T> action, CancellationToken token,
        bool deferAttachmentRemoval = false) =>
        storage.WriteAsync(connection =>
        {
            lock (attachments.Gate)
            {
                TStaged staged = stage();
                var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                T result;
                try
                {
                    using var transaction = connection.BeginTransaction();
                    result = action(transaction, candidates, staged);
                    transaction.Commit();
                }
                catch
                {
                    if (candidates.Count > 0)
                        RemoveUnreferenced(connection, candidates);
                    throw;
                }
                if (candidates.Count > 0)
                {
                    if (deferAttachmentRemoval)
                    {
                        long until = clock.UnixTimeMilliseconds + PasteAttachmentGraceMilliseconds;
                        foreach (string path in candidates)
                            pastedAttachments[path] = until;
                        _ = ReapPastedAttachmentsAsync(candidates);
                    }
                    else
                        RemoveUnreferenced(connection, candidates);
                }
                Mutated?.Invoke();
                return result;
            }
        }, token);

    private void RemoveUnreferenced(SqliteConnection connection, HashSet<string> candidates)
    {
        try
        {
            long now = clock.UnixTimeMilliseconds;
            foreach (string path in pastedAttachments.Keys.ToArray())
            {
                if (pastedAttachments[path] > now)
                    candidates.Remove(path);
                else
                    pastedAttachments.Remove(path);
            }
            if (candidates.Count == 0)
                return;
            using (var transaction = connection.BeginTransaction(deferred: true))
            using (var command = transaction.Command("SELECT content_type,content,html_content,is_external FROM clipboard_history"))
            using (var rows = command.ExecuteReader())
            {
                while (candidates.Count > 0 && rows.Read())
                {
                    var type = ClipboardContentTypes.FromStorage(rows.GetString(0));
                    bool pathContent = type is null or ClipboardContentType.Image or ClipboardContentType.File or ClipboardContentType.Video ||
                        rows.GetInt64(3) == 1;
                    string content = "";
                    string? html = null;
                    if ((pathContent && !secrets.TryUnprotect(rows.GetString(1), out content)) ||
                        (!rows.IsDBNull(2) && !secrets.TryUnprotect(rows.GetString(2), out html)))
                        return;
                    var entry = new ClipboardEntry
                    {
                        ContentType = pathContent ? ClipboardContentType.File : ClipboardContentType.Text,
                        Content = content, HtmlContent = html
                    };
                    candidates.ExceptWith(attachments.References(entry));
                }
            }
            foreach (string path in candidates)
                attachments.Remove(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            // The database mutation already committed. A later sweep can retry.
        }
    }

    private async Task ReapPastedAttachmentsAsync(HashSet<string> paths)
    {
        await Task.Delay(TimeSpan.FromMilliseconds(PasteAttachmentGraceMilliseconds)).ConfigureAwait(false);
        try
        {
            await Mutate((_, candidates) =>
            {
                candidates.UnionWith(paths);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (ObjectDisposedException)
        {
            // The normal orphan sweep can retry after the profile is reopened.
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or SqliteException)
        {
            System.Diagnostics.Trace.TraceError("Pasted attachment cleanup failed: {0}", error.GetType().Name);
        }
    }
}
