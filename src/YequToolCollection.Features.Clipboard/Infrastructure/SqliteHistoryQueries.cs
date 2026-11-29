using YequToolCollection.Features.Clipboard.Core;
using Microsoft.Data.Sqlite;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed partial class SqliteHistoryStore
{
    private const int ReadBatchSize = 128;
    private const string QueryFilter = """
        EXISTS(SELECT 1 FROM entry_tags WHERE entry_id=clipboard_history.id AND tag=$tag COLLATE NOCASE)
        """;

    public Task<HistoryPage> QueryAsync(HistoryQuery query, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var parsed = ParsedSearchQuery.Parse(query.Search);
            return parsed.IsSearch ? Search(query, parsed, cancellationToken) : ListHistory(query, cancellationToken);
        }, cancellationToken);

    private HistoryPage ListHistory(HistoryQuery query, CancellationToken token)
    {
        int count = Math.Clamp(query.PageSize, 1, SearchPolicy.ResultLimit);
        var values = new List<ClipboardEntry>(count);
        var unavailable = new List<long>();
        var cursor = query.After;
        var last = cursor;
        var filter = HistoryFilters(query, query.Tag);
        bool pinsFirst = query.PinsFirst && query.Sort != HistorySort.Recent;
        string pinned = pinsFirst ? "is_pinned" : "0";
        string pinOrder = pinsFirst ? "CASE WHEN is_pinned=1 THEN pinned_order ELSE 0 END" : "0";
        string primary = query.Sort switch
        {
            HistorySort.Created => "CASE WHEN created_at > 0 THEN created_at ELSE sort_at END",
            HistorySort.LastUsed => "last_used_at",
            HistorySort.Usage => "use_count",
            _ => "0"
        };
        if (pinsFirst && query.Sort is HistorySort.Created or HistorySort.LastUsed or HistorySort.Usage)
            primary = $"CASE WHEN is_pinned=1 THEN 0 ELSE {primary} END";

        while (true)
        {
            token.ThrowIfCancellationRequested();
            string range = cursor is null ? "" : $"AND ({pinned},{pinOrder},{primary},sort_at,id) < ($pinned,$pinOrder,$sortValue,$sort,$id)";
            (string, object?)[] args = cursor is null ? filter.Parameters :
            [
                ..filter.Parameters, ("$pinned", cursor.Pinned), ("$pinOrder", cursor.PinOrder),
                ("$sortValue", cursor.SortValue), ("$sort", cursor.SortAt), ("$id", cursor.Id)
            ];
            var rows = storage.Read(tx => tx.Read($"""
                SELECT {Columns},{pinned} AS page_pinned,{pinOrder} AS page_pin_order,{primary} AS page_sort_value
                FROM clipboard_history WHERE {filter.Sql} {range}
                ORDER BY page_pinned DESC,page_pin_order DESC,page_sort_value DESC,sort_at DESC,id DESC LIMIT $limit
                """, row => (Raw: ReadRow(row), Cursor: new HistoryCursor(row.GetInt64(23), row.GetInt64(24),
                    row.GetInt64(25), row.GetInt64(21), row.GetInt64(0))),
                [..args, ("$limit", ReadBatchSize)]));
            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                cursor = row.Cursor;
                var value = Decode(row.Raw);
                if (value.IsUnavailable)
                {
                    if (unavailable.Count < SearchPolicy.ResultLimit)
                        unavailable.Add(value.Id);
                    if (values.Count == count)
                        last = cursor;
                    continue;
                }
                if (values.Count == count)
                    return new(values, last, unavailable);
                values.Add(PageEntry(value, query.IncludePayload));
                last = cursor;
            }
            if (rows.Count < ReadBatchSize)
                return new(values, null, unavailable);
        }
    }

    private HistoryPage Search(HistoryQuery query, ParsedSearchQuery parsed, CancellationToken token)
    {
        if (parsed is { Scope: SearchScope.Tag, Term.Length: 0 })
            return new([], null, []);

        int used = Math.Clamp(query.After?.Returned ?? 0, 0, SearchPolicy.ResultLimit);
        int count = Math.Min(Math.Clamp(query.PageSize, 1, SearchPolicy.ResultLimit), SearchPolicy.ResultLimit - used);
        if (count == 0)
            return new([], null, []);

        var best = new PriorityQueue<ClipboardEntry, (int Rank, long Sort, long Id)>();
        var unavailable = new List<long>();
        long? scanSort = null;
        long? scanId = null;
        bool hasMetadata = query.After?.Rank > 4;
        bool bodyOnly = query.After is { Rank: > 0 and <= 4 } && parsed.Scope == SearchScope.All;
        if (parsed.Scope == SearchScope.Tag && query.Tag is not null && !TagPolicy.EqualsAsciiIgnoreCase(query.Tag, parsed.Term))
            return new([], null, []);
        var filter = HistoryFilters(query, parsed.Scope == SearchScope.Tag ? parsed.Term : query.Tag);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            string range = scanSort is null ? "" : "AND (sort_at,id) < ($scanSort,$scanId)";
            (string, object?)[] args = scanSort is null ? filter.Parameters :
                [..filter.Parameters, ("$scanSort", scanSort), ("$scanId", scanId)];
            var rows = storage.Read(tx => tx.Read($"""
                SELECT {Columns} FROM clipboard_history WHERE {filter.Sql} {range}
                ORDER BY sort_at DESC,id DESC LIMIT $limit
                """, ReadRow, [..args, ("$limit", ReadBatchSize)]));

            foreach (var row in rows)
            {
                token.ThrowIfCancellationRequested();
                scanSort = row.Value.SortAt;
                scanId = row.Value.Id;
                int metadata = bodyOnly ? 0 : SearchPolicy.MetadataScore(row.Value.Note, row.Value.Tags, parsed);
                if (metadata == 0 && (parsed.Scope != SearchScope.All || hasMetadata))
                    continue;

                var value = Decode(row);
                if (value.IsUnavailable)
                {
                    if (unavailable.Count < SearchPolicy.ResultLimit)
                        unavailable.Add(value.Id);
                    continue;
                }
                // TieZ searches bodies only if the metadata pass yielded no results.
                if (parsed.Scope == SearchScope.All && metadata > 0 && !hasMetadata)
                {
                    hasMetadata = true;
                    best.Clear();
                }
                int body = parsed.Scope == SearchScope.All && metadata == 0 ? SearchPolicy.BodyScore(value, parsed.Term) : 0;
                int rank = SearchPolicy.Combine(metadata, body, parsed.Scope);
                if (rank == 0)
                    continue;
                var order = (rank, value.SortAt, value.Id);
                if (query.After is { } after && order.CompareTo((after.Rank, after.SortAt, after.Id)) >= 0)
                    continue;
                best.Enqueue(value, order);
                if (best.Count > count + 1)
                    best.Dequeue();
            }
            if (rows.Count < ReadBatchSize)
                break;
        }

        var ranked = best.UnorderedItems.OrderByDescending(item => item.Priority).ToArray();
        var page = ranked.Take(count).Select(item => PageEntry(item.Element, query.IncludePayload)).ToArray();
        HistoryCursor? next = null;
        if (ranked.Length > count && used + count < SearchPolicy.ResultLimit)
        {
            var position = ranked[count - 1].Priority;
            next = new(0, 0, 0, position.Sort, position.Id, position.Rank, used + count);
        }
        return new(page, next, unavailable);
    }

    private ClipboardEntry PageEntry(ClipboardEntry value, bool includePayload)
    {
        var resolved = ResolveMedia(value, relocateHtml: includePayload);
        return includePayload ? resolved : resolved with { Content = "", HtmlContent = null };
    }

    private static (string Sql, (string, object?)[] Parameters) HistoryFilters(HistoryQuery query, string? tag)
    {
        var clauses = new List<string>();
        var parameters = new List<(string, object?)>();
        if (query.ContentType is { } type)
        {
            clauses.Add("content_type=$type");
            parameters.Add(("$type", type.ToStorage()));
        }
        if (tag is not null)
        {
            clauses.Add(QueryFilter);
            parameters.Add(("$tag", tag));
        }
        return (clauses.Count == 0 ? "1" : string.Join(" AND ", clauses), parameters.ToArray());
    }
}
