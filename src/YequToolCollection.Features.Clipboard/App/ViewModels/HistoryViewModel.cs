using System.Collections.ObjectModel;
using System.Diagnostics;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.App;

public sealed class HistoryViewModel(
    Func<HistoryQuery, CancellationToken, Task<HistoryPage>> query,
    Func<long, CancellationToken, Task<ClipboardEntry?>> get,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : ObservableState, IDisposable
{
    public static readonly TimeSpan SearchDelay = TimeSpan.FromMilliseconds(120);
    private readonly Func<TimeSpan, CancellationToken, Task> delay = delay ?? Task.Delay;
    private CancellationTokenSource? queryWork;
    private CancellationTokenSource? detailWork;
    private HistoryCursor? next;
    private string search = "";
    private ClipboardContentType? type;
    private string? tag;
    private HistorySort sort = HistorySort.Activity;
    private ClipboardEntry? selected;
    private ClipboardEntry? detail;
    private string? error;
    private bool active;
    private bool composing;
    private bool loading;
    private long? revealedId;

    public ObservableCollection<ClipboardEntry> Items { get; } = [];
    public string SearchText => search;
    public ClipboardContentType? TypeFilter => type;
    public string? TagFilter => tag;
    public HistorySort Sort => sort;
    public bool HasMore => next is not null;
    public bool IsLoading { get => loading; private set => Set(ref loading, value); }
    public string? Error { get => error; private set => Set(ref error, value); }
    public ClipboardEntry? Selected { get => selected; private set => Set(ref selected, value); }
    public ClipboardEntry? Detail { get => detail; private set => Set(ref detail, value); }
    public IReadOnlyDictionary<long, int> QuickSlots { get; private set; } = new Dictionary<long, int>();
    public long? RevealedId { get => revealedId; private set => Set(ref revealedId, value); }

    public Task ShowAsync()
    {
        active = true;
        return RefreshAsync();
    }

    public void Hide()
    {
        active = composing = false;
        Cancel(ref queryWork);
        Cancel(ref detailWork);
        Detail = null;
        RevealedId = null;
        IsLoading = false;
    }

    public void BeginComposition()
    {
        composing = true;
        Cancel(ref queryWork);
        IsLoading = false;
    }

    public Task EndCompositionAsync(string value)
    {
        composing = false;
        return SearchAsync(value);
    }

    public Task SearchAsync(string value)
    {
        Set(ref search, value, nameof(SearchText));
        UpdateQuickSlots();
        return ReloadAsync(debounce: true, preserveExtent: false);
    }

    public Task FilterAsync(ClipboardContentType? contentType, string? selectedTag)
    {
        Set(ref type, contentType, nameof(TypeFilter));
        Set(ref tag, selectedTag, nameof(TagFilter));
        UpdateQuickSlots();
        return ReloadAsync(debounce: false, preserveExtent: false);
    }

    public Task RefreshAsync() => ReloadAsync(debounce: false, preserveExtent: true);

    public Task SortAsync(HistorySort mode) => Set(ref sort, mode, nameof(Sort))
        ? ReloadAsync(debounce: false, preserveExtent: true) : Task.CompletedTask;

    internal async Task ReorderPinsAsync(IHistoryStore store, long sourceId, long targetId, bool before,
        CancellationToken token)
    {
        // Filtered or paged views can omit pins between the source and the destination.
        var pins = new List<ClipboardEntry>();
        var request = new HistoryQuery(PageSize: 100, Sort: HistorySort.Manual);
        while (true)
        {
            var page = await store.QueryAsync(request, token);
            pins.AddRange(page.Entries.TakeWhile(entry => entry.IsPinned));
            if (page.Next is not { Pinned: 1 } nextPin || page.Entries.Any(entry => !entry.IsPinned))
                break;
            request = request with { After = nextPin };
        }

        int source = pins.FindIndex(entry => entry.Id == sourceId);
        int target = pins.FindIndex(entry => entry.Id == targetId);
        if (source < 0 || target < 0 || source == target)
            return;
        int destination = target + (before ? 0 : 1) - (source < target ? 1 : 0);
        if (source == destination)
            return;

        var slots = pins.Select(entry => entry.PinnedOrder).ToArray();
        if (slots.Distinct().Count() != slots.Length)
            slots = Enumerable.Range(1, pins.Count).Reverse().Select(order => (long)order).ToArray();
        var moving = pins[source];
        pins.RemoveAt(source);
        pins.Insert(destination, moving);
        var changes = pins.Select((entry, index) => (entry.Id, entry.PinnedOrder, Order: slots[index]))
            .Where(entry => entry.PinnedOrder != entry.Order)
            .ToDictionary(entry => entry.Id, entry => entry.Order);
        await store.ReorderPinsAsync(changes, token);
    }

    private async Task ReloadAsync(bool debounce, bool preserveExtent)
    {
        if (!active || composing)
            return;

        Cancel(ref queryWork);
        var work = queryWork = new();
        var token = work.Token;
        next = null;
        Notify(nameof(HasMore));
        IsLoading = true;
        Error = null;
        try
        {
            if (debounce)
                await delay(SearchDelay, token);
            token.ThrowIfCancellationRequested();
            var request = new HistoryQuery(search, type, tag, Sort: sort);
            var page = await query(request, token);
            token.ThrowIfCancellationRequested();
            long? id = Selected?.Id;
            int previousCount = Items.Count;
            var rows = page.Entries.ToList();
            var ids = rows.Select(item => item.Id).ToHashSet();
            // A live refresh can move the selected row beyond the first page.
            while (preserveExtent && id is { } selectedId && !ids.Contains(selectedId) &&
                rows.Count < previousCount && page.Next is { } cursor)
            {
                page = await query(request with { After = cursor }, token);
                token.ThrowIfCancellationRequested();
                rows.AddRange(page.Entries.Where(item => ids.Add(item.Id)));
                if (page.Next == cursor)
                    break;
            }

            Items.Clear();
            foreach (var item in rows)
                Items.Add(item);
            next = page.Next;
            UpdateQuickSlots();
            Notify(nameof(HasMore));
            var selection = Items.FirstOrDefault(item => item.Id == id) ?? Items.FirstOrDefault();
            var hydrate = SelectAsync(selection, refresh: true);
            // An equivalent summary can survive a refresh even though WPF cleared its selected container.
            Notify(nameof(Selected));
            if (ReferenceEquals(queryWork, work))
                IsLoading = false;
            await hydrate;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex, token); }
        finally
        {
            if (ReferenceEquals(queryWork, work))
                IsLoading = false;
        }
    }

    public async Task LoadMoreAsync()
    {
        if (!active || composing || IsLoading || next is null || queryWork is null)
            return;
        var work = queryWork;
        var token = work.Token;
        IsLoading = true;
        try
        {
            var page = await query(new(search, type, tag, Sort: sort, After: next), token);
            token.ThrowIfCancellationRequested();
            var ids = Items.Select(item => item.Id).ToHashSet();
            foreach (var item in page.Entries.Where(item => ids.Add(item.Id)))
                Items.Add(item);
            next = page.Next;
            UpdateQuickSlots();
            Notify(nameof(HasMore));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex, token); }
        finally
        {
            if (ReferenceEquals(queryWork, work))
                IsLoading = false;
        }
    }

    private void UpdateQuickSlots()
    {
        QuickSlots = TypeFilter is null && TagFilter is null && !ParsedSearchQuery.Parse(SearchText).IsSearch
            ? Items.Where(item => item.IsPinned).Take(9).Select((item, index) => (item.Id, Slot: index + 1))
                .ToDictionary(item => item.Id, item => item.Slot)
            : new Dictionary<long, int>();
        Notify(nameof(QuickSlots));
    }

    public async Task SelectAsync(ClipboardEntry? entry, bool refresh = false)
    {
        if (!active || (!refresh && Selected?.Id == entry?.Id))
            return;
        Cancel(ref detailWork);
        if (Selected?.Id != entry?.Id)
            RevealedId = null;
        Selected = entry;
        if (!refresh || Detail?.Id != entry?.Id)
            Detail = null;
        if (entry is null)
            return;

        var work = detailWork = new();
        var token = work.Token;
        try
        {
            var value = await get(entry.Id, token);
            token.ThrowIfCancellationRequested();
            Detail = value;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) { Report(ex, token); }
    }

    public void Reveal()
    {
        if (active)
            RevealedId = Selected?.Id;
    }

    public void HideReveal() => RevealedId = null;

    public void ToggleReveal(ClipboardEntry entry)
    {
        if (!active || Selected?.Id != entry.Id)
            return;
        RevealedId = RevealedId == entry.Id ? null : entry.Id;
    }

    public void PreferSelection(long id, ClipboardEntry previous)
    {
        Selected = previous with { Id = id };
        Detail = null;
        RevealedId = null;
    }

    private void Report(Exception error, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return;
        Trace.TraceError("History query failed: {0}", error.GetType().Name);
        Error = "HistoryError";
    }

    private static void Cancel(ref CancellationTokenSource? source)
    {
        source?.Cancel();
        source?.Dispose();
        source = null;
    }

    public void Dispose() => Hide();
}
