using System.Collections.Concurrent;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class HistoryWorkspace(IHistoryStore durable, SessionClipboardHistory session)
{
    private readonly ConcurrentDictionary<long, ClipboardEntry> suppressed = new();

    private async Task<HistoryPage> ListAsync(HistoryQuery query, CancellationToken token)
    {
        var local = Snapshot();
        var disk = await durable.QueryAsync(query, token);
        if (local.Length == 0)
            return disk;

        return await Task.Run(() =>
        {
            var matches = local.Where(item =>
                (query.ContentType is null || item.ContentType == query.ContentType) &&
                (query.Tag is null || item.Tags.Any(tag => TagPolicy.EqualsAsciiIgnoreCase(tag, query.Tag))));
            var sessionRows = matches.Select(item => (Item: item, Key: ListKey(item, query)));
            var diskRows = disk.Entries.Select(item => (Item: item, Key: ListKey(item, query)));
            var rows = diskRows.Concat(sessionRows)
                .Where(row => query.After is null || Compare(row.Key, query.After) < 0)
                .OrderByDescending(row => row.Key, Comparer<HistoryCursor>.Create(Compare))
                .Take(query.PageSize + 1).ToArray();
            var items = rows.Take(query.PageSize).Select(row => Summary(row.Item)).ToArray();
            bool more = rows.Length > query.PageSize || disk.Next is not null;
            return new HistoryPage(items, more && items.Length > 0 ? rows[items.Length - 1].Key : null, disk.UnavailableIds);
        }, token);
    }

    public async Task<HistoryPage> BrowseAsync(HistoryQuery query, CancellationToken token)
    {
        var parsed = ParsedSearchQuery.Parse(query.Search);
        if (!parsed.IsSearch)
            return await ListAsync(query, token);

        var local = Snapshot();
        if (local.Length == 0)
            return await durable.QueryAsync(query, token);

        // Ranking a mixed page needs its durable text bodies, so hydrate only the
        // durable page being merged. Callers still receive summaries.
        var disk = await durable.QueryAsync(query with { IncludePayload = true }, token);
        return await Task.Run(() =>
        {
            var durableRows = disk.Entries.Select(Ranked).ToArray();
            var sessionRows = local.Where(item =>
                (query.ContentType is null || item.ContentType == query.ContentType) &&
                (query.Tag is null || item.Tags.Any(tag => TagPolicy.EqualsAsciiIgnoreCase(tag, query.Tag))))
                .Select(Ranked).ToArray();
            bool diskMetadata = durableRows.Any(row => row.Key.Rank > 4);
            bool metadata = parsed.Scope == SearchScope.All &&
                (query.After is { Rank: > 4 } || diskMetadata || sessionRows.Any(row => row.Key.Rank > 4));
            int used = query.After?.Returned ?? 0;
            int count = Math.Min(query.PageSize, SearchPolicy.ResultLimit - used);
            var rows = durableRows.Concat(sessionRows).Where(row => row.Key.Rank > (metadata ? 4 : 0) &&
                    (query.After is null || Compare(row.Key, query.After) < 0))
                .OrderByDescending(row => row.Key, Comparer<HistoryCursor>.Create(Compare))
                .Take(count + 1).ToArray();
            var entries = rows.Take(count).Select(row => Summary(row.Item)).ToArray();
            bool more = rows.Length > count || disk.Next is not null && (!metadata || diskMetadata);
            var next = more && entries.Length > 0 && used + entries.Length < SearchPolicy.ResultLimit
                ? rows[entries.Length - 1].Key with { Returned = used + entries.Length } : null;
            return new HistoryPage(entries, next, disk.UnavailableIds);

            (ClipboardEntry Item, HistoryCursor Key) Ranked(ClipboardEntry item) =>
                (item, new(0, 0, 0, item.SortAt, item.Id, SearchPolicy.Rank(item, parsed)));
        }, token);
    }

    public async Task<ClipboardEntry?> GetAsync(long id, CancellationToken token = default)
    {
        if (id > 0)
            return await durable.GetAsync(id, token);
        var item = await session.GetAsync(id, token);
        return item is not null && IsVisible(item) ? item : null;
    }

    public async Task<long> PromoteAsync(long id)
    {
        if (id > 0)
            return id;
        var item = await GetAsync(id) ?? throw new KeyNotFoundException();
        long promoted = (await durable.SaveCaptureAsync(item with { Id = 0 }, deduplicate: true, enforceLimit: false)).Id;
        suppressed[id] = item;
        return promoted;
    }

    public async Task<long> PinAsync(long id, bool pin)
    {
        id = await PromoteAsync(id);
        await durable.SetPinnedAsync(id, pin);
        return id;
    }

    public async Task<long> AnnotateAsync(long id, string note, string[] tags)
    {
        id = await PromoteAsync(id);
        var existingTags = await durable.GetSavedTagsAsync();
        foreach (string tag in tags.Where(tag => !existingTags.Any(saved => TagPolicy.EqualsAsciiIgnoreCase(saved.Name, tag))))
            await durable.SaveTagAsync(new(tag));
        var previous = await durable.GetAsync(id) ?? throw new KeyNotFoundException();
        if (previous.Note != note)
            await durable.SetNoteAsync(id, note);
        if (!previous.Tags.SequenceEqual(tags))
            await durable.SetTagsAsync(id, tags);
        return id;
    }

    public async Task DeleteAsync(long id)
    {
        if (id > 0)
            await durable.DeleteAsync(id);
        else
            await session.RemoveAsync(id);
    }

    public async Task<int> ClearAsync(HistoryClearFilter filter)
    {
        int removed = await durable.ClearFilteredAsync(filter);
        return removed + await session.ClearFilteredAsync(filter);
    }

    internal static HistoryClearFilter? ToolbarClearFilter(ClipboardContentType? type, string? tag, string search)
    {
        string text = search.Trim();
        if (text.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
        {
            string term = text[4..].Trim();
            if (term.Length == 0 || (tag is not null && !TagPolicy.EqualsAsciiIgnoreCase(tag, term)))
                return null;
            tag ??= term;
        }
        return new(type, tag, PreserveNotes: tag is null);
    }

    public async Task<ClipboardEntry?> LatestAsync(CancellationToken token)
    {
        var page = await durable.QueryAsync(new(PageSize: 1, Sort: HistorySort.Recent), token);
        return page.Entries.Concat(Snapshot()).OrderByDescending(item => item.SortAt).FirstOrDefault();
    }

    public async Task<IReadOnlyList<SavedTag>> TagsAsync(CancellationToken token)
    {
        var tags = await TagUsagesAsync(token);
        return tags.Select(tag => new SavedTag(tag.Name, tag.Color)).ToArray();
    }

    public async Task<IReadOnlyList<TagUsage>> TagUsagesAsync(CancellationToken token = default)
    {
        var disk = await durable.GetTagUsagesAsync(token);
        var local = Snapshot().SelectMany(entry => TagPolicy.Normalize(entry.Tags)).GroupBy(tag => tag)
            .Select(group => new TagUsage(group.Key, null, group.LongCount()));
        return disk.Concat(local).GroupBy(tag => tag.Name, StringComparer.Ordinal)
            .Select(group => new TagUsage(group.Key, group.First().Color, group.Sum(tag => tag.Count)))
            .OrderByDescending(tag => tag.Count).ThenBy(tag => tag.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    public Task SaveTagAsync(SavedTag tag) => durable.SaveTagAsync(tag);

    public Task<long> AddTaggedClipAsync(ClipboardEntry draft, string tag) =>
        durable.SaveAsync(draft with { SourceApp = "Manual", Tags = [tag] }, deduplicate: false);

    public async Task<long> SaveManualEditAsync(ClipboardEntry original, ClipboardEntry draft)
    {
        if (original.Content == draft.Content && original.ContentType == draft.ContentType &&
            original.HtmlContent == draft.HtmlContent && original.IsExternal == draft.IsExternal) return original.Id;
        if (original.Id > 0)
        {
            await EditClipAsync(original.Id, draft);
            return original.Id;
        }
        var replacement = original with { Id = 0, Content = draft.Content, ContentType = draft.ContentType,
            HtmlContent = draft.HtmlContent, IsExternal = draft.IsExternal, Preview = "", ContentHash = 0 };
        long id = (await durable.SaveCaptureAsync(replacement, deduplicate: false, enforceLimit: false)).Id;
        session.RemoveIfUnchanged(original);
        return id;
    }

    public Task EditClipAsync(long id, ClipboardEntry draft) => id < 0
        ? session.EditAsync(id, draft)
        : durable.EditAsync(id, draft.ContentType, draft.Content, draft.HtmlContent, draft.IsExternal);

    public Task SetNoteAsync(long id, string note) => id < 0 ? session.SetNoteAsync(id, note) : durable.SetNoteAsync(id, note);

    public async Task ChangeTagAsync(string name, string? replacement, bool merge = false)
    {
        if (TagPolicy.IsSensitive([name]))
            throw new InvalidOperationException("Privacy tags cannot be renamed or removed.");
        if (replacement is null)
            await durable.DeleteTagAsync(name);
        else if (merge)
            await durable.MergeTagAsync(name, replacement);
        else
            await durable.RenameTagAsync(name, replacement);
        session.ChangeTag(name, replacement);
    }

    private ClipboardEntry[] Snapshot()
    {
        var values = session.Snapshot();
        var live = values.Select(item => item.Id).ToHashSet();
        foreach (long id in suppressed.Keys)
        {
            if (!live.Contains(id))
                suppressed.TryRemove(id, out _);
        }
        return values.Where(IsVisible).ToArray();
    }

    private bool IsVisible(ClipboardEntry item) =>
        !suppressed.TryGetValue(item.Id, out var removed) || removed.SortAt != item.SortAt || removed.Content != item.Content;

    private static ClipboardEntry Summary(ClipboardEntry entry) => entry with { Content = "", HtmlContent = null };

    private static HistoryCursor ListKey(ClipboardEntry item, HistoryQuery query)
    {
        bool pinned = item.IsPinned && query.PinsFirst && query.Sort != HistorySort.Recent;
        long primary = pinned ? 0 : query.Sort switch
        {
            HistorySort.Created => item.CreatedAt > 0 ? item.CreatedAt : item.SortAt,
            HistorySort.LastUsed => item.LastUsedAt,
            HistorySort.Usage => item.UseCount,
            _ => 0
        };
        return new(pinned ? 1 : 0, pinned ? item.PinnedOrder : 0, primary, item.SortAt, item.Id);
    }

    private static int Compare(HistoryCursor first, HistoryCursor second) =>
        (first.Rank, first.Pinned, first.PinOrder, first.SortValue, first.SortAt, first.Id)
            .CompareTo((second.Rank, second.Pinned, second.PinOrder, second.SortValue, second.SortAt, second.Id));
}
