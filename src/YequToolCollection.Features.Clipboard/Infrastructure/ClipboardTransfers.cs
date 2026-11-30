using System.Diagnostics;
using System.Net;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

// Owns the profile's network services. The session serializes configuration changes on its UI thread.
internal sealed class ClipboardTransfers(TierStorage profile, Win32ClipboardPort clipboard,
    Func<string, bool> isProtectedDirectory, Action changed, Action<string> feedback) : IAsyncDisposable
{
    private readonly CancellationTokenSource lifetime = new();
    private AppSettings settings = new();
    private WebDavSync? webDav;
    private Task? webDavWorker;
    private GoogleOAuthClient? googleOAuth;
    private GoogleDriveSync? googleDrive;
    private Task? googleDriveWorker;
    private TaskCompletionSource? googleDriveSchedule;
    private TaskCompletionSource? webDavSchedule;
    private Task? mqttWorker;
    private CancellationTokenSource? mqttWork;
    private MqttCodeSync? mqttSync;
    private volatile bool mqttFailed;
    private LanConfiguration? lanConfiguration;
    private LanTransferServer? lanServer;

    internal LanTransferServer? LanServer => lanServer;

    internal async Task StartAsync(AppSettings initial)
    {
        settings = initial;
        StartWebDav();
        var oauth = googleOAuth = new GoogleOAuthClient(profile.Settings);
        googleDrive = new(profile, oauth);
        googleDriveWorker = RunGoogleDriveAsync(oauth, lifetime.Token);
        RestartMqtt();
        try { await ConfigureLanAsync(ReadLanConfiguration(settings)); }
        catch (Exception error)
        {
            Trace.TraceWarning("LAN startup failed: {0}", error.GetType().Name);
            feedback("LanError");
        }
    }

    internal async Task ReloadAsync(AppSettings next)
    {
        var previous = settings;
        settings = next;
        if (settings.Values.Keys.Concat(previous.Values.Keys).Distinct().Any(key =>
                (key.StartsWith("mqtt_", StringComparison.Ordinal) && key != "mqtt_last_retained_sha256" ||
                    key == SettingsViewModel.E2eKey) &&
                previous.Get(key) != settings.Get(key)))
        {
            await StopMqttAsync();
            RestartMqtt();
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

    internal static async Task<AppSettings> LoadIndependentSettingsAsync(TierStorage profile, CancellationToken token)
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

    private void StartWebDav()
    {
        webDav = new WebDavSync(profile);
        webDavWorker = RunWebDavAsync(lifetime.Token);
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

    internal async Task<WebDavSyncReport> SyncWebDavAsync(bool forceSnapshot, CancellationToken token)
    {
        var sync = webDav ?? throw new SettingsApplyException("Unavailable");
        try
        {
            var report = await sync.SyncOnceAsync(forceSnapshot, token);
            if (report.Applied != 0)
                changed();
            return report;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Trace.TraceWarning("WebDAV sync failed: {0}", error.GetType().Name);
            string key = WebDavError(error).Key;
            throw new SettingsApplyException(key == "SyncHttpError" ? "SyncFailed" : key);
        }
    }

    internal (string Key, object[] Args) ReadWebDavStatus()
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

    internal string? GoogleEmail() => googleDrive?.SignedInEmail(settings.Get(GoogleOAuthClient.ClientIdKey));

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

    internal async Task ChangeGoogleSessionAsync(bool signIn, CancellationToken token)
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

    internal async Task SyncGoogleDriveAsync(CancellationToken token)
    {
        var sync = googleDrive ?? throw new SettingsApplyException("Unavailable");
        if (!settings.Enabled(GoogleDriveSync.EnabledKey))
            throw new SettingsApplyException("SyncDisabled");
        try
        {
            var report = await sync.SyncOnceAsync(token);
            if (report.Applied != 0)
                changed();
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            Trace.TraceWarning("Google Drive sync failed: {0}", error.GetType().Name);
            throw new SettingsApplyException(GoogleError(error));
        }
    }

    internal (string Key, object[] Args) ReadGoogleDriveStatus()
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

    internal string ReadMqttStatus() => mqttFailed ? "MqttError" : mqttSync?.ConnectionState switch
    {
        MqttConnectionState.Connecting => "MqttConnectingStatus",
        MqttConnectionState.Connected => "MqttConnectedStatus",
        MqttConnectionState.Reconnecting => "MqttReconnectingStatus",
        _ => "MqttDisabledStatus"
    };

    private void RestartMqtt()
    {
        mqttFailed = false;
        if (!settings.Enabled("mqtt_enabled"))
            return;
        mqttWork = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        var token = mqttWork.Token;
        var sync = mqttSync = new MqttCodeSync(profile.Settings);
        mqttWorker = Task.Run(async () =>
        {
            try
            {
                await sync.RunAsync(async (code, cancellationToken) =>
                {
                    // Use private clipboard formats for one-time codes and await the actual write.
                    await clipboard.WritePrivateTextAsync(code, cancellationToken);
                    var configuration = await profile.Settings.LoadAsync(cancellationToken);
                    if (configuration.Enabled("mqtt_notification_enabled"))
                        feedback("MqttReceived");
                }, cancellationToken: token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error)
            {
                Trace.TraceWarning("MQTT sync failed: {0}", error.GetType().Name);
                if (!token.IsCancellationRequested)
                {
                    mqttFailed = true;
                    feedback("MqttError");
                }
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
        string receivePath = string.IsNullOrWhiteSpace(directory) ? Path.Combine(profile.DirectoryPath, "received") : Path.GetFullPath(directory);
        if (!string.IsNullOrWhiteSpace(directory) && isProtectedDirectory(receivePath))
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

    internal async Task<Func<Task>?> StageLanAsync(IReadOnlyDictionary<string, string> changes)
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
        string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(directory), StringComparison.OrdinalIgnoreCase) || Path.GetFullPath(path).StartsWith(
            Path.EndsInDirectorySeparator(directory) ? directory : directory + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    internal static bool IsTierDirectory(string directory, ProfileDiscovery discovery)
    {
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var conventional = new[] { Path.Combine(roaming, "com.tiez.app"), Path.Combine(roaming, "com.tiez.dev"),
            Path.Combine(roaming, "贴汁"), Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "贴汁") };
        var detected = discovery.Legacy.Select(candidate => candidate.Directory);
        if (discovery.Tier is { } tier)
            detected = detected.Append(tier.Directory);
        return detected.Concat(conventional).Any(source => !string.Equals(source, discovery.ClipboardPlus.Directory, StringComparison.OrdinalIgnoreCase) &&
            (IsWithin(directory, source) || IsWithin(source, directory)));
    }


    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync();
        try
        {
            await Task.WhenAll(webDavWorker ?? Task.CompletedTask, googleDriveWorker ?? Task.CompletedTask);
        }
        finally
        {
            try { await StopMqttAsync(); }
            finally
            {
                try { await ConfigureLanAsync(null); }
                finally { lifetime.Dispose(); }
            }
        }
    }
}
