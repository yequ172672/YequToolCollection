using HotkeyChord = YequToolCollection.Contracts.Ipc.HotkeyChord;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

/// <summary>Uses the dispatcher-owned hotkey manager and the normal paste/history mutation paths.</summary>
internal sealed class Win32ItemShortcuts : IAsyncDisposable
{
    private readonly SqliteHistoryStore history;
    private readonly SessionClipboardHistory session;
    private readonly HostHotkeys hotkeys;
    private readonly PasteQueueService paste;
    private readonly HostPasteTargets foreground;
    private readonly SynchronizationContext ui;
    private readonly Timer refresh;
    private readonly CancellationTokenSource stopping = new();
    private readonly Dictionary<string, (ItemShortcut Shortcut, IDisposable Lease)> registered = new(StringComparer.Ordinal);
    private ItemShortcut[] local = [];
    private bool reading;
    private bool refreshPending;
    private bool suspended;
    private Task? pendingAction;
    private bool disposed;

    internal Win32ItemShortcuts(SqliteHistoryStore history, SessionClipboardHistory session, HostHotkeys hotkeys,
        PasteQueueService paste, HostPasteTargets foreground, SynchronizationContext ui)
    {
        this.history = history;
        this.session = session;
        this.hotkeys = hotkeys;
        this.paste = paste;
        this.foreground = foreground;
        this.ui = ui;
        refresh = new(_ => ui.Post(RefreshTick, null));
        history.Mutated += Schedule;
        Schedule();
    }

    public event Action<ItemShortcut>? RegistrationConflict;
    public event Action<ItemShortcut>? Executed;

    private void Schedule()
    {
        ui.Post(_ => { if (!disposed && !suspended) refresh.Change(200, Timeout.Infinite); }, null);
    }

    private async void RefreshTick(object? _)
    {
        if (reading)
        {
            refreshPending = true;
            return;
        }
        if (disposed || suspended)
            return;
        reading = true;
        try
        {
            var shortcuts = await history.GetItemShortcutsAsync(stopping.Token);
            if (disposed || suspended)
                return;
            local = shortcuts.Where(shortcut => !shortcut.Global).ToArray();
            var desired = shortcuts.Where(shortcut => shortcut.Global).ToDictionary(Command);
            foreach (string command in registered.Keys.Where(key => !desired.TryGetValue(key, out var shortcut) || shortcut != registered[key].Shortcut).ToArray())
            {
                registered[command].Lease.Dispose();
                registered.Remove(command);
            }
            foreach (var (command, shortcut) in desired)
            {
                if (registered.ContainsKey(command))
                    continue;
                try { registered.Add(command, (shortcut, hotkeys.Register(shortcut.Chord, () => Dispatch(shortcut)))); }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentException)
                {
                    RegistrationConflict?.Invoke(shortcut);
                }
            }
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Item shortcut refresh failed: {0}", error.GetType().Name); }
        finally
        {
            reading = false;
            if (refreshPending && !disposed && !suspended) refresh.Change(200, Timeout.Infinite);
            refreshPending = false;
        }
    }

    private void Dispatch(ItemShortcut binding)
    {
        if (!disposed && !suspended && pendingAction is not { IsCompleted: false })
            pendingAction = DispatchAsync(binding);
    }

    private async Task DispatchAsync(ItemShortcut binding)
    {
        try
        {
            if (await ExecuteAsync(binding, new(foreground.Freeze()), cancellationToken: stopping.Token))
                Executed?.Invoke(binding);
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError("Item shortcut failed: {0}", error.GetType().Name); }
    }

    internal ItemShortcut? MatchLocal(uint modifiers, uint key)
    {
        return local.FirstOrDefault(binding => HotkeyChord.TryParse(binding.Chord, out uint mods, out uint vk) && mods == modifiers && vk == key);
    }

    public async Task<bool> TryLocalAsync(string chord, PasteRequest request, long? selectedItemId = null,
        string? currentGroup = null, CancellationToken cancellationToken = default)
    {
        if (!HotkeyChord.TryParse(chord, out uint modifiers, out uint key))
            return false;
        var binding = MatchLocal(modifiers, key);
        if (binding is null)
            return false;
        if (await ExecuteAsync(binding, request, selectedItemId, currentGroup, cancellationToken))
            Executed?.Invoke(binding);
        return true;
    }

    public async Task<bool> ExecuteAsync(ItemShortcut binding, PasteRequest request, long? selectedItemId = null,
        string? currentGroup = null, CancellationToken cancellationToken = default)
    {
        if (binding.Action == ItemShortcutAction.Paste)
            return await paste.PasteAsync(binding.ItemId, request, cancellationToken).ConfigureAwait(false) is PasteOutcome.Pasted or PasteOutcome.Copied;
        if (binding.Group is null)
            return false;
        var anchor = await history.GetAsync(binding.ItemId, cancellationToken).ConfigureAwait(false);
        if (anchor is null || !anchor.Tags.Contains(binding.Group))
            return false;
        if (selectedItemId is null)
        {
            var recent = await history.QueryAsync(new(PageSize: 1, Sort: HistorySort.Recent), cancellationToken).ConfigureAwait(false);
            selectedItemId = recent.Entries.Concat(session.Snapshot()).MaxBy(item => item.SortAt)?.Id;
        }
        if (selectedItemId is not { } id)
            return false;
        if (id < 0)
        {
            var item = await session.GetAsync(id, cancellationToken).ConfigureAwait(false);
            if (item is null)
                return false;
            id = (await history.SaveCaptureAsync(item with { Id = 0 }, deduplicate: true, enforceLimit: false,
                cancellationToken).ConfigureAwait(false)).Id;
            await session.RemoveAsync(item.Id, cancellationToken).ConfigureAwait(false);
        }
        return await history.MoveToGroupAsync(id, binding.Group, currentGroup, cancellationToken).ConfigureAwait(false);
    }

    private static string Command(ItemShortcut shortcut) => FormattableString.Invariant($"history:{shortcut.Action}:{shortcut.ItemId}");

    public void SetSuspended(bool value)
    {
        suspended = value;
        if (value)
        {
            refresh.Change(Timeout.Infinite, Timeout.Infinite);
            ReleaseGlobal();
        }
        else
            Schedule();
    }

    private void ReleaseGlobal()
    {
        foreach (var binding in registered.Values)
            binding.Lease.Dispose();
        registered.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        refresh.Dispose();
        history.Mutated -= Schedule;
        stopping.Cancel();
        ReleaseGlobal();
        local = [];
        if (pendingAction is { } pending)
            await pending;
        stopping.Dispose();
    }
}
