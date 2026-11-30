namespace YequToolCollection.Features.Clipboard.Core;

/// <summary>Process-local capture history. Image data URLs stay in memory until the process exits.</summary>
public sealed class SessionClipboardHistory(ISettingsStore settings, IClock clock) : IClipboardPipelineHistory
{
    private readonly object gate = new();
    private readonly Dictionary<long, ClipboardEntry> entries = [];
    private long nextId;

    public IReadOnlyList<ClipboardEntry> Snapshot()
    {
        lock (gate)
            return entries.Values.OrderByDescending(entry => entry.SortAt).ThenBy(entry => entry.Id).ToArray();
    }

    public Task<long> SaveAsync(ClipboardEntry entry, bool deduplicate = true, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            var old = deduplicate ? entries.Values.Where(candidate => SamePayload(entry, candidate))
                .OrderByDescending(candidate => candidate.ContentType == ClipboardContentType.RichText)
                .ThenByDescending(candidate => candidate.SortAt).ThenBy(candidate => candidate.Id).FirstOrDefault() : null;
            if (old?.ContentType == ClipboardContentType.RichText && entry.ContentType != ClipboardContentType.RichText &&
                ContentPolicy.BaiduShareTitle(entry.Content) is null)
                entry = entry with { ContentType = old.ContentType, HtmlContent = old.HtmlContent, Preview = old.Preview };
            var tags = TagPolicy.Normalize(old is null ? entry.Tags : old.Tags.Concat(entry.Tags));
            long now = clock.UnixTimeMilliseconds;
            long id = old?.Id ?? --nextId;
            long sort = entry.SortAt > 0 ? entry.SortAt : now;
            entries[id] = entry with
            {
                Id = id, CreatedAt = old?.CreatedAt ?? (entry.CreatedAt > 0 ? entry.CreatedAt : now),
                SortAt = sort, Timestamp = sort, Tags = Array.AsReadOnly(tags), LastUsedAt = old?.LastUsedAt ?? 0,
                UseCount = old?.UseCount ?? 0, Note = old is { Note.Length: > 0 } ? old.Note : entry.Note,
                TagsUpdatedAt = old is not null && old.Tags.SequenceEqual(tags) ? old.TagsUpdatedAt : tags.Length == 0 ? 0 : now
            };
            return Task.FromResult(id);
        }
    }

    public Task<ClipboardEntry?> GetAsync(long id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(entries.GetValueOrDefault(id));
    }

    internal void RemoveIfUnchanged(ClipboardEntry original)
    {
        lock (gate)
            if (ReferenceEquals(entries.GetValueOrDefault(original.Id), original)) entries.Remove(original.Id);
    }

    public Task<bool> RemoveAsync(long id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(entries.Remove(id));
    }

    public Task<bool> CompletePasteAsync(long id, bool moveToTop, bool deleteAfterPaste, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry))
                return Task.FromResult(false);
            if (deleteAfterPaste && !entry.IsPinned && entry.Tags.Count == 0)
                return Task.FromResult(entries.Remove(id));

            long now = clock.UnixTimeMilliseconds;
            long sort = moveToTop ? now : entry.SortAt;
            entries[id] = entry with { UseCount = entry.UseCount + 1, LastUsedAt = now, SortAt = sort, Timestamp = sort };
            return Task.FromResult(false);
        }
    }

    public Task<int> EnforceLimitAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(Remove(entries.Values.Where(RetentionPolicy.CanEvict)
                .OrderByDescending(entry => entry.SortAt).ThenBy(entry => entry.Id).Skip(RetentionPolicy.DefaultLimit)));
    }

    public Task<int> ClearFilteredAsync(HistoryClearFilter filter, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (gate)
            return Task.FromResult(Remove(entries.Values.Where(entry => RetentionPolicy.MatchesClear(entry, filter))));
    }

    public void ChangeTag(string name, string? replacement)
    {
        lock (gate)
        {
            foreach (var entry in entries.Values.Where(entry => entry.Tags.Contains(name, StringComparer.Ordinal)).ToArray())
            {
                var tags = TagPolicy.Normalize(entry.Tags.Select(tag => tag == name ? replacement : tag).OfType<string>());
                entries[entry.Id] = entry with { Tags = Array.AsReadOnly(tags), TagsUpdatedAt = clock.UnixTimeMilliseconds };
            }
        }
    }

    public Task EditAsync(long id, ClipboardEntry draft)
    {
        if (!draft.ContentType.IsText())
            throw new ArgumentException("Only text-like session clips can be edited.", nameof(draft));
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry))
                throw new KeyNotFoundException();
            entries[id] = entry with
            {
                ContentType = draft.ContentType, Content = draft.Content, HtmlContent = draft.HtmlContent,
                IsExternal = draft.IsExternal, FilePreviewExists = true,
                Preview = ContentPolicy.Preview(draft.ContentType, draft.Content, draft.HtmlContent),
                ContentHash = 0
            };
            return Task.CompletedTask;
        }
    }

    public Task SetNoteAsync(long id, string note)
    {
        lock (gate)
        {
            if (!entries.TryGetValue(id, out var entry))
                throw new KeyNotFoundException();
            entries[id] = entry with { Note = note };
            return Task.CompletedTask;
        }
    }

    public async Task<int> ExpireImagesAsync(CancellationToken cancellationToken = default)
    {
        var configuration = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
        if (RetentionPolicy.ImageCutoff(configuration, clock.UnixTimeMilliseconds) is not { } cutoff)
            return 0;
        var filter = new HistoryClearFilter(ClipboardContentType.Image, CreatedAtOrBefore: cutoff);
        lock (gate)
            return Remove(entries.Values.Where(entry => RetentionPolicy.MatchesClear(entry, filter)));
    }

    private int Remove(IEnumerable<ClipboardEntry> candidates)
    {
        var ids = candidates.Select(entry => entry.Id).ToArray();
        foreach (long id in ids)
            entries.Remove(id);
        return ids.Length;
    }

    private static bool SamePayload(ClipboardEntry left, ClipboardEntry right)
    {
        if (left.ContentType != right.ContentType && !(left.ContentType.IsText() && right.ContentType.IsText()))
            return false;
        if (ContentPolicy.NormalizeLineEndings(left.Content) != ContentPolicy.NormalizeLineEndings(right.Content))
            return false;
        return left.ContentType != ClipboardContentType.RichText || right.ContentType != ClipboardContentType.RichText ||
            ContentPolicy.NormalizeLineEndings(left.HtmlContent ?? "") == ContentPolicy.NormalizeLineEndings(right.HtmlContent ?? "");
    }
}
