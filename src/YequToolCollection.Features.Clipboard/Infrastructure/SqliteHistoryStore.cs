using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore : IHistoryStore
{
    private const string Columns = """
        id,content_type,content,source_app,timestamp,preview,is_pinned,tags,use_count,pinned_order,
        content_hash,html_content,is_external,source_app_path,note,item_hotkey,item_hotkey_global,
        last_used_at,move_to_group_hotkey,move_to_group_hotkey_global,created_at,sort_at,tags_updated_at
        """;
    private static readonly JsonSerializerOptions TagJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly TierStorage storage;
    private readonly ISecretProtector secrets;
    private readonly TierAttachmentStore attachments;
    private readonly IClock clock;

    internal SqliteHistoryStore(TierStorage storage, ISecretProtector secrets, TierAttachmentStore attachments, IClock clock)
    {
        this.storage = storage;
        this.secrets = secrets;
        this.attachments = attachments;
        this.clock = clock;
    }

    public Task<ClipboardEntry?> GetAsync(long id, CancellationToken cancellationToken = default) =>
        storage.ReadAsync(transaction =>
        {
            var row = Find(transaction, id);
            return row is null ? null : ResolveMedia(Decode(row));
        }, cancellationToken);

    public async Task<long> SaveAsync(ClipboardEntry entry, bool deduplicate = true, CancellationToken cancellationToken = default) =>
        (await SaveCaptureAsync(entry, deduplicate, enforceLimit: true, cancellationToken).ConfigureAwait(false)).Id;

    public Task<CaptureSaveResult> SaveCaptureAsync(ClipboardEntry entry, bool deduplicate, bool enforceLimit,
        CancellationToken cancellationToken = default)
    {
        entry = entry with { Tags = entry.Tags.ToArray() };
        return Mutate(() =>
        {
            if (entry.IsUnavailable)
                throw new InvalidOperationException("An unavailable entry cannot replace its stored payload.");
            long now = clock.UnixTimeMilliseconds;
            var prepared = Prepare(entry, now);
            return (Value: prepared, Now: now, Wire: WireHash(prepared));
        }, (tx, candidates, staged) =>
        {
            var (value, now, wire) = staged;
            var previous = entry.Id > 0 ? Require(tx, entry.Id) : deduplicate ? FindDuplicate(tx, value) : null;
            if (previous is not null)
            {
                var old = RequireDecoded(previous);
                bool preserveRich = old.ContentType == ClipboardContentType.RichText && value.ContentType != ClipboardContentType.RichText &&
                    value.ContentType.IsText() && EqualText(old.Content, value.Content) &&
                    ContentPolicy.BaiduShareTitle(value.Content) is null;
                if (preserveRich)
                    value = value with { ContentType = ClipboardContentType.RichText, HtmlContent = old.HtmlContent, Preview = old.Preview };
                var tags = TagPolicy.Normalize(old.Tags.Concat(value.Tags));
                value = value with
                {
                    Id = old.Id,
                    Tags = tags,
                    Note = old.Note.Length == 0 && value.Note.Length != 0 && value.ContentType == ClipboardContentType.Url ? value.Note : old.Note,
                    TagsUpdatedAt = old.Tags.SequenceEqual(tags) ? old.TagsUpdatedAt : now
                };
                PreserveLegacy(previous);
                Collect(old, candidates);
                if (entry.Id > 0 || old.ContentType != value.ContentType)
                    RecordIdentityChange(tx, old, value.ContentType, wire, now, explicitEdit: entry.Id > 0);
                SavePayload(tx, value, recopy: true);
            }
            else
            {
                long tagTime = value.TagsUpdatedAt > 0 || value.Tags.Count == 0 ? value.TagsUpdatedAt : now;
                value = value with { TagsUpdatedAt = tagTime };
                value = value with { Id = Insert(tx, value) };
            }

            SyncTags(tx, value.Id, value.Tags);
            ClearTombstones(tx, value, wire, now);
            int removed = enforceLimit ? EnforceLimit(tx, candidates) : 0;
            return new CaptureSaveResult(value.Id, removed);
        }, cancellationToken);
    }

    public Task EditAsync(long id, ClipboardContentType type, string content, string? html = null,
        bool isExternal = false, CancellationToken cancellationToken = default) =>
        Mutate(() =>
        {
            long now = clock.UnixTimeMilliseconds;
            var prepared = Prepare(new() { ContentType = type, Content = content, HtmlContent = html, IsExternal = isExternal }, now);
            return (Value: prepared, Now: now, Wire: WireHash(prepared));
        }, (tx, candidates, staged) =>
        {
            var previous = Require(tx, id);
            var old = RequireDecoded(previous);
            var (prepared, now, wire) = staged;
            var value = old with
            {
                ContentType = prepared.ContentType, Content = prepared.Content, ContentHash = prepared.ContentHash,
                HtmlContent = prepared.HtmlContent, IsExternal = prepared.IsExternal, Preview = prepared.Preview
            };
            PreserveLegacy(previous);
            Collect(old, candidates);
            RecordIdentityChange(tx, old, value.ContentType, wire, now, explicitEdit: true);
            SavePayload(tx, value, recopy: false);
            ClearTombstones(tx, value, wire, now);
            return true;
        }, cancellationToken);

    private ClipboardEntry Prepare(ClipboardEntry entry, long now)
    {
        entry = ContentPolicy.ApplyBaiduShare(entry);
        var type = entry.ContentType;
        string? html = entry.HtmlContent is null ? null : attachments.PrepareRichHtml(entry.HtmlContent);
        var prepared = type == ClipboardContentType.Image
            ? attachments.PrepareImage(entry.Content, entry.IsExternal)
            : (entry.Content, unchecked((long)TierHash.Text(entry.Content)), entry.IsExternal);
        long sort = entry.SortAt > 0 ? entry.SortAt : entry.Timestamp > 0 ? entry.Timestamp : now;
        return entry with
        {
            Content = prepared.Item1, ContentHash = prepared.Item2, IsExternal = prepared.Item3,
            SortAt = sort, Timestamp = sort, CreatedAt = entry.CreatedAt > 0 ? entry.CreatedAt : sort,
            Tags = TagPolicy.Normalize(entry.Tags), HtmlContent = html,
            Preview = entry.Preview.Length == 0
                ? ContentPolicy.Preview(type, entry.Content, html) : ContentPolicy.TruncatePreview(entry.Preview)
        };
    }

    private RawEntry? FindDuplicate(SqliteTransaction tx, ClipboardEntry value)
    {
        string kind = value.ContentType.ToStorage();
        string kinds = value.ContentType.IsText() ? "content_type IN ('text','url','code','rich_text')" : "content_type=$kind";
        (string, object?)[] parameters = value.ContentType.IsText()
            ? [("$hash", value.ContentHash)] : [("$hash", value.ContentHash), ("$kind", kind)];
        using var command = tx.Command($"""
            SELECT {Columns} FROM clipboard_history
            WHERE {kinds} AND content_hash IN ($hash,0)
            ORDER BY sort_at DESC,id DESC
            """, parameters);
        using var rows = command.ExecuteReader();
        RawEntry? fallback = null;
        while (rows.Read())
        {
            var candidate = ReadRow(rows);
            var old = Decode(candidate);
            if (old.IsUnavailable || !SamePayload(value, old, attachments))
                continue;
            if (value.ContentType.IsText() && old.ContentType != ClipboardContentType.RichText)
                fallback ??= candidate;
            else
                return candidate;
        }
        return fallback;
    }

    private static bool SamePayload(ClipboardEntry value, ClipboardEntry old, TierAttachmentStore attachments)
    {
        if (value.ContentType == ClipboardContentType.Image)
        {
            if (value.Content == old.Content)
                return true;
            byte[] left = ReadImage(value.Content);
            byte[] right = ReadImage(old.Content);
            return left.Length > 0 && left.AsSpan().SequenceEqual(right);
        }

        if (!EqualText(value.Content, old.Content))
            return false;
        return value.ContentType != ClipboardContentType.RichText || old.ContentType != ClipboardContentType.RichText ||
            (value.HtmlContent is null ? old.HtmlContent is null :
                old.HtmlContent is not null && EqualText(value.HtmlContent, attachments.RelocateRichHtml(old.HtmlContent)));

        byte[] ReadImage(string content)
        {
            if (content.StartsWith("data:", StringComparison.Ordinal) && TierHash.TryImageData(content, out var bytes))
                return bytes;
            return attachments.ResolveExistingPath(content) is { } path ? TierAttachmentStore.ReadImage(path) : [];
        }
    }

    private static bool EqualText(string left, string right) =>
        ContentPolicy.NormalizeLineEndings(left) == ContentPolicy.NormalizeLineEndings(right);

    private long Insert(SqliteTransaction tx, ClipboardEntry value)
    {
        var fields = StoredFields(value, TagPolicy.IsSensitive(value.Tags));
        return (long)tx.Scalar("""
            INSERT INTO clipboard_history(content_type,content,source_app,timestamp,preview,is_pinned,tags,use_count,
              pinned_order,content_hash,html_content,is_external,source_app_path,note,item_hotkey,item_hotkey_global,
              last_used_at,move_to_group_hotkey,move_to_group_hotkey_global,created_at,sort_at,tags_updated_at)
            VALUES($type,$content,$app,$sort,$preview,$pinned,$tags,$uses,$order,$hash,$html,$external,$path,$note,
              $itemHotkey,$itemGlobal,$used,$groupHotkey,$groupGlobal,$created,$sort,$tagTime)
            RETURNING id
            """, [.. fields, ("$pinned", value.IsPinned), ("$uses", value.UseCount), ("$order", value.PinnedOrder),
            ("$itemHotkey", value.ItemHotkey), ("$itemGlobal", value.ItemHotkeyGlobal), ("$used", value.LastUsedAt),
            ("$groupHotkey", value.MoveToGroupHotkey), ("$groupGlobal", value.MoveToGroupHotkeyGlobal),
            ("$created", value.CreatedAt)])!;
    }

    private void SavePayload(SqliteTransaction tx, ClipboardEntry value, bool recopy) =>
        tx.Execute("""
            UPDATE clipboard_history SET content_type=$type,content=$content,source_app=$app,
                timestamp=CASE WHEN $recopy THEN $sort ELSE timestamp END,preview=$preview,tags=$tags,
                use_count=use_count+$recopy,content_hash=$hash,html_content=$html,is_external=$external,
                source_app_path=$path,note=$note,sort_at=$sort,tags_updated_at=$tagTime WHERE id=$id
            """, [.. StoredFields(value, TagPolicy.IsSensitive(value.Tags)), ("$recopy", recopy), ("$id", value.Id)]);

    private (string Name, object? Value)[] StoredFields(ClipboardEntry value, bool sensitive) =>
    [
        ("$type", value.ContentType.ToStorage()), ("$content", Encode(value.Content, sensitive)),
        ("$app", value.SourceApp), ("$sort", value.SortAt), ("$preview", Encode(value.Preview, sensitive)),
        ("$tags", JsonSerializer.Serialize(value.Tags, TagJson)), ("$hash", value.ContentHash),
        ("$html", value.HtmlContent is null ? null : Encode(value.HtmlContent, sensitive)), ("$external", value.IsExternal),
        ("$path", value.SourceAppPath), ("$note", value.Note), ("$tagTime", value.TagsUpdatedAt)
    ];

    private string Encode(string value, bool sensitive) => sensitive ? secrets.Protect(value) : TierSecretProtector.EncodePlain(value);

    private void PreserveLegacy(RawEntry row)
    {
        if (SqliteSettingsStore.IsLegacy(row.Value.Content) || SqliteSettingsStore.IsLegacy(row.Value.Preview) ||
            SqliteSettingsStore.IsLegacy(row.Value.HtmlContent))
            storage.BackupBeforeLegacyRewrite();
    }

    private void RecordIdentityChange(SqliteTransaction tx, ClipboardEntry old, ClipboardContentType newType,
        long newWireHash, long now, bool explicitEdit)
    {
        long oldHash = WireHash(old);
        if ((old.ContentType, oldHash) == (newType, newWireHash))
            return;
        Tombstone(tx, old.ContentType, oldHash, now);
        if (!explicitEdit)
            return;
        const string key = "cloud_sync_edited_ids";
        var stored = (string?)tx.Scalar("SELECT value FROM settings WHERE key=$key", ("$key", key)) ?? "";
        var ids = new SortedSet<long>();
        foreach (string id in stored.Split(','))
        {
            if (long.TryParse(id, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                ids.Add(parsed);
        }
        ids.Add(old.Id);
        tx.Execute("""
            INSERT INTO settings(key,value) VALUES($key,$value)
            ON CONFLICT(key) DO UPDATE SET value=excluded.value
            """, ("$key", key), ("$value", string.Join(',', ids.Select(id => id.ToString(CultureInfo.InvariantCulture)))));
    }

    private long WireHash(ClipboardEntry value) => TierHash.Sync(value.ContentType, value.Content, attachments.ResolveExistingPath);

    private static void ClearTombstones(SqliteTransaction tx, ClipboardEntry value, long wireHash, long now) =>
        tx.Execute("DELETE FROM cloud_sync_tombstones WHERE content_type=$type AND content_hash IN ($local,$wire) AND deleted_at <= $now",
            ("$type", value.ContentType.ToStorage()), ("$local", value.ContentHash), ("$wire", wireHash), ("$now", now));

    private static void Tombstone(SqliteTransaction tx, ClipboardContentType type, long hash, long now) =>
        tx.Execute("""
            INSERT INTO cloud_sync_tombstones(content_type,content_hash,deleted_at) VALUES($type,$hash,$now)
            ON CONFLICT(content_type,content_hash) DO UPDATE SET deleted_at=MAX(deleted_at,excluded.deleted_at)
            """, ("$type", type.ToStorage()), ("$hash", hash), ("$now", now));

    private static RawEntry? Find(SqliteTransaction tx, long id) =>
        tx.Read($"SELECT {Columns} FROM clipboard_history WHERE id=$id", ReadRow, ("$id", id)).SingleOrDefault();

    private static RawEntry Require(SqliteTransaction tx, long id) =>
        Find(tx, id) ?? throw new KeyNotFoundException($"Clipboard entry {id} does not exist.");

    private static RawEntry ReadRow(SqliteDataReader row)
    {
        var type = ClipboardContentTypes.FromStorage(row.GetString(1));
        return new RawEntry(new ClipboardEntry
        {
            Id = row.GetInt64(0), ContentType = type ?? ClipboardContentType.Text, Content = row.GetString(2),
            SourceApp = row.GetString(3), Timestamp = row.GetInt64(4), Preview = row.GetString(5),
            IsPinned = row.GetInt64(6) == 1, Tags = TagPolicy.ReadJson(row.GetString(7)), UseCount = row.GetInt64(8),
            PinnedOrder = row.GetInt64(9), ContentHash = row.GetInt64(10), HtmlContent = NullableString(row, 11),
            IsExternal = row.GetInt64(12) == 1, SourceAppPath = NullableString(row, 13), Note = row.GetString(14),
            ItemHotkey = row.GetString(15), ItemHotkeyGlobal = row.GetInt64(16) == 1, LastUsedAt = row.GetInt64(17),
            MoveToGroupHotkey = row.GetString(18), MoveToGroupHotkeyGlobal = row.GetInt64(19) == 1,
            CreatedAt = row.GetInt64(20), SortAt = row.GetInt64(21), TagsUpdatedAt = row.GetInt64(22),
            IsUnavailable = type is null
        }, row.GetInt64(6));
    }

    private static string? NullableString(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) ? null : reader.GetString(ordinal);

    private ClipboardEntry Decode(RawEntry row)
    {
        var value = row.Value;
        string? html = null;
        if (value.IsUnavailable || !secrets.TryUnprotect(value.Content, out string content) ||
            !secrets.TryUnprotect(value.Preview, out string preview) ||
            (value.HtmlContent is not null && !secrets.TryUnprotect(value.HtmlContent, out html)))
            return value with { Content = "", Preview = "", HtmlContent = null, IsUnavailable = true, FilePreviewExists = false };
        return value with { Content = content, Preview = preview, HtmlContent = html };
    }

    private ClipboardEntry RequireDecoded(RawEntry row)
    {
        var value = Decode(row);
        if (value.IsUnavailable)
            throw new InvalidDataException($"Clipboard entry {value.Id} is unavailable. Its stored fields were preserved.");
        return value;
    }

    private ClipboardEntry ResolveMedia(ClipboardEntry value, bool relocateHtml = true)
    {
        if (value.IsUnavailable)
            return value;
        if (relocateHtml && value.HtmlContent is { } html)
            value = value with { HtmlContent = attachments.RelocateRichHtml(html) };
        if (value.ContentType.IsText())
            return value;
        bool exists = false;
        string content = string.Join('\n', value.Content.Split('\n').Select(path =>
        {
            if (value.ContentType == ClipboardContentType.Image && path.StartsWith("data:image/", StringComparison.Ordinal))
            {
                exists = true;
                return path;
            }
            string? resolved = attachments.ResolveExistingPath(path);
            string? managed = attachments.ManagedPath(path);
            exists |= resolved is not null || (managed is null && Directory.Exists(path.Trim()));
            return resolved ?? managed ?? path;
        }));
        return value with { Content = content, FilePreviewExists = exists };
    }

    private sealed record RawEntry(ClipboardEntry Value, long PinnedFlag);
}
