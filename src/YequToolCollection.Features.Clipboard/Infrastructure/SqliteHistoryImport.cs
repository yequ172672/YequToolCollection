using System.Security.Cryptography;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    internal Task<(byte[] Plain, TransferReport Report)> ReadTransferAsync(CancellationToken token) =>
        storage.ReadAsync(tx =>
        {
            using var bytes = new MemoryStream();
            try
            {
                using var json = new Utf8JsonWriter(bytes);
                using var command = tx.Command($"SELECT {Columns} FROM clipboard_history ORDER BY id");
                using var rows = command.ExecuteReader();
                int count = 0;
                int excluded = 0;
                json.WriteStartObject();
                json.WriteStartArray("entries");
                while (rows.Read())
                {
                    token.ThrowIfCancellationRequested();
                    var row = ReadRow(rows);
                    var entry = RequireDecoded(row with { Value = row.Value with { IsUnavailable = false } });
                    if (row.Value.IsUnavailable || !entry.ContentType.IsText() || entry.IsExternal)
                    {
                        excluded++;
                        continue;
                    }
                    if (++count > TiezxTransfer.MaxRows)
                        throw new InvalidDataException("Transfer archives support up to 50,000 entries.");
                    JsonSerializer.Serialize(json, TiezxTransfer.Entry.FromEntry(entry), TiezxTransfer.WireJson);
                    if (json.BytesCommitted + json.BytesPending > TiezxTransfer.MaxPayloadBytes)
                        throw new InvalidDataException("The transfer archive exceeds 64 MiB.");
                }
                json.WriteEndArray();
                json.WriteNumber("excluded", excluded);
                json.WriteEndObject();
                json.Flush();
                return (bytes.ToArray(), new TransferReport(count, excluded));
            }
            finally { CryptographicOperations.ZeroMemory(bytes.GetBuffer()); }
        }, token);

    internal Task<int> ImportTransferAsync(IReadOnlyList<ClipboardEntry> entries, CancellationToken token) =>
        Mutate((tx, _) =>
        {
            long now = clock.UnixTimeMilliseconds;
            foreach (var source in entries)
            {
                token.ThrowIfCancellationRequested();
                // The v1 format carries literal text and HTML. It neither reads nor extracts files.
                long sort = source.SortAt > 0 ? source.SortAt : source.Timestamp;
                var entry = source with
                {
                    Timestamp = sort, SortAt = sort, CreatedAt = source.CreatedAt > 0 ? source.CreatedAt : source.Timestamp,
                    ContentHash = unchecked((long)TierHash.Text(source.Content)), Tags = TagPolicy.Normalize(source.Tags)
                };
                long id = Insert(tx, entry);
                SyncTags(tx, id, entry.Tags);
                ClearTombstones(tx, entry, WireHash(entry), now);
            }
            return entries.Count;
        }, token);

    internal Task<DittoImportReport> ImportDittoAsync(IEnumerable<DittoImporter.Clip> clips, CancellationToken token) =>
        Mutate((tx, candidates) =>
        {
            int scanned = 0, imported = 0, duplicates = 0, unsupported = 0;
            var warnings = new HashSet<string>(StringComparer.Ordinal);
            long now = clock.UnixTimeMilliseconds;
            foreach (var clip in clips)
            {
                token.ThrowIfCancellationRequested();
                scanned++;
                warnings.UnionWith(clip.Warnings);
                if (clip.Entries.Count == 0)
                    unsupported++;
                foreach (var source in clip.Entries)
                {
                    // Only encoded Ditto images can make managed files. Preserve rich
                    // markup without opening any paths named by archived HTML.
                    var entry = source.ContentType == ClipboardContentType.Image ? Prepare(source, now) : source with
                    {
                        ContentHash = unchecked((long)TierHash.Text(source.Content)),
                        Preview = ContentPolicy.Preview(source.ContentType, source.Content, source.HtmlContent)
                    };
                    if (entry.ContentType == ClipboardContentType.Image)
                        Collect(entry, candidates);
                    var duplicate = tx.Read($"""
                        SELECT {Columns} FROM clipboard_history
                        WHERE content_type=$type AND content_hash IN ($hash,0) ORDER BY sort_at DESC,id DESC
                        """, ReadRow, ("$type", entry.ContentType.ToStorage()), ("$hash", entry.ContentHash))
                        .Select(Decode).FirstOrDefault(row => !row.IsUnavailable &&
                            (entry.ContentType == ClipboardContentType.Image ? SamePayload(entry, row, attachments) :
                                EqualText(entry.Content, row.Content)));
                    if (duplicate is not null)
                    {
                        MergeDittoMetadata(duplicate, entry);
                        duplicates++;
                        continue;
                    }

                    long id = Insert(tx, entry);
                    SyncTags(tx, id, entry.Tags);
                    ClearTombstones(tx, entry, WireHash(entry), now);
                    imported++;
                }
            }
            token.ThrowIfCancellationRequested();
            return new DittoImportReport(scanned, imported, duplicates, unsupported, warnings.ToArray());

            void MergeDittoMetadata(ClipboardEntry old, ClipboardEntry entry) => tx.Execute("""
                UPDATE clipboard_history SET
                    note=CASE WHEN TRIM(note)='' THEN $note ELSE note END,
                    item_hotkey=CASE WHEN item_hotkey='' THEN $item ELSE item_hotkey END,
                    item_hotkey_global=CASE WHEN item_hotkey='' THEN $itemGlobal ELSE item_hotkey_global END,
                    last_used_at=MAX(last_used_at,$used),
                    move_to_group_hotkey=CASE WHEN move_to_group_hotkey='' THEN $group ELSE move_to_group_hotkey END,
                    move_to_group_hotkey_global=CASE WHEN move_to_group_hotkey='' THEN $groupGlobal ELSE move_to_group_hotkey_global END
                WHERE id=$id
                """, ("$id", old.Id), ("$note", entry.Note), ("$item", entry.ItemHotkey),
                ("$itemGlobal", entry.ItemHotkeyGlobal), ("$used", entry.LastUsedAt),
                ("$group", entry.MoveToGroupHotkey), ("$groupGlobal", entry.MoveToGroupHotkeyGlobal));
        }, token);
}
