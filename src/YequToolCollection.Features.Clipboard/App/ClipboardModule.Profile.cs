using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows.Input;
using System.Windows;
using YequToolCollection.Features.Clipboard.App;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard;

public sealed partial class ClipboardModule
{
    private async Task OpenProfileAsync(CancellationToken token)
    {
        try
        {
            string? selection = ReadLocal("profile-path.txt");
            string directory = selection is not null && Path.IsPathFullyQualified(selection) ? selection : stateDirectory;
            var discovery = await Task.Run(() => locator.Discover(), token);
            if (IsTierDirectory(directory, discovery))
                throw new SettingsApplyException("TierConflict");

            storage = SameProfile(directory, stateDirectory)
                ? await ProfileMigration.OpenAsync(directory, locator.MigrationSources(discovery), token)
                : await TierStorage.OpenProfileAsync(directory, false, false, null, null, token);
            settings = await LoadIndependentSettingsAsync(storage, token);
            token.ThrowIfCancellationRequested();
            await StartServicesAsync();
            token.ThrowIfCancellationRequested();
            RefreshSettingsPage();
        }
        catch
        {
            await StopProfileAsync();
            throw;
        }
    }

    private static async Task<AppSettings> LoadIndependentSettingsAsync(TierStorage profile, CancellationToken token)
    {
        const string initialized = "clipboardplus.sync_identity_initialized";
        var loaded = await profile.Settings.LoadAsync(token);
        if (loaded.Enabled(initialized))
            return loaded;

        // A copied profile may still be in use by TieZ. Keep its connection
        // configuration while letting each application use its own sync identity.
        var changes = new Dictionary<string, string> { [initialized] = "true" };
        if (!string.IsNullOrWhiteSpace(loaded.Get("cloud_sync_device_id")))
        {
            changes["cloud_sync_device_id"] = "";
            changes["clipboardplus.webdav_context"] = "";
        }
        if (!string.IsNullOrWhiteSpace(loaded.Get("mqtt_client_id")))
            changes["mqtt_client_id"] = "";
        changes["clipboardplus.mqtt_client_id"] = "";
        await profile.Settings.SaveAsync(changes, token);
        return await profile.Settings.LoadAsync(token);
    }

    private async Task StartServicesAsync()
    {
        var profile = storage!;
        var native = services = new Win32ClipboardServices(profile, context!, Dispatcher, settings);
        effects = new SettingsEffects(native.Hotkeys, HotkeyPressed, StageLanAsync, native.ItemShortcuts.SetSuspended);
        var conflicts = effects.Initialize(settings);
        native.ItemShortcuts.RegistrationConflict += _ => Feedback("HotkeyConflict");
        native.ItemShortcuts.Executed += _ => history?.NotifyHistoryChanged();
        native.Capture.Changed += CaptureChanged;
        native.PasteQueue.Changed += PasteChanged;

        workspace = new HistoryWorkspace(profile.History, native.SessionHistory);
        placement = new PopupPlacement(ReadLocal("window-position.txt"));
        hiddenAt = Environment.TickCount64;
        if (conflicts.Count > 0)
            Feedback("HotkeyConflict");

        profileWork = new();
        retention = RunRetentionAsync(profile, profileWork.Token);
        StartWebDav(profile);
        var oauth = googleOAuth = new GoogleOAuthClient(profile.Settings);
        googleDrive = new(profile, oauth);
        googleDriveWorker = RunGoogleDriveAsync(oauth, profileWork.Token);
        RestartMqtt(profile);
        try { await ConfigureLanAsync(ReadLanConfiguration(settings)); }
        catch (Exception error)
        {
            Trace.TraceWarning("LAN startup failed: {0}", error.GetType().Name);
            Feedback("LanError");
        }
        idleTimer = new(TimeSpan.FromSeconds(30), DispatcherPriority.Background, IdleTick, Dispatcher);
        idleTimer.Start();
    }

    private async Task RunRetentionAsync(TierStorage profile, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        try
        {
            do
            {
                try
                {
                    int removed = await profile.History.EnforceLimitAsync(token).ConfigureAwait(false);
                    if (removed != 0)
                        CaptureChanged(new(CaptureChangeKind.CountRetention, Removed: removed));
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception error) { CaptureChanged(new(CaptureChangeKind.Failed, Error: error)); }
            } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private static bool SameProfile(string left, string right) =>
        string.Equals(Path.TrimEndingDirectorySeparator(left), Path.TrimEndingDirectorySeparator(right), StringComparison.OrdinalIgnoreCase);

    private async Task StopProfileAsync()
    {
        stopping = true;
        idleTimer?.Stop();
        idleTimer = null;
        var work = profileWork;
        var native = services;
        var profile = storage;
        var page = SettingsPage;
        work?.Cancel();
        if (native is not null)
        {
            native.Disconnect();
            native.Capture.Changed -= CaptureChanged;
            native.PasteQueue.Changed -= PasteChanged;
            native.ItemShortcuts.SetSuspended(true);
        }

        List<Exception> failures = [];
        try
        {
            if (page is not null)
                await CleanupAsync(page.FinishAsync());
            effects?.Dispose();
            if (pasteTask is { } pasting)
                await CleanupAsync(pasting);
            foreach (var sticker in stickers.Values.ToArray())
                sticker.Close();
            history?.ClosePermanently();
            history = null;
            historyModel = null;
            popupTarget = null;
            if (webDavWorker is { } syncing)
                await CleanupAsync(syncing);
            if (googleDriveWorker is { } driveWorker)
                await CleanupAsync(driveWorker);
            await CleanupAsync(StopMqttAsync());
            await CleanupAsync(ConfigureLanAsync(null));
            if (pauseTask is { } pausing)
                await CleanupAsync(pausing);
            if (retention is { } sweep)
                await CleanupAsync(sweep);
        }
        finally
        {
            webDav = null;
            webDavWorker = null;
            googleDriveWorker = null;
            googleDrive = null;
            googleOAuth = null;
            retention = null;
            profileWork = null;
            work?.Dispose();
            services = null;
            storage = null;
            workspace = null;
            effects = null;
            pendingStatus = null;
            if (native is not null)
                await CleanupAsync(native.DisposeAsync().AsTask());
            if (profile is not null)
                await CleanupAsync(profile.DisposeAsync().AsTask());
            stopping = false;
            RefreshSettingsPage();
        }

        if (failures.Count != 0)
            throw new AggregateException(failures);

        async Task CleanupAsync(Task task)
        {
            try { await task; }
            catch (OperationCanceledException) when (work?.IsCancellationRequested == true) { }
            catch (Exception error) { failures.Add(error); }
        }
    }

    private DispatcherTimer? idleTimer;
    private long hiddenAt;
    private WebDavSync? webDav;
    private Task? webDavWorker;
    private GoogleOAuthClient? googleOAuth;
    private GoogleDriveSync? googleDrive;
    private Task? googleDriveWorker;
    private TaskCompletionSource? googleDriveSchedule;
    private Task? mqttWorker;
    private CancellationTokenSource? mqttWork;
    private LanConfiguration? lanConfiguration;
    private LanTransferServer? lanServer;
    private HistoryViewModel? historyModel;
    private bool keyboardHistorySelection;
    private MqttCodeSync? mqttSync;
    private bool mqttFailed;
    private TaskCompletionSource? webDavSchedule;

    private void EnsureHistoryWindow()
    {
        if (history is not null || workspace is not { } data || services is not { } native)
            return;
        var media = new PreviewMedia(data.GetAsync);
        var model = historyModel = new HistoryViewModel(data.BrowseAsync, data.GetAsync);
        history = new HistoryWindow(model, data, media, native.PasteQueue, () => context!.Settings.Open(Id), BeginPasteAsync,
            entry => ShowSticker(entry, media), presentation, this);
        history.Hiding += SaveWindowPosition;
        history.AddHandler(Keyboard.PreviewKeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Handled && Keyboard.Modifiers == ModifierKeys.None &&
                args.Key is Key.Up or Key.Down && settings.Enabled("app.arrow_key_selection"))
                keyboardHistorySelection = true;
        }), handledEventsToo: true);
        history.ActivatedFrom += previous =>
        {
            // Activation can come from a dialog or a shell transition. Keep the original target until dismiss.
            if (native.Foreground.Freeze() is { } target &&
                target.RootWindow == Win32Windows.Root(previous))
                popupTarget = target;
        };
        history.PreviewKeyDown += async (sender, args) =>
        {
            if (sender is not HistoryWindow window || args.Handled || args.IsRepeat ||
                Keyboard.FocusedElement is TextBoxBase || pasteTask is { IsCompleted: false } || clearing)
                return;
            var key = args.Key == Key.System ? args.SystemKey : args.Key;
            string chord;
            if (Keyboard.Modifiers == ModifierKeys.None)
                chord = key is >= Key.D0 and <= Key.D9
                    ? ((char)('0' + (key - Key.D0))).ToString() : key.ToString();
            else if (!HotkeyRecorder.TryFormat(args.Key, args.SystemKey, Keyboard.Modifiers, out chord))
                return;
            var token = profileWork?.Token ?? CancellationToken.None;
            try
            {
                var request = new PasteRequest(popupTarget, Transient: settings.Enabled(SettingsViewModel.TransientPaste),
                    HidePopup: ct => Dispatcher.InvokeAsync(() => window.Dismiss(), DispatcherPriority.Send, ct).Task);
                var task = native.ItemShortcuts.TryLocalAsync(chord, request, model.Selected?.Id, model.TagFilter, token);
                if (!task.IsCompletedSuccessfully || task.Result)
                {
                    args.Handled = true;
                    pasteTask = task;
                    await task;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                Trace.TraceError("Local item shortcut failed: {0}", error.GetType().Name);
                Feedback("ActionError");
            }
        };
        history.ApplySettings(settings);
        if (pendingStatus is { } status)
        {
            history.SetStatus(status, retainOnReopen: true);
            pendingStatus = null;
        }
    }

    private void IdleTick(object? sender, EventArgs args)
    {
        if (exitRequested || stopping || profileWork is null || SettingsPage is { IsVisible: true })
            return;
        long now = Environment.TickCount64;
        if (history is { IsVisible: false, HasOpenFileWatches: false } window && settings.Enabled("app.light_mode_enabled") &&
            pasteTask is not { IsCompleted: false } &&
            now - hiddenAt >= Math.Clamp(settings.Integer("app.light_mode_idle_minutes", 15), 1, 240) * 60_000L)
        {
            history = null;
            historyModel = null;
            window.ClosePermanently();
        }

    }

    private void StartWebDav(TierStorage profile)
    {
        webDav = new WebDavSync(profile);
        webDavWorker = RunWebDavAsync(profileWork!.Token);
    }

    private async Task RunWebDavAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                var wake = webDavSchedule = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (settings.Enabled("cloud_sync_enabled") && settings.Enabled("cloud_sync_auto"))
                {
                    try { await SyncWebDavAsync(forceSnapshot: false, token); }
                    catch (SettingsApplyException) { }
                }

                var interval = TimeSpan.FromSeconds(Math.Clamp(settings.Integer("cloud_sync_interval_sec", 120), 10, 86400));
                try { await wake.Task.WaitAsync(interval, token); }
                catch (TimeoutException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { webDavSchedule = null; }
    }

    private async Task<WebDavSyncReport> SyncWebDavAsync(bool forceSnapshot, CancellationToken token)
    {
        var sync = webDav ?? throw new SettingsApplyException("Unavailable");
        try
        {
            var report = await sync.SyncOnceAsync(forceSnapshot, token);
            if (report.Applied != 0)
                history?.NotifyHistoryChanged();
            return report;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Trace.TraceWarning("WebDAV sync failed: {0}", error.GetType().Name);
            string key = WebDavError(error).Key;
            throw new SettingsApplyException(key == "SyncHttpError" ? "SyncFailed" : key);
        }
    }

    private (string Key, object[] Args) ReadWebDavStatus()
    {
        if (!settings.Enabled("cloud_sync_enabled"))
            return ("SyncDisabled", []);
        return webDav?.Status switch
        {
            { State: WebDavSyncState.Syncing } => ("SyncRunning", []),
            { State: WebDavSyncState.Succeeded, Report: { } report } =>
                ("SyncStatusComplete", [report.Uploaded, report.Applied, report.Unreadable]),
            { State: WebDavSyncState.Failed, Error: { } error } => WebDavError(error),
            _ => ("SyncReady", [])
        };
    }

    private static (string Key, object[] Args) WebDavError(Exception error) => error switch
    {
        HttpRequestException { StatusCode: { } code } => ("SyncHttpError", [(int)code]),
        OperationCanceledException => ("SyncTimedOut", []),
        InvalidDataException or ArgumentException => ("SyncDataError", []),
        _ => ("SyncFailed", [])
    };

    private string? GoogleEmail() => googleDrive?.SignedInEmail(settings.Get(GoogleOAuthClient.ClientIdKey));

    private async Task RunGoogleDriveAsync(GoogleOAuthClient oauth, CancellationToken token)
    {
        try
        {
            await oauth.RestoreAsync(token);
            while (!token.IsCancellationRequested)
            {
                var wake = googleDriveSchedule = new(TaskCreationOptions.RunContinuationsAsynchronously);
                if (settings.Enabled(GoogleDriveSync.EnabledKey) && GoogleEmail() is not null)
                {
                    try { await SyncGoogleDriveAsync(token); }
                    catch (SettingsApplyException) { }
                }
                var interval = TimeSpan.FromSeconds(Math.Clamp(settings.Integer("cloud_sync_interval_sec", 120), 10, 86400));
                try { await wake.Task.WaitAsync(interval, token); }
                catch (TimeoutException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("Google Drive worker failed: {0}", error.GetType().Name); }
        finally { googleDriveSchedule = null; }
    }

    private async Task ChangeGoogleSessionAsync(bool signIn, CancellationToken token)
    {
        var oauth = googleOAuth ?? throw new SettingsApplyException("Unavailable");
        try
        {
            if (signIn)
                await oauth.SignInAsync(token);
            else
                await oauth.SignOutAsync(token);
            googleDrive?.ResetStatus();
            googleDriveSchedule?.TrySetResult();
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Trace.TraceWarning("Google account action failed: {0}", error.GetType().Name);
            throw new SettingsApplyException(GoogleError(error));
        }
    }

    private async Task SyncGoogleDriveAsync(CancellationToken token)
    {
        var sync = googleDrive ?? throw new SettingsApplyException("Unavailable");
        if (!settings.Enabled(GoogleDriveSync.EnabledKey))
            throw new SettingsApplyException("SyncDisabled");
        try
        {
            var report = await sync.SyncOnceAsync(token);
            if (report.Applied != 0)
                history?.NotifyHistoryChanged();
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Trace.TraceWarning("Google Drive sync failed: {0}", error.GetType().Name);
            throw new SettingsApplyException(GoogleError(error));
        }
    }

    private (string Key, object[] Args) ReadGoogleDriveStatus()
    {
        if (!settings.Enabled(GoogleDriveSync.EnabledKey))
            return ("SyncDisabled", []);
        if (GoogleEmail() is null)
            return ("GoogleSignInRequired", []);
        return googleDrive?.Status switch
        {
            { State: GoogleDriveSyncState.Syncing } => ("SyncRunning", []),
            { State: GoogleDriveSyncState.Succeeded, Report: { } report } =>
                ("SyncStatusComplete", [report.Uploaded, report.Applied, report.Unreadable]),
            { State: GoogleDriveSyncState.Failed, Error: HttpRequestException { StatusCode: { } code } } =>
                ("SyncHttpError", [(int)code]),
            { State: GoogleDriveSyncState.Failed, Error: { } error } => (GoogleError(error), []),
            _ => ("SyncReady", [])
        };
    }

    private static string GoogleError(Exception error) => error switch
    {
        GoogleOAuthException { Error: GoogleOAuthError.ClientIdRequired } => "GoogleClientIdRequired",
        GoogleOAuthException { Error: GoogleOAuthError.SignInRequired } => "GoogleSignInRequired",
        GoogleOAuthException { Error: GoogleOAuthError.AccessDenied } => "GoogleAccessDenied",
        GoogleOAuthException { Error: GoogleOAuthError.TimedOut } => "GoogleCallbackTimeout",
        GoogleOAuthException => "GoogleRequestFailed",
        GoogleDriveKeyException => "GoogleDriveKeyRequired",
        _ => WebDavError(error).Key == "SyncHttpError" ? "GoogleRequestFailed" : WebDavError(error).Key
    };

    private string ReadMqttStatus() => mqttFailed ? "MqttError" : mqttSync?.ConnectionState switch
    {
        MqttConnectionState.Connecting => "MqttConnectingStatus",
        MqttConnectionState.Connected => "MqttConnectedStatus",
        MqttConnectionState.Reconnecting => "MqttReconnectingStatus",
        _ => "MqttDisabledStatus"
    };

    private void RestartMqtt(TierStorage profile)
    {
        mqttFailed = false;
        if (profileWork is not { } work || !settings.Enabled("mqtt_enabled"))
            return;
        mqttWork = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
        var token = mqttWork.Token;
        var sync = mqttSync = new MqttCodeSync(profile.Settings);
        mqttWorker = Task.Run(async () =>
        {
            try
            {
                await sync.RunAsync(async (code, cancellationToken) =>
                {
                    // Use private clipboard formats for one-time codes and await the actual write.
                    await Dispatcher.InvokeAsync(() => CopyPrivateAsync(code, cancellationToken),
                        DispatcherPriority.Normal, cancellationToken).Task.Unwrap();
                    var configuration = await profile.Settings.LoadAsync(cancellationToken);
                    if (configuration.Enabled("mqtt_notification_enabled"))
                        _ = Dispatcher.InvokeAsync(() => Feedback("MqttReceived"));
                }, cancellationToken: token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                Trace.TraceWarning("MQTT sync failed: {0}", error.GetType().Name);
                _ = Dispatcher.InvokeAsync(() =>
                {
                    if (!token.IsCancellationRequested)
                    {
                        mqttFailed = true;
                        Feedback("MqttError");
                    }
                });
            }
        });
    }

    private async Task StopMqttAsync()
    {
        if (mqttWork is not { } work)
            return;
        await work.CancelAsync();
        if (mqttWorker is { } pending)
            await pending;
        mqttWorker = null;
        mqttSync = null;
        mqttWork = null;
        work.Dispose();
    }

    private sealed record LanConfiguration(IPAddress Address, int Port, string Directory);

    private LanConfiguration? ReadLanConfiguration(AppSettings configuration)
    {
        if (!configuration.Enabled("file_server_enabled"))
            return null;
        var interfaces = LanTransferServer.Interfaces();
        string? selectedInterface = configuration.Get(SettingsViewModel.LanInterface);
        var address = string.IsNullOrWhiteSpace(selectedInterface)
            ? interfaces.FirstOrDefault()
            : interfaces.FirstOrDefault(candidate => candidate.ToString() == selectedInterface);
        if (address is null)
            throw new SettingsApplyException("LanInterfaceUnavailable", SettingsViewModel.LanInterface);
        string? directory = configuration.Get(SettingsViewModel.LanPath);
        string receivePath = string.IsNullOrWhiteSpace(directory) ? Path.Combine(storage!.DirectoryPath, "received") : Path.GetFullPath(directory);
        if (!string.IsNullOrWhiteSpace(directory) && IsTierDirectory(receivePath, locator.Discover()))
            throw new SettingsApplyException("InvalidProfileDirectory", SettingsViewModel.LanPath);
        return new(address, configuration.Integer("file_server_port", 28462), receivePath);
    }

    private async Task ConfigureLanAsync(LanConfiguration? configuration)
    {
        if (configuration == lanConfiguration)
            return;
        if (lanServer is { } server)
        {
            lanServer = null;
            lanConfiguration = null;
            await server.DisposeAsync();
        }
        if (configuration is not null)
        {
            lanServer = new LanTransferServer(configuration.Address, configuration.Port, configuration.Directory);
            lanConfiguration = configuration;
        }
    }

    private async Task<Func<Task>?> StageLanAsync(IReadOnlyDictionary<string, string> changes)
    {
        if (!changes.Keys.Any(key => key is "file_server_enabled" or "file_server_port" or
                SettingsViewModel.LanInterface or SettingsViewModel.LanPath))
            return null;
        var old = lanConfiguration;
        var proposed = new AppSettings(settings.Values.Where(pair => !changes.ContainsKey(pair.Key)).Concat(changes),
            settings.UnavailableKeys);
        try { await ConfigureLanAsync(ReadLanConfiguration(proposed)); }
        catch (Exception error)
        {
            await ConfigureLanAsync(old);
            if (error is SettingsApplyException)
                throw;
            throw new SettingsApplyException("LanError");
        }
        return () => ConfigureLanAsync(old);
    }

    private static bool IsWithin(string path, string directory) =>
        SameProfile(path, directory) || Path.GetFullPath(path).StartsWith(
            Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static bool IsTierDirectory(string directory, ProfileDiscovery discovery)
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var conventional = new[] { Path.Combine(roaming, "com.tiez.app"), Path.Combine(roaming, "com.tiez.dev"),
            Path.Combine(roaming, "贴汁"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "贴汁") };
        var detected = discovery.Legacy.Select(candidate => candidate.Directory);
        if (discovery.Tier is { } tier)
            detected = detected.Append(tier.Directory);
        return detected.Concat(conventional).Any(source => !SameProfile(source, discovery.ClipboardPlus.Directory) &&
            (IsWithin(directory, source) || IsWithin(source, directory)));
    }

}
