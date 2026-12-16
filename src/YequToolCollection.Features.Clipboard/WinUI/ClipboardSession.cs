using System.Diagnostics;
using Microsoft.UI.Xaml;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed class ClipboardSession : IAsyncDisposable
{
    private readonly TierStorage profile;
    private readonly Win32ClipboardServices native;
    private readonly HistoryWorkspace history;
    private readonly SettingsEffects effects;
    private readonly ClipboardTransfers transfers;
    private readonly Presentation presentation;
    private readonly Action settingsRoute;
    private readonly SynchronizationContext ui;
    private readonly HistoryPlacement placement;
    private readonly Func<string, bool> isProtectedDirectory;
    private readonly string stateDirectory;
    private readonly CancellationTokenSource lifetime = new();
    private AppSettings settings;
    private HistoryWindow? window;
    private PasteTarget? target;
    private Task? pasting;
    private Task? transferAction;
    private Task? settingsAction;
    private bool disposed;

    private ClipboardSession(TierStorage profile, AppSettings settings, Presentation presentation, Action settingsRoute,
        Func<(nint Handle, uint ProcessId)?> freeze, Func<nint, uint, bool> validate,
        Func<uint, uint, Action, IDisposable> hotkey, Func<IDisposable> record, Func<string, bool> isProtectedDirectory,
        string stateDirectory)
    {
        this.profile = profile;
        this.settings = settings;
        this.presentation = presentation;
        this.settingsRoute = settingsRoute;
        this.isProtectedDirectory = isProtectedDirectory;
        this.stateDirectory = stateDirectory;
        placement = new(stateDirectory);
        ui = SynchronizationContext.Current ?? throw new InvalidOperationException("A clipboard session requires a UI dispatcher.");
        var foreground = new HostPasteTargets(
            () => freeze() is { } hit ? new(hit.Handle, hit.ProcessId) : null,
            entry => validate(entry.Handle, entry.ProcessId));
        native = new(profile, foreground, new HostHotkeys(hotkey, record),
            subscribe: _ => { }, unsubscribe: _ => { }, ui, settings);
        history = new(profile.History, native.SessionHistory);
        transfers = new ClipboardTransfers(profile, native.Clipboard, isProtectedDirectory,
            () => ui.Post(_ => { if (!disposed && window != null) _ = RunAsync(window.RefreshAsync); }, null),
            key => ui.Post(_ => { if (!disposed) window?.SetStatus(key); }, null));
        effects = new SettingsEffects(native.Hotkeys, InvokeHotkey, transfers.StageLanAsync,
            native.ItemShortcuts.SetSuspended);
        native.Capture.Changed += CaptureChanged;
        native.PasteQueue.Changed += PasteChanged;
    }

    public static async Task<ClipboardSession> OpenAsync(string hostProfile, Presentation presentation, Action settingsRoute,
        Func<(nint Handle, uint ProcessId)?> freeze, Func<nint, uint, bool> validate,
        Func<uint, uint, Action, IDisposable> hotkey, Func<IDisposable> record, CancellationToken token,
        bool migrateLegacyProfiles = true, string? profileOverride = null)
    {
        string state = Path.Combine(hostProfile, "clipboard");
        string selection = Path.Combine(state, "profile-path.txt");
        string? selected = profileOverride ?? (File.Exists(selection) ? (await File.ReadAllTextAsync(selection, token)).Trim() : null);
        string directory = selected is not null && Path.IsPathFullyQualified(selected) ? Path.GetFullPath(selected) : state;
        var locator = new TierProfileLocator();
        var discovery = migrateLegacyProfiles ? await Task.Run(() => locator.Discover(), token) : null;
        if (discovery != null && ClipboardTransfers.IsTierDirectory(directory, discovery))
            throw new SettingsApplyException("TierConflict");
        bool isDefault = string.Equals(Path.TrimEndingDirectorySeparator(directory), state, StringComparison.OrdinalIgnoreCase);
        var profile = isDefault && discovery != null
            ? await ProfileMigration.OpenAsync(state, locator.MigrationSources(discovery), token)
            : await TierStorage.OpenProfileAsync(directory, isDefault, false, null, null, token);
        ClipboardSession? session = null;
        try
        {
            var settings = await ClipboardTransfers.LoadIndependentSettingsAsync(profile, token);
            session = new(profile, settings, presentation, settingsRoute, freeze, validate, hotkey, record,
                candidate => ClipboardTransfers.IsTierDirectory(candidate, locator.Discover()), state);
            var conflicts = session.effects.Initialize(settings);
            if (conflicts.Count != 0) Trace.TraceWarning("Clipboard hotkeys unavailable: {0}", string.Join(", ", conflicts));
            await session.transfers.StartAsync(settings);
            token.ThrowIfCancellationRequested();
            return session;
        }
        catch
        {
            if (session != null) await session.DisposeAsync();
            else await profile.DisposeAsync();
            throw;
        }
    }

    public void NotifyClipboardChanged(uint sequence) => native.Capture.Enqueue(new(sequence));

    public bool CapturePaused => native.Capture.IsPaused;

    public bool HistoryVisible => window is { IsVisible: true };

    public Task ActivateAsync(string command) => command switch
    {
        "open" or "show" => ShowHistoryAsync(search: true),
        "toggle" => ShowHistoryAsync(toggle: true),
        "search" => ShowHistoryAsync(search: true),
        _ => Task.CompletedTask
    };

    public async Task VerifyAuxiliaryWindowsAsync()
    {
        var pane = window is { IsVisible: true } historyWindow ? historyWindow :
            throw new InvalidOperationException("Open Clipboard history before verifying its auxiliary windows.");
        long id = await profile.History.SaveAsync(new ClipboardEntry
        {
            Content = "WinUI clipboard smoke fixture", ContentType = ClipboardContentType.Text,
            SourceApp = "Manual", Tags = ["WinUI smoke"], Note = "Clipboard row note"
        }, deduplicate: false, lifetime.Token);
        long imageId = await profile.History.SaveAsync(new ClipboardEntry
        {
            ContentType = ClipboardContentType.Image, SourceApp = "Manual", Tags = ["Image tag"], Note = "Thumbnail note",
            Content = "data:image/png;base64,iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR0sAAAAASUVORK5CYII="
        }, deduplicate: false, lifetime.Token);
        try { await pane.VerifyAuxiliaryWindowsAsync(id, imageId); }
        finally
        {
            await history.DeleteAsync(imageId);
            if (await history.GetAsync(id) is not null) await history.DeleteAsync(id);
        }
    }

    public async Task VerifyHistoryPlacementAsync(CancellationToken token)
    {
        foreach (string mode in new[] { "left", "right", "cursor", "remembered" })
        {
            window?.HidePanel();
            await profile.Settings.SaveAsync(new Dictionary<string, string> { [SettingsViewModel.Placement] = mode }, token);
            await ReloadSettingsAsync(token);
            await ShowHistoryAsync();
            var popup = window!.AppWindow;
            if (mode is "left" or "right")
            {
                var dock = HistoryPlacement.CalculateBounds(mode, popup.Position, false);
                if (dock is not { } expected || popup.Position.X != expected.X || popup.Position.Y != expected.Y)
                    throw new InvalidOperationException($"Clipboard history did not dock to the {mode} edge.");
            }
            if (mode == "remembered")
            {
                var point = popup.Position;
                var shifted = new global::Windows.Graphics.PointInt32(point.X + 24, point.Y + 24);
                if (HistoryPlacement.CalculateBounds(mode, shifted, true, new(740, 500)) is not { } expected)
                    throw new InvalidOperationException("Could not calculate the remembered fixture position.");
                popup.MoveAndResize(expected);
                window.HidePanel();
                popup.Move(new(expected.X - 40, expected.Y - 40));
                await ShowHistoryAsync();
                if (popup.Position.X != expected.X || popup.Position.Y != expected.Y ||
                    popup.Size.Width != expected.Width || popup.Size.Height != expected.Height)
                    throw new InvalidOperationException("Clipboard history did not restore its saved position and size.");
            }
        }
        window?.HidePanel();
    }

    public Task ToggleCaptureAsync(CancellationToken token) => UpdateSettingsAsync(async cancellation =>
    {
        bool pause = !native.Capture.IsPaused;
        await profile.Settings.SaveAsync(new Dictionary<string, string>
        {
            [SettingsViewModel.Paused] = pause ? "true" : "false"
        }, cancellation);
        await ReloadSettingsAsync(cancellation);
    }, token);

    public async Task ShowHistoryAsync(bool search = false, bool toggle = false, bool winV = false)
    {
        if (disposed) return;
        bool visible = HistoryVisible;
        // A pinned panel may still be visible when Win+V is pressed in a different editor.
        if (!visible || winV) target = native.Foreground.Freeze();
        if (visible && toggle && (!winV || target is null))
        {
            window!.HidePanel();
            target = null;
            return;
        }
        if (window is null)
        {
            window = new HistoryWindow(history, presentation, (id, plain, copy) => BeginPasteAsync(id, plain, copy),
                BeginPasteLinkAsync,
                entry => profile.History.SaveAsync(entry with { SourceApp = "Manual" }, deduplicate: false, lifetime.Token),
                settingsRoute, () => settings, profile, SendPickerPayloadAsync, placement, SaveOptionAsync, native.PasteQueue,
                text => native.Clipboard.WritePrivateTextAsync(text, lifetime.Token), RunLocalShortcut);
            window.Closed += (_, _) => window = null;
        }
        await window.ShowPanelAsync(search, winV);
    }

    private async Task SendPickerPayloadAsync(ClipboardSnapshot payload)
    {
        if (disposed || window is not { IsVisible: true }) return;
        var token = lifetime.Token;
        var destination = target;
        ITransientClipboardWrite? transient = null;
        if (destination is not null && (!payload.Image.IsEmpty || settings.Enabled(SettingsViewModel.TransientPaste)))
        {
            try { transient = await native.Clipboard.WriteTransientAsync(payload, token); }
            catch (IOException error) { Trace.TraceWarning(error.Message); }
        }
        try
        {
            uint sequence = transient?.Sequence ?? await native.Clipboard.WriteAsync(payload, token);
            if (destination is null) { window?.SetStatus("Copied"); return; }
            if (!settings.Enabled("app.window_pinned")) await HideOnUiAsync(token);
            if (!await native.PasteDispatcher.PasteAsync(destination, settings.ConfiguredPasteMethod, sequence,
                    payload.Text.Length > 0 ? payload.Text : null, token))
                window?.SetStatus("PasteRejected");
        }
        finally
        {
            if (transient != null)
            {
                await Task.Delay(250);
                await transient.RestoreIfCurrentAsync();
            }
        }
    }

    public ClipboardSettingsPage CreateSettingsPage(nint owner, Func<string, string?, Task> changeProfile) =>
        new(new SettingsViewModel(profile.Settings, settings, false, effects.StageAsync), presentation,
            transfers, RunTransferAsync, (text, token) => native.Clipboard.WritePrivateTextAsync(text, token),
            effects.SetHotkeyRecording, owner, profile, () => window?.RefreshAsync() ?? Task.CompletedTask, isProtectedDirectory,
            changeProfile, history.ClearAsync, native.Sound);

    public string ProfileDirectory => profile.DirectoryPath;

    public string ValidateProfileDestination(string directory)
    {
        string target = ProfileSnapshot.Normalize(directory);
        if (isProtectedDirectory(target)) throw new SettingsApplyException("InvalidProfileDirectory");
        try
        {
            ProfileSnapshot.EnsureSeparate(stateDirectory, target);
            ProfileSnapshot.EnsureSeparate(ProfileDirectory, target);
            ProfileSnapshot.EnsureRealPath(target);
        }
        catch (IOException) { throw new SettingsApplyException("InvalidProfileDirectory"); }
        return target;
    }

    public static async Task CopyProfileAsync(string source, string target, string? backup, CancellationToken token)
    {
        if (backup is not null)
        {
            await ProfileSnapshot.RestoreAsync(backup, target, token);
            return;
        }
        await using var storage = await TierStorage.OpenProfileAsync(source, false, false, null, null, token);
        await storage.BackupAsync(target, token);
    }

    public void CommitProfileSelection()
    {
        string selection = Path.Combine(stateDirectory, "profile-path.txt");
        string pending = selection + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(stateDirectory);
        try
        {
            File.WriteAllText(pending, ProfileDirectory);
            File.Move(pending, selection, overwrite: true);
        }
        finally
        {
            try { File.Delete(pending); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    private Task RunTransferAsync(Func<CancellationToken, Task> operation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (transferAction is { IsCompleted: false }) throw new InvalidOperationException(presentation.Text("SyncRunning"));
        return transferAction = operation(lifetime.Token);
    }

    public Task ApplySettingsAsync(ClipboardSettingsPage page, CancellationToken token) => UpdateSettingsAsync(async cancellation =>
    {
        await page.ApplyAsync(cancellation);
        await ReloadSettingsAsync(cancellation);
    }, token);

    private async Task UpdateSettingsAsync(Func<CancellationToken, Task> update, CancellationToken token)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (settingsAction is { IsCompleted: false })
            throw new InvalidOperationException(presentation.Text("SettingsError"));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        await (settingsAction = update(cancellation.Token));
    }

    private Task SaveOptionAsync(string key, string value) => UpdateSettingsAsync(async token =>
    {
        await profile.Settings.SaveAsync(new Dictionary<string, string> { [key] = value }, token);
        settings = await profile.Settings.LoadAsync(token);
    }, lifetime.Token);

    private async Task ReloadSettingsAsync(CancellationToken token)
    {
        settings = await profile.Settings.LoadAsync(token);
        await transfers.ReloadAsync(settings);
        native.Capture.IsPaused = settings.Enabled(SettingsViewModel.Paused);
        if (window != null) await window.SettingsChangedAsync();
    }

    private void InvokeHotkey(string action)
    {
        _ = RunAsync(() => action switch
        {
            SettingsViewModel.Open => ShowHistoryAsync(toggle: true, winV: settings.Enabled(SettingsViewModel.WinV) ||
                string.Equals(settings.Get(SettingsViewModel.Open), "Win+V", StringComparison.OrdinalIgnoreCase)),
            SettingsViewModel.Search => ActivateAsync("search"),
            SettingsViewModel.Plain => BeginPasteAsync(null, true, false),
            SettingsViewModel.Sequential => BeginPasteAsync(null, false, false),
            _ when action.StartsWith(SettingsEffects.QuickPastePrefix, StringComparison.Ordinal) &&
                action.AsSpan(SettingsEffects.QuickPastePrefix.Length) is [>= '1' and <= '9' and var digit] =>
                BeginPasteAsync(null, false, false, digit - '1'),
            _ => Task.CompletedTask
        });
    }

    private Task? RunLocalShortcut(uint modifiers, uint key, long? selectedId, string? group)
    {
        if (native.ItemShortcuts.MatchLocal(modifiers, key) is not { } binding) return null;
        if (binding.Action == ItemShortcutAction.Paste) return BeginPasteAsync(binding.ItemId, false, false);
        return MoveAsync();
        async Task MoveAsync()
        {
            if (await native.ItemShortcuts.ExecuteAsync(binding, new(target), selectedId, group, lifetime.Token) && window != null)
                await window.RefreshAsync();
        }
    }

    private Task BeginPasteLinkAsync(ClipboardEntry entry, string linkText)
    {
        if (disposed || string.IsNullOrEmpty(linkText) || pasting is { IsCompleted: false })
            return Task.CompletedTask;
        return pasting = PasteLinkCoreAsync(entry, linkText);
    }

    private async Task PasteLinkCoreAsync(ClipboardEntry entry, string linkText)
    {
        var token = lifetime.Token;
        var destination = window is { IsVisible: true } ? target : native.Foreground.Freeze();
        var payload = new ClipboardSnapshot(0, linkText);
        if (destination is null)
        {
            await native.Clipboard.WriteAsync(payload, token);
            window?.SetStatus("Copied");
            if (entry.Id > 0)
            {
                await profile.History.RecordUseAsync(entry.Id, settings.Enabled("app.move_to_top_after_paste"), token);
                if (window is { IsVisible: true }) ui.Post(_ => { if (!disposed && window is { IsVisible: true }) _ = RunAsync(window.RefreshAsync); }, null);
            }
            return;
        }

        bool hide = window?.WinVPaste == true || !settings.Enabled("app.window_pinned");
        if (hide) await HideOnUiAsync(token);
        for (int attempt = 0; attempt < 75 && GetAsyncKeyState(0x11) < 0; attempt++)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(20, token);
        }

        ITransientClipboardWrite? transient = null;
        try { transient = await native.Clipboard.WriteTransientAsync(payload, token); }
        catch (IOException error) { Trace.TraceWarning(error.Message); }

        try
        {
            uint sequence = transient?.Sequence ?? await native.Clipboard.WriteAsync(payload, token);
            bool pasted = await native.PasteDispatcher.PasteAsync(destination, settings.ConfiguredPasteMethod, sequence, linkText, token);
            if (!pasted)
            {
                window?.SetStatus("PasteRejected");
            }
            else if (entry.Id > 0)
            {
                await profile.History.RecordUseAsync(entry.Id, settings.Enabled("app.move_to_top_after_paste"), token);
                if (window is { IsVisible: true })
                    ui.Post(_ => { if (!disposed && window is { IsVisible: true }) _ = RunAsync(window.RefreshAsync); }, null);
            }
        }
        finally
        {
            if (transient != null)
            {
                await Task.Delay(250);
                await transient.RestoreIfCurrentAsync();
            }
        }
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    private Task BeginPasteAsync(long? clip, bool plain, bool copy, int? pin = null)
    {
        if (disposed || pasting is { IsCompleted: false }) return Task.CompletedTask;
        return pasting = PasteAsync(clip, plain, copy, pin);
    }

    private async Task PasteAsync(long? clip, bool plain, bool copy, int? pin)
    {
        var token = lifetime.Token;
        var destination = window is { IsVisible: true } ? target : native.Foreground.Freeze();
        bool hide = window?.WinVPaste == true || !settings.Enabled("app.window_pinned");
        if (pin is { } index)
        {
            var page = await history.BrowseAsync(new(PageSize: index + 1), token);
            if (page.Entries.ElementAtOrDefault(index) is not { IsPinned: true } entry) return;
            clip = entry.Id;
        }
        if (clip is null && plain) clip = (await history.LatestAsync(token))?.Id;
        if (clip is null && plain) { window?.SetStatus("EmptyHistory"); return; }
        var request = new PasteRequest(destination, plain, copy, Transient: settings.Enabled(SettingsViewModel.TransientPaste),
            HidePopup: hide ? HideOnUiAsync : null);
        var result = clip is { } id ? await native.PasteQueue.PasteAsync(id, request, token) :
            await native.PasteQueue.PasteNextAsync(request, token);
        if (result != PasteOutcome.Pasted)
            window?.SetStatus(result switch
            {
                PasteOutcome.InputRejected => "PasteRejected", PasteOutcome.Copied => "Copied",
                PasteOutcome.Empty => "EmptyQueue", _ => "Unavailable"
            });
    }

    private Task HideOnUiAsync(CancellationToken token)
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(_ =>
        {
            if (token.IsCancellationRequested) completion.TrySetCanceled(token);
            else
            {
                try { window?.HidePanel(); completion.TrySetResult(); }
                catch (Exception error) { completion.TrySetException(error); }
            }
        }, null);
        return completion.Task;
    }

    private void CaptureChanged(CapturePipelineChange change) => ui.Post(_ =>
    {
        if (disposed) return;
        if (change.Error is { } error) { Trace.TraceError(error.ToString()); return; }
        if (change.Kind == CaptureChangeKind.Saved)
        {
            if (settings.Enabled(SettingsViewModel.SequentialMode))
                native.PasteQueue.Enqueue(change.Id);
            MemoryTrim.Schedule(TimeSpan.FromSeconds(10));
        }
        if (window != null) _ = RunAsync(window.RefreshAsync);
    }, null);

    private void PasteChanged(PasteQueueChange change) => ui.Post(_ =>
    {
        if (disposed || window == null) return;
        if (change.Kind == PasteQueueChangeKind.QueueChanged) window.QueueChanged();
        else _ = RunAsync(window.RefreshAsync);
    }, null);

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { Trace.TraceError(error.ToString()); window?.SetStatus("ActionError"); }
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        native.Capture.Changed -= CaptureChanged;
        native.PasteQueue.Changed -= PasteChanged;
        native.Disconnect();
        try
        {
            window?.HidePanel();
            window?.Close();
            if (settingsAction is { } applying)
                try { await applying; }
                catch (Exception error) { Trace.TraceWarning("Clipboard settings ended: {0}", error.GetType().Name); }
            effects.Dispose();
            if (pasting is { } pending)
                try { await pending; }
                catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
            if (transferAction is { } action)
                try { await action; }
                catch (Exception error) { Trace.TraceWarning("Clipboard transfer ended: {0}", error.GetType().Name); }
        }
        finally
        {
            try { await transfers.DisposeAsync(); }
            finally
            {
                try { await native.DisposeAsync(); }
                finally { await profile.DisposeAsync(); lifetime.Dispose(); }
            }
        }
    }
}
