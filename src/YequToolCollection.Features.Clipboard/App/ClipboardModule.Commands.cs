using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Windows.Controls;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard;

public sealed partial class ClipboardModule
{
    internal TierStorage? ActiveHistoryProfile => storage;
    internal Win32ClipboardPort? HistoryClipboard => services?.Clipboard;
    internal PasteTarget? HistoryPasteTarget => popupTarget;
    internal IPasteDispatcher? HistoryPasteDispatcher => services?.PasteDispatcher;

    internal async Task RecordOpenedClipAsync(long id, CancellationToken token)
    {
        if (id > 0 && storage is { } profile)
            await profile.History.RecordUseAsync(id, moveToTop: false, token);
        else if (id < 0 && services is { } native)
            await native.SessionHistory.CompletePasteAsync(id, moveToTop: false, deleteAfterPaste: false, token);
    }

    private void CaptureChanged(CapturePipelineChange change)
    {
        if (change.Error is { } error)
        {
            Trace.TraceError("Capture or retention failed ({0}, row {1}): {2}", change.Kind, change.Id, error.GetType().Name);
            return;
        }
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (exitRequested || stopping)
                return;
            if (change.Kind == CaptureChangeKind.Saved && settings.Enabled(SettingsViewModel.SequentialMode) && !clearing)
                services?.PasteQueue.Enqueue(change.Id);
            history?.NotifyHistoryChanged();
        });
    }

    private void PasteChanged(PasteQueueChange change) => _ = Dispatcher.InvokeAsync(() =>
    {
        if (change.Kind == PasteQueueChangeKind.QueueChanged)
            history?.UpdateQueue();
        else
            history?.NotifyHistoryChanged();
    });

    private Task InvokeHistoryAsync(bool toggle = false, bool search = false)
    {
        if (exitRequested || stopping || services is null)
            return Task.CompletedTask;
        if (history is { IsVisible: true } && toggle)
        {
            history.Dismiss();
            return Task.CompletedTask;
        }
        return ShowHistoryAsync(search);
    }

    private async Task ShowHistoryAsync(bool focusSearch)
    {
        if (services is not { } native || exitRequested || stopping)
            return;
        try
        {
            if (history is not { IsVisible: true })
                popupTarget = native.Foreground.Freeze();
            EnsureHistoryWindow();
            if (history is not { } window)
                return;
            if (!window.IsVisible)
                placement?.Arrange(window, SettingsViewModel.InitialPlacement(settings));
            await window.PresentAsync(focusSearch);
        }
        catch (Exception error)
        {
            Trace.TraceError("Show history failed: {0} ({1})", error.GetType().Name, error.TargetSite?.Name);
            Feedback("HistoryError");
        }
    }

    private void SaveWindowPosition()
    {
        hiddenAt = Environment.TickCount64;
        if (history is not null && SettingsViewModel.InitialPlacement(settings) == "remembered" &&
            placement?.Remember(history) is { } position)
            WriteLocal("window-position.txt", position);
        foreach (long id in sensitiveStickers.ToArray())
        {
            if (stickers.TryGetValue(id, out var sticker))
                sticker.Close();
        }
        popupTarget = null;
        keyboardHistorySelection = false;
    }

    private void ShowSticker(ClipboardEntry entry, PreviewMedia media)
    {
        if (stickers.TryGetValue(entry.Id, out var existing))
        {
            existing.Activate();
            return;
        }
        var sticker = new StickerWindow(entry, media, services!.Clipboard);
        bool sensitive = TagPolicy.IsSensitive(entry.Tags);
        if (sensitive)
            sensitiveStickers.Add(entry.Id);
        stickers[entry.Id] = sticker;
        var guard = sensitive ? history?.HoldOpen() : null;
        sticker.Closed += (_, _) =>
        {
            guard?.Dispose();
            stickers.Remove(entry.Id);
            sensitiveStickers.Remove(entry.Id);
        };
        sticker.Show();
    }

    private void HotkeyPressed(string command)
    {
        if (stopping || exitRequested)
            return;
        switch (command)
        {
            case SettingsViewModel.Open: _ = InvokeHistoryAsync(toggle: true); break;
            case SettingsViewModel.Search: _ = InvokeHistoryAsync(search: true); break;
            case SettingsViewModel.Plain:
                if (history is { IsVisible: true, IsActive: true } && historyModel is { } model &&
                    (keyboardHistorySelection || !string.IsNullOrWhiteSpace(model.SearchText)))
                {
                    if (!model.IsLoading && model.Selected is { } item)
                        _ = BeginPasteAsync(item.Id, plain: true, copyOnly: false);
                }
                else
                    _ = BeginPasteAsync(null, plain: true, copyOnly: false);
                break;
            case SettingsViewModel.Sequential when settings.Enabled(SettingsViewModel.SequentialMode):
                _ = BeginPasteAsync(null, plain: false, copyOnly: false);
                break;
            default:
                if (command.StartsWith(SettingsEffects.QuickPastePrefix, StringComparison.Ordinal) &&
                    command.AsSpan(SettingsEffects.QuickPastePrefix.Length) is [>= '1' and <= '9' and var digit])
                    _ = BeginPasteAsync(null, plain: false, copyOnly: false, pinIndex: digit - '1');
                break;
        }
    }

    private Task BeginPasteAsync(long? id, bool plain, bool copyOnly) => BeginPasteAsync(id, plain, copyOnly, pinIndex: null);

    private Task BeginPasteAsync(long? id, bool plain, bool copyOnly, int? pinIndex)
    {
        if (exitRequested || stopping || clearing || pasteTask is { IsCompleted: false })
            return Task.CompletedTask;
        return pasteTask = PasteAsync(id, plain, copyOnly, pinIndex);
    }

    private async Task PasteAsync(long? id, bool plain, bool copyOnly, int? pinIndex)
    {
        var native = services;
        var source = workspace;
        if (native is null || source is null)
            return;

        var window = history;
        var target = window is { IsVisible: true } ? popupTarget : native.Foreground.Freeze();
        using var guard = window?.HoldOpen();
        var token = profileWork?.Token ?? CancellationToken.None;
        var request = new PasteRequest(target, plain, copyOnly, Transient: settings.Enabled(SettingsViewModel.TransientPaste), HidePopup: ct =>
            Dispatcher.InvokeAsync(() => window?.Dismiss(), DispatcherPriority.Send, ct).Task);
        try
        {
            if (pinIndex is { } index)
            {
                var page = await source.BrowseAsync(new(PageSize: index + 1), token);
                if (page.Entries.ElementAtOrDefault(index) is not { IsPinned: true } pin)
                    return;
                id = pin.Id;
            }

            if (id is null && plain)
            {
                id = (await source.LatestAsync(token))?.Id;
                if (id is null)
                {
                    Feedback("EmptyHistory");
                    return;
                }
            }

            PasteOutcome result;
            if (id is { } requested)
            {
                if (requested < 0 && await source.GetAsync(requested, token) is null)
                {
                    Feedback("Unavailable");
                    return;
                }
                result = await native.PasteQueue.PasteAsync(requested, request, token);
            }
            else
            {
                while (native.PasteQueue.Items.FirstOrDefault() is var next && next != 0 &&
                    await source.GetAsync(next, token) is null)
                    native.PasteQueue.Pop();
                result = await native.PasteQueue.PasteNextAsync(request, token);
            }

            if (result != PasteOutcome.Pasted)
                Feedback(result switch
                {
                    PasteOutcome.InputRejected => "PasteRejected", PasteOutcome.Copied => "Copied",
                    PasteOutcome.Empty => "EmptyQueue", _ => "Unavailable"
                });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Trace.TraceError("Paste failed (row {0}): {1}", id, error.GetType().Name);
            Feedback("ActionError");
        }
    }

    private void Feedback(string key)
    {
        if (history is { IsVisible: true } window)
            window.SetStatus(key);
        else
        {
            history?.SetStatus(key, retainOnReopen: true);
            if (history is null)
                pendingStatus = key;
        }
    }

    private Task OpenSettingsAsync()
    {
        context!.Settings.Open(Id);
        return Task.CompletedTask;
    }

    private void RefreshSettingsPage()
    {
        if (settingsHost?.TryGetTarget(out var host) != true || host is null)
            return;
        if (services is not { } native || storage is not { } profile || effects is not { } runtime ||
            profileWork is not { } work || stopping || exitRequested)
        {
            var message = new TextBlock { Margin = new Thickness(16), TextWrapping = TextWrapping.Wrap };
            message.SetResourceReference(TextBlock.TextProperty, "Unavailable");
            host.Content = message;
            return;
        }

        var token = work.Token;
        var viewModel = new SettingsViewModel(profile.Settings, settings, false, runtime.StageAsync);
        var actions = new SettingsActions(profile, ClearAsync, ChangeDirectoryAsync,
            () => SyncWebDavAsync(forceSnapshot: true, token), ReadMqttStatus, ReadWebDavStatus,
            () => ChangeGoogleSessionAsync(signIn: true, token), () => ChangeGoogleSessionAsync(signIn: false, token),
            () => SyncGoogleDriveAsync(token), GoogleEmail, ReadGoogleDriveStatus,
            () => lanServer, native.Sound.Play, token,
            text => CopyPrivateAsync(text, token), () => history?.NotifyHistoryChanged());
        host.Content = new ClipboardSettingsPage(viewModel, profile.DatabasePath, () => ClearAsync(new()), ReloadAsync,
            presentation, runtime.SetHotkeyRecording, actions);

        async Task<int> ClearAsync(HistoryClearFilter filter)
        {
            if (stopping || exitRequested)
                return 0;
            clearing = true;
            native.Capture.IsPaused = true;
            try
            {
                if (pasteTask is { } pasting)
                    await pasting;
                int removed = await profile.History.ClearFilteredAsync(filter, token);
                removed += await native.SessionHistory.ClearFilteredAsync(filter, token);
                if (filter == new HistoryClearFilter())
                    native.PasteQueue.Reset();
                history?.NotifyHistoryChanged();
                return removed;
            }
            finally
            {
                clearing = false;
                if (!stopping && !exitRequested)
                    native.Capture.IsPaused = settings.Enabled(SettingsViewModel.Paused);
            }
        }

        async Task ReloadAsync()
        {
            var previous = settings;
            settings = await profile.Settings.LoadAsync(token);
            ApplySettings();
            history?.NotifyHistoryChanged();
            if (settings.Values.Keys.Concat(previous.Values.Keys).Distinct().Any(key =>
                    (key.StartsWith("mqtt_", StringComparison.Ordinal) && key != "mqtt_last_retained_sha256" ||
                        key == SettingsViewModel.E2eKey) &&
                    previous.Get(key) != settings.Get(key)))
            {
                await StopMqttAsync();
                RestartMqtt(profile);
            }
            if (settings.Values.Keys.Concat(previous.Values.Keys).Distinct().Any(key =>
                    (key is "cloud_sync_enabled" or "cloud_sync_auto" or "cloud_sync_interval_sec" or SettingsViewModel.E2eKey ||
                        key.StartsWith("cloud_sync_webdav_", StringComparison.Ordinal)) && previous.Get(key) != settings.Get(key)))
                webDavSchedule?.TrySetResult();
            if (new[] { GoogleDriveSync.EnabledKey, GoogleOAuthClient.ClientIdKey, GoogleOAuthClient.ClientSecretKey,
                    "cloud_sync_interval_sec", "cloud_sync_content_prefs", SettingsViewModel.E2eKey }
                .Any(key => previous.Get(key) != settings.Get(key)))
                googleDriveSchedule?.TrySetResult();
        }

        async Task ChangeDirectoryAsync(string destination, string? backup)
        {
            string target = Path.GetFullPath(destination);
            var discovery = await Task.Run(() => locator.Discover(), token);
            if (IsTierDirectory(target, discovery) || IsWithin(target, profile.DirectoryPath) ||
                IsWithin(profile.DirectoryPath, target) || IsWithin(target, stateDirectory) ||
                IsWithin(stateDirectory, target))
                throw new SettingsApplyException("InvalidProfileDirectory");

            native.Capture.IsPaused = true;
            try
            {
                if (pasteTask is { } pasting)
                    await pasting;
                if (backup is null)
                    await profile.BackupAsync(target, token);
                else
                    await ProfileSnapshot.RestoreAsync(backup, target, token);
            }
            finally { native.Capture.IsPaused = stopping || settings.Enabled(SettingsViewModel.Paused); }
            token.ThrowIfCancellationRequested();
            _ = Dispatcher.InvokeAsync(() => _ = SwitchProfileAsync(target), DispatcherPriority.Background);
        }
    }

    private async Task CopyPrivateAsync(string text, CancellationToken token)
    {
        var clipboard = services?.Clipboard ?? throw new SettingsApplyException("Unavailable");
        await clipboard.WritePrivateTextAsync(text, token);
    }

    private async Task SwitchProfileAsync(string destination)
    {
        await lifecycle.WaitAsync();
        try
        {
            if (exitRequested || services is null)
                return;
            string previous = storage!.DirectoryPath;
            try
            {
                await StopProfileAsync();
                SaveProfileSelection(destination);
                if (!exitRequested)
                    await OpenProfileAsync(CancellationToken.None);
            }
            catch (Exception error)
            {
                Trace.TraceError("Clipboard profile switch failed: {0}", error.GetType().Name);
                SaveProfileSelection(previous);
                if (!exitRequested)
                {
                    await OpenProfileAsync(CancellationToken.None);
                    Feedback("StartupError");
                }
            }
        }
        catch (Exception error)
        {
            Trace.TraceError("Clipboard profile recovery failed: {0}", error.GetType().Name);
            Feedback("StartupError");
        }
        finally { lifecycle.Release(); }
    }

    private void SaveProfileSelection(string directory)
    {
        string selection = Path.Combine(stateDirectory, "profile-path.txt");
        string pending = selection + "." + Guid.NewGuid().ToString("N") + ".tmp";
        Directory.CreateDirectory(stateDirectory);
        try
        {
            File.WriteAllText(pending, directory);
            File.Move(pending, selection, overwrite: true);
        }
        finally { File.Delete(pending); }
    }

    private Task ToggleCapture()
    {
        if (storage is { } profile && services is { } native && !clearing && !stopping &&
            !exitRequested && pauseTask is not { IsCompleted: false } && SettingsPage is not { IsOperating: true })
            return pauseTask = ToggleCaptureAsync(profile, native);
        return pauseTask ?? Task.CompletedTask;
    }

    private async Task ToggleCaptureAsync(TierStorage profile, Win32ClipboardServices native)
    {
        bool next = !native.Capture.IsPaused;
        try
        {
            native.Capture.IsPaused = next;
            await profile.Settings.SaveAsync(new Dictionary<string, string> { [SettingsViewModel.Paused] = next ? "true" : "false" });
            settings = await profile.Settings.LoadAsync();
            if (!stopping && !exitRequested)
            {
                ApplySettings();
                SettingsPage?.SyncCapturePaused(next);
            }
        }
        catch (Exception error)
        {
            if (!stopping && !exitRequested)
                native.Capture.IsPaused = settings.Enabled(SettingsViewModel.Paused);
            Trace.TraceError("Capture pause failed: {0}", error.GetType().Name);
            Feedback("SettingsError");
        }
    }

    private void ApplySettings()
    {
        if (services is { } native && !exitRequested && !stopping)
            native.Capture.IsPaused = settings.Enabled(SettingsViewModel.Paused);
        history?.ApplySettings(settings);
    }
}
