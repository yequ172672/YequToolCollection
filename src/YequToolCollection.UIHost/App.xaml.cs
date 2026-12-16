using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Backup;
using YequToolCollection.Features.StartMenu.Persistence;
using YequToolCollection.Features.StartMenu.Themes;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.WinUI;
using YequToolCollection.Features.Clipboard.WinUI;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.Features.Screenshot;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Yanzi.WinUI;
using YequToolCollection.Maintenance;
using YequToolCollection.UI;
using YequToolCollection.Windows;
using YequToolCollection.Windows.Ipc;
using Wire = YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.UIHost;

public partial class App : Application
{
    private SettingsWindow? settings;
    private readonly CancellationTokenSource lifetime = new();
    private Presentation presentation = null!;
    private WindowManager windows = null!;
    private ScreenshotSession? screenshots;
    private ScreenshotSettingsPage? screenshotSettings;
    private RunnerClient? runner;
    private RunnerInput? input;
    private ClipboardSession? clipboard;
    private Func<string?, Task<ClipboardSession>>? openClipboard;
    private readonly SemaphoreSlim clipboardLifecycle = new(1);
    private StartMenuSession? startMenu;
    private YanziModule? yanzi;
    private YanziSettingsPage? yanziSettings;
    private bool yanziPaused => preferences.IsPaused("yanzi");
    private bool clipboardPaused => preferences.IsPaused("clipboard");
    private readonly SemaphoreSlim moduleChanges = new(1);
    private IDisposable? startMenuGesture;
    private IDisposable? screenshotShortcut;
    private IDisposable? screenshotSilentFullscreenShortcut;
    private IDisposable? screenshotRecordShortcut;
    private bool startMenuPaused => preferences.IsPaused("startmenu");
    private ContentControl? clipboardSettingsHost;
    private ClipboardSettingsPage? clipboardSettings;
    private HostPreferences preferences = new();
    private HostUpdates updates = null!;
    private string profile = null!;
    private string distribution = null!;
    private bool closing;
    private bool screenshotPaused => preferences.IsPaused("screenshot");
    private bool screenshotPinsRestored;
    private bool runnerSmoke;

    public App() => InitializeComponent();

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var commandLine = Environment.GetCommandLineArgs()[1..];
        bool startMenuSmoke = commandLine is ["--startmenu-smoke", _];
        string? receipt = commandLine is ["--winui-smoke" or "--startmenu-smoke", var path] ? path : null;
        try
        {
            int profileIndex = Array.IndexOf(commandLine, "--profile");
            if (profileIndex >= commandLine.Length - 1 && profileIndex >= 0)
                throw new ArgumentException("Missing value for --profile.");
            profile = profileIndex >= 0 ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(commandLine[profileIndex + 1])) :
                receipt is not null ? Path.GetDirectoryName(Path.GetFullPath(receipt))! :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YequToolCollection");
            string appDirectory = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
            distribution = Path.GetFileName(appDirectory).Equals("UI", StringComparison.OrdinalIgnoreCase)
                ? Path.GetDirectoryName(appDirectory)! : appDirectory;
            preferences = HostPreferences.Load(profile);
            updates = new(profile, distribution, installed: false, () => preferences, lifetime.Token);
            presentation = new(Path.Combine(appDirectory, "YequToolCollection.UIHost.pri"));
            presentation.Apply(preferences.Theme, preferences.Language);
            windows = new(presentation);
            screenshots = new(profile, presentation);
            screenshots.RecordingStateChanged += OnRecordingStateChanged;
            startMenu = new(profile, presentation, () => OpenSettings("startmenu"));
            if (startMenuPaused) startMenu.SetPaused(true);

            if (commandLine.Contains("--runner-child"))
            {
                if (profileIndex < 0 || !commandLine.Contains("--background"))
                    throw new ArgumentException("A supervised UIHost requires an explicit profile and background startup.");
                string? pipeName = null;
                if (commandLine.Contains("--runner-smoke-pipe"))
                {
                    const string prefix = "YequToolCollection.Tests.Control.";
                    if (commandLine is not ["--runner-child", "--background", "--no-install", "--profile", _, "--runner-smoke-pipe", var testPipe] ||
                        !testPipe.StartsWith(prefix, StringComparison.Ordinal) ||
                        !Guid.TryParseExact(testPipe.AsSpan(prefix.Length), "N", out _))
                        throw new ArgumentException("The Runner smoke requires a private control pipe and a disposable profile.");
                    pipeName = testPipe;
                    runnerSmoke = true;
                }
                await ConnectRunnerAsync(pipeName ?? RunnerClient.CurrentPipeName());
                return;
            }

            runner = new(RunnerClient.CurrentPipeName());
            await InitializeYanziAsync();
            OpenSettings(commandLine.Contains("--about") ? "about" : "general");
            if (receipt != null && !settings!.DispatcherQueue.TryEnqueue(() => _ = CompleteSmokeAsync(receipt, startMenuSmoke)))
                throw new InvalidOperationException("The WinUI dispatcher stopped during startup.");
        }
        catch (Exception error)
        {
            if (receipt != null) File.WriteAllText(receipt, error.ToString());
            Trace.TraceError(error.ToString());
            await StopAsync(1);
        }
    }

    private async Task ConnectRunnerAsync(string pipeName)
    {
        // A launcher or gesture popup may be the only window in the tray process.
        DispatcherShutdownMode = DispatcherShutdownMode.OnExplicitShutdown;
        var queue = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        runner = new(pipeName);
        runner.Notification += message => queue.TryEnqueue(() => Dispatch(message));
        runner.Disconnected += () => queue.TryEnqueue(() => _ = StopAsync(1));
        // The native Runner's Control.v1 handshake currently calls the supervised role legacyHost.
        var hello = (await RequestAsync("hello", new Wire.Hello("legacyHost", (uint)Environment.ProcessId)))
            .ReadPayload<Wire.HelloAccepted>();
        if (hello.ProcessId == 0 || !string.Equals(Path.TrimEndingDirectorySeparator(hello.ProfileDirectory), profile,
            StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Runner profile does not match the UIHost profile.");
        input = new(config => RequestAsync("input.replace", config));
        openClipboard = directory => ClipboardSession.OpenAsync(profile, presentation, () => OpenSettings("clipboard"), Freeze, Validate,
            input.Register, input.Record, lifetime.Token, migrateLegacyProfiles: !runnerSmoke, profileOverride: directory);
        if (runnerSmoke)
        {
            await using var fixture = await TierStorage.OpenAsync(Path.Combine(profile, "clipboard"),
                createIfMissing: true, cancellationToken: lifetime.Token);
            await fixture.Settings.SaveAsync(new Dictionary<string, string>
            {
                [Features.Clipboard.App.SettingsViewModel.WinV] = "true"
            }, lifetime.Token);
        }
        else if (!startMenuPaused) startMenu!.StartWatchingPins();
        await RefreshStartMenuTakeoverAsync();
        if (!clipboardPaused) await OpenClipboardAsync();
        RegisterScreenshotShortcut();
        await InitializeYanziAsync();
        if (!screenshotPaused) await RestoreScreenshotPinsAsync();
        await PublishTrayAsync();
        if (!runnerSmoke)
        {
            using var runnerProcess = Process.GetProcessById(checked((int)hello.ProcessId));
            bool installed = PayloadLayout.IsInstalled(distribution) &&
                string.Equals(runnerProcess.MainModule?.FileName, Path.Combine(distribution, PayloadLayout.Executable),
                    StringComparison.OrdinalIgnoreCase);
            updates = new(profile, distribution, installed, () => preferences, lifetime.Token);
        }
        await RequestAsync("ready", new Wire.Ready(StartMenuAvailable: true));
        _ = updates.RunAsync();
    }

    private async Task InitializeYanziAsync()
    {
        string? packagedWorker = Path.GetFileName(Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory))
            .Equals("UI", StringComparison.OrdinalIgnoreCase)
            ? Path.Combine(AppContext.BaseDirectory, "ScriptHost", "YequToolCollection.Yanzi.ScriptHost.exe") : null;
        yanzi = new(runner!, (configuration, token) => input?.ReplaceYanziAsync(configuration, token) ?? Task.CompletedTask,
            new StartMenuApplicationCatalog(), scriptWorkerPath: packagedWorker, launchApplication: AppLauncher.LaunchShellTarget,
            openHostSettings: () =>
            {
                OpenSettings("yanzi");
                return (settings!, yanziSettings!);
            });
        await yanzi.InitializeAsync(new(profile, runner!), lifetime.Token);
        if (!yanziPaused) await yanzi.StartAsync(lifetime.Token);
    }

    private async void Dispatch(Wire.Envelope message)
    {
        if (closing) return;
        try
        {
            switch (message.Type)
            {
                case "settings.open":
                    OpenSettings(message.Payload is { } settingsPayload && settingsPayload.TryGetProperty("sectionId", out var section)
                        ? section.GetString() ?? "general" : "general");
                    break;
                case "activate":
                    var activation = message.ReadPayload<Wire.Activation>();
                    switch (activation.Kind)
                    {
                        case "OpenSettings": OpenSettings(activation.Command ?? "general"); break;
                        case "ActivateModule" when activation.ModuleId == "clipboard" && !clipboardPaused:
                            await ActivateClipboardAsync(activation.Command ?? "open");
                            break;
                        case "ActivateModule" when activation.ModuleId == "screenshot" && !screenshotPaused:
                            await ActivateScreenshotAsync(activation);
                            break;
                        case "ActivateModule" when activation.ModuleId == "startmenu" && !startMenuPaused:
                            if (activation.Command == "settings") OpenSettings("startmenu");
                            else if (activation.Command == "system-start") await startMenu!.OpenSystemStartAsync();
                            else await startMenu!.ShowAsync(toggle: activation.Command == "toggle");
                            break;
                        case "Shutdown": await StopAsync(0); break;
                        case "ActivateModule" when activation.ModuleId == "yanzi" && !yanziPaused:
                            await yanzi!.ActivateAsync(activation.Command ?? "open", lifetime.Token);
                            break;
                    }
                    break;
                case "module.pause":
                case "module.state":
                    var pause = message.ReadPayload<Wire.ModulePause>();
                    await SetModulePausedAsync(pause.ModuleId, pause.Paused);
                    break;
                case "clipboard.changed":
                    clipboard?.NotifyClipboardChanged(message.ReadPayload<Wire.ClipboardChanged>().Sequence);
                    break;
                case "startmenu.request" when !startMenuPaused:
                    var request = message.ReadPayload<Wire.StartMenuRequest>();
                    await startMenu!.HandleShellRequestAsync(request.Kind, request.Path);
                    break;
                case "input.triggered":
                    input?.Trigger(message.ReadPayload<Wire.InputTriggered>());
                    break;
                case "shutdown": await StopAsync(0); break;
            }
        }
        catch (OperationCanceledException) when (closing) { }
        catch (Exception error) { Trace.TraceError(error.ToString()); settings?.Report(error.Message); }
    }

    private async Task SetModulePausedAsync(string id, bool paused)
    {
        if (id is not ("screenshot" or "clipboard" or "startmenu" or "yanzi")) return;
        await moduleChanges.WaitAsync(lifetime.Token);
        try
        {
            if (preferences.IsPaused(id) != paused)
            {
                var next = preferences.WithPause(id, paused);
                next.Save(profile);
                preferences = next;
                settings?.UpdateModulePause(id, paused);
            }
            switch (id)
            {
                case "screenshot" when paused:
                    screenshotShortcut?.Dispose();
                    screenshotShortcut = null;
                    screenshotSilentFullscreenShortcut?.Dispose();
                    screenshotSilentFullscreenShortcut = null;
                    screenshotRecordShortcut?.Dispose();
                    screenshotRecordShortcut = null;
                    await screenshots!.CancelAsync();
                    break;
                case "screenshot":
                    RegisterScreenshotShortcut();
                    if (input != null) await RestoreScreenshotPinsAsync();
                    break;
                case "clipboard" when openClipboard != null:
                    if (paused) await CloseClipboardAsync();
                    else await OpenClipboardAsync();
                    break;
                case "startmenu":
                    startMenu!.SetPaused(paused, watchPins: input != null && !runnerSmoke);
                    await RefreshStartMenuTakeoverAsync();
                    break;
                case "yanzi":
                    if (yanziSettings != null) yanziSettings.IsEnabled = !paused;
                    if (paused) await yanzi!.StopAsync(lifetime.Token);
                    else await yanzi!.StartAsync(lifetime.Token);
                    break;
            }
        }
        finally
        {
            moduleChanges.Release();
            await PublishTrayAsync();
        }
    }

    private void RegisterScreenshotShortcut()
    {
        if (input is null || screenshotPaused || closing) return;
        if (screenshotShortcut == null)
        {
            try { screenshotShortcut = BindScreenshot(screenshots!.Module.Settings); }
            catch (InvalidOperationException error)
            {
                Trace.TraceWarning("Screenshot shortcut unavailable: {0}", error.Message);
            }
        }
        if (screenshotSilentFullscreenShortcut == null)
        {
            try { screenshotSilentFullscreenShortcut = BindSilentFullscreenScreenshot(screenshots!.Module.Settings); }
            catch (InvalidOperationException error)
            {
                Trace.TraceWarning("Silent fullscreen screenshot shortcut unavailable: {0}", error.Message);
            }
        }
        if (screenshotRecordShortcut == null)
        {
            try { screenshotRecordShortcut = BindRecordFullscreenScreenshot(screenshots!.Module.Settings); }
            catch (InvalidOperationException error)
            {
                Trace.TraceWarning("Fullscreen recording shortcut unavailable: {0}", error.Message);
            }
        }
    }

    private async Task RestoreScreenshotPinsAsync()
    {
        if (screenshotPinsRestored) return;
        await screenshots!.RestorePinsAsync(lifetime.Token);
        screenshotPinsRestored = true;
    }

    private IDisposable? BindScreenshot(ScreenshotSettings value) => value.HotkeyKey == 0 ? null :
        input!.Register(value.HotkeyModifiers, value.HotkeyKey, async () =>
        {
            try { await ActivateScreenshotAsync(new("ActivateModule", "screenshot", "capture-region")); }
            catch (OperationCanceledException) when (closing) { }
            catch (Exception error) { Trace.TraceError(error.ToString()); }
        });

    private IDisposable? BindSilentFullscreenScreenshot(ScreenshotSettings value) => value.SilentFullscreenHotkeyKey == 0 ? null :
        input!.Register(value.SilentFullscreenHotkeyModifiers, value.SilentFullscreenHotkeyKey, async () =>
        {
            try { await ActivateScreenshotAsync(new("ActivateModule", "screenshot", "capture-silent-fullscreen")); }
            catch (OperationCanceledException) when (closing) { }
            catch (Exception error) { Trace.TraceError(error.ToString()); }
        });

    private IDisposable? BindRecordFullscreenScreenshot(ScreenshotSettings value) => value.RecordFullscreenHotkeyKey == 0 ? null :
        input!.Register(value.RecordFullscreenHotkeyModifiers, value.RecordFullscreenHotkeyKey, async () =>
        {
            try { await ActivateScreenshotAsync(new("ActivateModule", "screenshot", "record-fullscreen")); }
            catch (OperationCanceledException) when (closing) { }
            catch (Exception error) { Trace.TraceError(error.ToString()); }
        });

    private async Task ActivateScreenshotAsync(Wire.Activation command)
    {
        if (closing || screenshotPaused) return;
        if (command.Command == "settings")
        {
            OpenSettings("screenshot");
            return;
        }
        if (command.Command == "record-fullscreen")
        {
            CaptureTarget? recordTarget = Freeze() is { } frozenRecord
                ? new(frozenRecord.Handle, frozenRecord.ProcessId) : null;
            try { await screenshots!.ToggleFullscreenRecordingAsync(recordTarget, lifetime.Token); }
            catch (Exception error) when (!closing) { Trace.TraceError(error.ToString()); }
            return;
        }
        if (ScreenshotModule.GetMode(command.Command ?? "open") is not { } mode ||
            screenshots!.IsCapturing)
            return;
        CaptureTarget? target = mode is CaptureMode.FocusedWindow or CaptureMode.SilentFullscreen && Freeze() is { } frozen
            ? new(frozen.Handle, frozen.ProcessId) : null;
        try { await screenshots.CaptureAsync(mode, target, lifetime.Token); }
        catch (Exception error) when (!closing)
        {
            Trace.TraceError(error.ToString());
            if (mode == CaptureMode.SilentFullscreen) return;
            OpenSettings("screenshot");
            settings!.Report(error.Message);
        }
    }
    private async Task RefreshStartMenuTakeoverAsync()
    {
        bool enabled = input != null && !closing && !startMenuPaused && startMenu!.TakeoverEnabled;
        if (enabled && startMenuGesture == null)
            startMenuGesture = input!.Bind("BareWin", async () =>
            {
                try { await startMenu!.ShowAsync(toggle: true); }
                catch (OperationCanceledException) when (closing || startMenuPaused) { }
                catch (Exception error) { Trace.TraceError(error.ToString()); settings?.Report(error.Message); }
            });
        else if (!enabled)
        {
            startMenuGesture?.Dispose();
            startMenuGesture = null;
        }
        if (!runnerSmoke) await startMenu!.UpdateShellIntegrationAsync(enabled, distribution);
    }

    private async void OnRecordingStateChanged()
    {
        try { await PublishTrayAsync(); }
        catch (Exception error) { Trace.TraceWarning("Could not refresh tray state: {0}", error.Message); }
    }

    private Task PublishTrayAsync()
    {
        if (input is null || closing) return Task.CompletedTask;
        var actions = new List<Wire.TrayItem>
        {
            new(presentation.Text("History"), new("ActivateModule", "clipboard", "open"), Enabled: clipboard != null),
            new(presentation.Text(clipboard?.CapturePaused == true ? "Resume" : "Pause"),
                new("ActivateModule", "clipboard", "toggle-capture"), Enabled: clipboard != null, Checked: clipboard?.CapturePaused == true),
            new(string.Format(presentation.Text("PauseModule"), presentation.Text("Clipboard")),
                Pause: new("clipboard", !clipboardPaused), Checked: clipboardPaused),
            new(string.Format(presentation.Text("PauseModule"), presentation.Text("Screenshot")),
                Pause: new("screenshot", !screenshotPaused), Checked: screenshotPaused),
            new(presentation.Text("StartMenu_Title"), new("ActivateModule", "startmenu", "open"), Enabled: !startMenuPaused),
            new(string.Format(presentation.Text("PauseModule"), presentation.Text("StartMenu_Title")),
                Pause: new("startmenu", !startMenuPaused), Checked: startMenuPaused)
        };
        foreach (var (command, key) in new[] { ("open", "Yanzi"), ("panel", "YanziPanel"), ("radial", "YanziRadial"),
            ("extensions", "YanziExtensions"), ("settings", "YanziSettings") })
            actions.Add(new(presentation.Text(key), new("ActivateModule", "yanzi", command), Enabled: !yanziPaused));
        actions.Add(new(string.Format(presentation.Text("PauseModule"), presentation.Text("Yanzi")),
            Pause: new("yanzi", !yanziPaused), Checked: yanziPaused));
        foreach (var (command, label) in ScreenshotSession.CaptureCommands)
            actions.Add(new(presentation.Text(label), new("ActivateModule", "screenshot", command), Enabled: !screenshotPaused));
        bool isRecording = screenshots?.IsRecording == true;
        actions.Add(new(
            presentation.Text(isRecording ? "ScreenshotStopRecording" : "ScreenshotRecordFullscreen"),
            new("ActivateModule", "screenshot", "record-fullscreen"),
            Enabled: !screenshotPaused,
            Checked: isRecording));
        return RequestAsync("tray.replace", new Wire.TrayConfiguration(actions, "YequToolCollection",
            new(presentation.Text("Settings"), presentation.Text("About"), presentation.Text("Exit"))));
    }

    private async Task<Wire.Envelope> RequestAsync<T>(string type, T payload)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        var reply = await runner!.RequestAsync(type, payload, timeout.Token).ConfigureAwait(false);
        if (reply.Type != "ok") throw new InvalidDataException($"Unexpected Runner response to {type}.");
        return reply;
    }

    private void OpenSettings(string route)
    {
        if (closing) return;
        var history = route == "clipboard" ? HistoryWindow.SettingsRequestSource : null;
        if (settings is { } existing) history?.KeepSettingsAboveHistory(existing);
        settings = windows.Show("settings", () =>
        {
            StartMenuPages? startMenu = null;
            StartMenuPages StartMenu() => startMenu ??= new(settings!, presentation, this.startMenu!, RefreshStartMenuTakeoverAsync);
            var window = new SettingsWindow(presentation, preferences, SaveAsync, SetModulePausedAsync, updates, Path.Combine(distribution, "Licenses"),
                [new("clipboard", "Clipboard", Symbol.Paste, CreateClipboardRoute, ApplyClipboardAsync),
                 new("startmenu", "StartMenu_Title", Symbol.AllApps, () => StartMenu().CreateSettings(), token => StartMenu().ApplySettingsAsync(token)),
                 new("startmenu.backup", "StartMenu_BackupTitle", Symbol.Save, () => StartMenu().CreateBackup()),
                 new("screenshot", "Screenshot", Symbol.Camera, CreateScreenshotRoute, ApplyScreenshotAsync),
                 new("yanzi", "Yanzi", Symbol.Find, () =>
                 {
                     yanziSettings = yanzi!.CreateSettingsPage(settings!);
                     yanziSettings.SetRecordingHandler(settings!.SetRecording);
                     yanziSettings.IsEnabled = !yanziPaused;
                     return yanziSettings;
                 }, _ => yanziSettings?.IsEnabled == true ? yanziSettings.ApplyAsync() : Task.CompletedTask)]);
            window.BeginRecording = () => input?.Record();
            history?.KeepSettingsAboveHistory(window);
            window.Closed += (_, _) =>
            {
                window.SetRecording(false);
                settings = null;
                clipboardSettingsHost = null;
                clipboardSettings = null;
                screenshotSettings = null;
                yanziSettings = null;
                if (input is null) _ = StopAsync(0);
            };
            return window;
        });
        settings.SelectSection(route);
    }

    private async Task OpenClipboardAsync()
    {
        await clipboardLifecycle.WaitAsync();
        try
        {
            if (clipboard != null || closing) return;
            clipboard = await openClipboard!(null);
            RefreshClipboardRoute();
        }
        finally { clipboardLifecycle.Release(); }
    }

    private async Task CloseClipboardAsync()
    {
        await clipboardLifecycle.WaitAsync();
        try { await CloseClipboardCoreAsync(); }
        finally { clipboardLifecycle.Release(); }
    }

    private async Task CloseClipboardCoreAsync()
    {
        var session = clipboard;
        clipboard = null;
        RefreshClipboardRoute();
        if (session != null) await session.DisposeAsync();
    }

    private async Task SwitchClipboardProfileAsync(ClipboardSession expected, string destination, string? backup)
    {
        var token = lifetime.Token;
        await clipboardLifecycle.WaitAsync(token);
        try
        {
            if (closing || !ReferenceEquals(expected, clipboard)) return;
            string target = expected.ValidateProfileDestination(destination);
            string source = expected.ProfileDirectory;
            try
            {
                await CloseClipboardCoreAsync();
                await ClipboardSession.CopyProfileAsync(source, target, backup, token);
                var next = await openClipboard!(target);
                try
                {
                    token.ThrowIfCancellationRequested();
                    next.CommitProfileSelection();
                }
                catch
                {
                    await next.DisposeAsync();
                    throw;
                }
                clipboard = next;
            }
            catch (Exception changeError) when (!closing)
            {
                try { clipboard = await openClipboard!(null); }
                catch (Exception recoveryError)
                {
                    throw new AggregateException(presentation.Text("StartupError"), changeError, recoveryError);
                }
                throw;
            }
            finally { RefreshClipboardRoute(); }
        }
        catch (Exception error) when (!closing)
        {
            settings?.Report(presentation.Text(error.Message));
            throw;
        }
        finally { clipboardLifecycle.Release(); }
        settings?.Report("");
        await PublishTrayAsync();
    }

    private async Task ActivateClipboardAsync(string command)
    {
        if (command == "settings") { OpenSettings("clipboard"); return; }
        if (clipboard is not { } session) return;
        if (command == "toggle-capture")
        {
            await session.ToggleCaptureAsync(lifetime.Token);
            RefreshClipboardRoute();
            await PublishTrayAsync();
        }
        else await session.ActivateAsync(command);
    }

    private (nint Handle, uint ProcessId)? Freeze()
    {
        var target = input?.Activation is { } activation ? activation.Target :
            RequestAsync("foreground.freeze", new { }).GetAwaiter().GetResult()
                .ReadPayload<Wire.ForegroundSnapshot>().Target;
        return target is null ? null : ((nint)target.Handle, target.ProcessId);
    }

    private bool Validate(nint handle, uint pid) =>
        RequestAsync("foreground.validate", new Wire.ForegroundTarget(handle, pid)).GetAwaiter().GetResult()
            .ReadPayload<Wire.ForegroundValidation>().Valid;

    private FrameworkElement CreateClipboardRoute()
    {
        clipboardSettingsHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        RefreshClipboardRoute();
        return clipboardSettingsHost;
    }

    private void RefreshClipboardRoute()
    {
        if (clipboardSettingsHost is not { } host) return;
        var session = clipboard;
        clipboardSettings = session?.CreateSettingsPage(WinRT.Interop.WindowNative.GetWindowHandle(settings!),
            (destination, backup) => SwitchClipboardProfileAsync(session, destination, backup));
        host.Content = (FrameworkElement?)clipboardSettings ?? new TextBlock { Text = presentation.Text("Unavailable") };
    }

    private async Task ApplyClipboardAsync(CancellationToken token)
    {
        if (clipboardSettings is null || clipboard is null) return;
        await clipboard.ApplySettingsAsync(clipboardSettings, token);
        await PublishTrayAsync();
    }

    private FrameworkElement CreateScreenshotRoute()
    {
        var current = screenshots!.Module.Settings;
        bool activeInput = input != null && !screenshotPaused;
        bool mainBusy = current.HotkeyKey != 0 && activeInput && screenshotShortcut == null;
        bool silentBusy = current.SilentFullscreenHotkeyKey != 0 && activeInput && screenshotSilentFullscreenShortcut == null;
        bool recordBusy = current.RecordFullscreenHotkeyKey != 0 && activeInput && screenshotRecordShortcut == null;
        return screenshotSettings = new(settings!, current, mainBusy, silentBusy, recordBusy);
    }

    private async Task ApplyScreenshotAsync(CancellationToken token)
    {
        if (screenshotSettings is not { } page) return;
        var next = await page.PrepareAsync();
        static bool SameHotkey(uint modA, uint keyA, uint modB, uint keyB) =>
            keyA != 0 && keyB != 0 && keyA == keyB && modA == modB;

        if (SameHotkey(next.HotkeyModifiers, next.HotkeyKey, next.SilentFullscreenHotkeyModifiers, next.SilentFullscreenHotkeyKey) ||
            SameHotkey(next.HotkeyModifiers, next.HotkeyKey, next.RecordFullscreenHotkeyModifiers, next.RecordFullscreenHotkeyKey) ||
            SameHotkey(next.SilentFullscreenHotkeyModifiers, next.SilentFullscreenHotkeyKey, next.RecordFullscreenHotkeyModifiers, next.RecordFullscreenHotkeyKey))
            throw new InvalidOperationException(presentation.Text("ScreenshotHotkeyBusy"));

        var previous = screenshots!.Module.Settings;
        bool mainChanged = next.HotkeyModifiers != previous.HotkeyModifiers || next.HotkeyKey != previous.HotkeyKey;
        bool silentChanged = next.SilentFullscreenHotkeyModifiers != previous.SilentFullscreenHotkeyModifiers ||
            next.SilentFullscreenHotkeyKey != previous.SilentFullscreenHotkeyKey;
        bool recordChanged = next.RecordFullscreenHotkeyModifiers != previous.RecordFullscreenHotkeyModifiers ||
            next.RecordFullscreenHotkeyKey != previous.RecordFullscreenHotkeyKey;

        bool rebindMain = input != null && !screenshotPaused && (screenshotShortcut == null || mainChanged);
        bool rebindSilent = input != null && !screenshotPaused && (screenshotSilentFullscreenShortcut == null || silentChanged);
        bool rebindRecord = input != null && !screenshotPaused && (screenshotRecordShortcut == null || recordChanged);
        int rebindCount = (rebindMain ? 1 : 0) + (rebindSilent ? 1 : 0) + (rebindRecord ? 1 : 0);
        bool swapped = rebindCount >= 2;

        IDisposable? replacement = null;
        IDisposable? silentReplacement = null;
        IDisposable? recordReplacement = null;
        if (swapped)
        {
            if (rebindMain) { screenshotShortcut?.Dispose(); screenshotShortcut = null; }
            if (rebindSilent) { screenshotSilentFullscreenShortcut?.Dispose(); screenshotSilentFullscreenShortcut = null; }
            if (rebindRecord) { screenshotRecordShortcut?.Dispose(); screenshotRecordShortcut = null; }
        }

        try
        {
            if (rebindMain) replacement = BindScreenshot(next);
            if (rebindSilent) silentReplacement = BindSilentFullscreenScreenshot(next);
            if (rebindRecord) recordReplacement = BindRecordFullscreenScreenshot(next);
        }
        catch (InvalidOperationException error)
        {
            replacement?.Dispose();
            silentReplacement?.Dispose();
            recordReplacement?.Dispose();
            if (swapped) RegisterScreenshotShortcut();
            throw new InvalidOperationException(presentation.Text("ScreenshotHotkeyBusy"), error);
        }

        try { await screenshots.Module.UpdateSettingsAsync(next, token); }
        catch
        {
            replacement?.Dispose();
            silentReplacement?.Dispose();
            recordReplacement?.Dispose();
            if (swapped) RegisterScreenshotShortcut();
            throw;
        }

        if (replacement != null || next.HotkeyKey == 0)
        {
            screenshotShortcut?.Dispose();
            if (closing || screenshotPaused) replacement?.Dispose();
            else screenshotShortcut = replacement;
        }
        if (silentReplacement != null || next.SilentFullscreenHotkeyKey == 0)
        {
            screenshotSilentFullscreenShortcut?.Dispose();
            if (closing || screenshotPaused) silentReplacement?.Dispose();
            else screenshotSilentFullscreenShortcut = silentReplacement;
        }
        if (recordReplacement != null || next.RecordFullscreenHotkeyKey == 0)
        {
            screenshotRecordShortcut?.Dispose();
            if (closing || screenshotPaused) recordReplacement?.Dispose();
            else screenshotRecordShortcut = recordReplacement;
        }
        page.Applied(next);
    }

    private async Task SaveAsync(HostPreferences next, StartupMode? startup)
    {
        next = next with { PausedModules = preferences.PausedModules };
        next.Save(profile);
        try
        {
            if (startup is { } mode) Autostart.Change(mode, profile, Path.Combine(distribution, "YequToolCollection.exe"));
        }
        catch { preferences.Save(profile); throw; }
        preferences = next;
        updates.PreferencesChanged();
        presentation.Apply(next.Theme, next.Language);
        await PublishTrayAsync();
    }

    private async Task CompleteSmokeAsync(string receipt, bool startMenuSmoke)
    {
        try
        {
            var window = settings!;
            nint handle = WinRT.Interop.WindowNative.GetWindowHandle(window);
            if (handle == 0 || !IsWindowVisible(handle) || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                throw new InvalidOperationException("The x64 WinUI settings window did not become visible.");

            if (startMenuSmoke)
            {
                await VerifyStartMenuSmokeAsync(receipt, window);
                File.WriteAllLines(receipt, StartMenuSmokeResults);
                await StopAsync(0);
                return;
            }
            var titles = new List<string>();
            foreach (string language in new[] { "en", "zh", "tw" })
            {
                presentation.Apply(ThemeMode.Dark, language);
                titles.Add(window.Title);
            }
            if (titles.Distinct().Count() != 3 || titles.Any(title => title == "SettingsTitle") ||
                window.Content is not FrameworkElement { RequestedTheme: ElementTheme.Dark, Language: "zh-TW" })
                throw new InvalidOperationException("The open settings window did not refresh its theme and all three PRI languages.");
            string scratch = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(receipt))!, "clipboard-" + Guid.NewGuid().ToString("N"));
            try
            {
                openClipboard = directory => ClipboardSession.OpenAsync(scratch, presentation, () => OpenSettings("clipboard"),
                    () => null, (_, _) => false, (_, _, _) => SmokeLease.Instance, () => SmokeLease.Instance,
                    lifetime.Token, migrateLegacyProfiles: false, profileOverride: directory);
                await OpenClipboardAsync();
                var session = clipboard ?? throw new InvalidOperationException("The Clipboard smoke profile did not open.");
                window.SelectSection("clipboard");
                if (clipboardSettings == null) throw new InvalidOperationException("The Clipboard settings route did not load.");
                clipboardSettings.VerifyDataActions();
                await session.ActivateAsync("open");
                if (!session.HistoryVisible) throw new InvalidOperationException("The Clipboard history window did not open.");
                await session.VerifyAuxiliaryWindowsAsync();
                bool capturePaused = session.CapturePaused;
                await session.ToggleCaptureAsync(lifetime.Token);
                if (session.CapturePaused == capturePaused)
                    throw new InvalidOperationException("The Clipboard capture pause state did not change.");
                await session.ToggleCaptureAsync(lifetime.Token);
                await session.ShowHistoryAsync(toggle: true);
                if (session.HistoryVisible) throw new InvalidOperationException("The Clipboard history window did not hide.");
                await session.VerifyHistoryPlacementAsync(lifetime.Token);
                await VerifyClipboardProfileSwitchAsync(scratch);
            }
            finally
            {
                await CloseClipboardAsync();
                if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
            }
            foreach (var (section, titleKey) in new[] { ("startmenu", "StartMenu_Title"), ("startmenu.backup", "StartMenu_BackupTitle") })
            {
                window.SelectSection(section);
                if (window.CurrentPage is not StackPanel panel || panel.Children.FirstOrDefault() is not TextBlock heading ||
                    heading.Text != presentation.Text(titleKey) || heading.Text == titleKey)
                    throw new InvalidOperationException($"The WinUI settings route did not load: {section}.");
            }
            await VerifyStartMenuSmokeAsync(receipt, window);
            await yanzi!.ActivateAsync("settings", lifetime.Token);
            if (window.CurrentPage is not YanziSettingsPage)
                throw new InvalidOperationException("Yanzi settings did not open inside the host window.");
            var importer = new Features.Yanzi.Extensions.ExtensionImporter(profile);
            await importer.ImportJsonAsync("""
                {"id":"smoke","name":"Smoke","runtime":"csharp","entryMode":"inline","script":{"source":"public static class YanziAction { public static string RunAsync(YanziActionContext context) => context.InputText; }"}}
                """, lifetime.Token);
            var worker = new Features.Yanzi.Extensions.ScriptWorkerClient(yanzi.ScriptWorkerPath);
            var result = await worker.ExecuteAsync(new(profile, "smoke", "published worker", "launcher"), lifetime.Token);
            if (!result.Success || result.Output != "published worker")
                throw new InvalidOperationException($"Published Yanzi worker failed: {result.Error ?? result.Output}");
            new HostPreferences(ThemeMode.Dark, "tw").Save(profile);
            window.SelectSection("screenshot");
            if (window.CurrentPage is not ScreenshotSettingsPage page ||
                page.Children[0] is not TextBlock screenshotHeading || screenshotHeading.Text != presentation.Text("Screenshot"))
                throw new InvalidOperationException("The localized Screenshot settings route did not load.");
            string screenshotOutput = Path.Combine(profile, "screenshot-smoke");
            await ScreenshotSession.ExportAsync(new BgraImage([0, 0, 255, 255], 1, 1, 4),
                page.ReadSettings() with { SaveFolder = screenshotOutput, CopyToClipboard = false }, lifetime.Token);
            string png = Directory.GetFiles(screenshotOutput, "*.png").Single();
            if (!File.ReadAllBytes(png).AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                throw new InvalidOperationException("Screenshot export did not produce a PNG.");
            File.WriteAllLines(receipt, [$"PID={Environment.ProcessId}; HWND={handle}; x64", .. titles,
                "Clipboard settings, history, emoji picker, tags, compact preview and sticker loaded.",
                "Clipboard settings exposed profile backup, Ditto import and encrypted archive import and export.",
                "Clipboard copied and restored a disposable profile and recovered its prior selection after a failed reopen.",
                "Clipboard notes and tags persisted, the tag scoped history, and capture pause round-tripped.",
                "Clipboard toolbar clear passed cancellation and confirmation for untagged and tag-scoped history, and dismissed a pending dialog on hide.",
                "Clipboard previews marked a missing file and rendered rich text without embedded markup.",
                "Clipboard history docked to both edges and restored its saved position.",
                .. StartMenuSmokeResults,
                "Yanzi settings opened inside UIHost and the packaged ScriptHost executed a fixture extension.",
                "Screenshot opened localized WinUI settings and exported a fixture PNG."]);
            await StopAsync(0);
        }
        catch (Exception error)
        {
            File.WriteAllText(receipt, error.ToString());
            await StopAsync(1);
        }
    }

    private static readonly string[] StartMenuSmokeResults =
    [
        "Start Menu settings and backup loaded. Tile and appearance backup restored.",
        "Start Menu expanded and collapsed an app folder and found its nested app through search.",
        "Start Menu reset search across close and reopen and preserved the navigation rail scroll offset.",
        "Start Menu stayed open through its foreground handoff and dismissed after losing established focus.",
        "Start Menu displayed its applications and tiles, persisted a group move and tile edit, and loaded both tile images.",
        "Start Menu layout commands created a folder, repositioned a child, and persisted both children outside the removed folder.",
    ];

    private async Task VerifyStartMenuSmokeAsync(string receipt, Window window)
    {
        await Task.Run(() => VerifyStartMenuBackup(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(receipt))!, "startmenu-fixture")));
        string menuProfile = Path.Combine(profile, "startmenu-window-fixture");
        Directory.CreateDirectory(menuProfile);
        string tileImage = Path.Combine(menuProfile, "tile.png");
        File.WriteAllBytes(tileImage, Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+jR0sAAAAASUVORK5CYII="));
        new TileLayoutStore(Path.Combine(menuProfile, "startmenu")).Save(new()
        {
            Groups = [new() { Name = "Fixture", Tiles = [new()
            {
                Name = "Pinned", LaunchTarget = "shell:AppsFolder", IconPath = tileImage, BackgroundImagePath = tileImage
            }] }]
        });
        await using (var menu = new StartMenuSession(menuProfile, presentation, () => { }))
            await menu.VerifyWindowAsync(AppEntry.Application("Fixture app", "shell:AppsFolder", DateTime.Now), window.Activate);
    }

    private async Task VerifyClipboardProfileSwitchAsync(string scratch)
    {
        var original = clipboard!;
        string source = original.ProfileDirectory;
        await original.ToggleCaptureAsync(lifetime.Token);
        bool copiedPause = original.CapturePaused;
        string moved = Path.Combine(scratch, "moved");
        await SwitchClipboardProfileAsync(original, moved, backup: null);
        if (clipboard?.ProfileDirectory != moved || clipboard.CapturePaused != copiedPause ||
            !File.Exists(Path.Combine(source, "clipboard.db")))
            throw new InvalidOperationException("The Clipboard profile copy did not retain the source and its settings.");

        string restored = Path.Combine(scratch, "restored");
        await SwitchClipboardProfileAsync(clipboard, restored, backup: source);
        if (clipboard?.ProfileDirectory != restored || clipboard.CapturePaused != copiedPause)
            throw new InvalidOperationException("The Clipboard profile restore did not open the copied settings.");

        string candidate = Path.Combine(scratch, "failed");
        var open = openClipboard!;
        var expected = new IOException("Simulated Clipboard profile reopen failure.");
        openClipboard = directory => directory == candidate ? Task.FromException<ClipboardSession>(expected) : open(directory);
        try { await SwitchClipboardProfileAsync(clipboard, candidate, backup: null); }
        catch (IOException error) when (ReferenceEquals(error, expected)) { }
        finally { openClipboard = open; }
        string selection = File.ReadAllText(Path.Combine(scratch, "clipboard", "profile-path.txt"));
        if (clipboard?.ProfileDirectory != restored || selection != restored || clipboard.CapturePaused != copiedPause ||
            !File.Exists(Path.Combine(candidate, "clipboard.db")))
            throw new InvalidOperationException("The Clipboard profile switch did not recover the prior selection.");
        settings?.Report("");
    }

    private static void VerifyStartMenuBackup(string scratch)
    {
        string source = Path.Combine(scratch, "source"), restored = Path.Combine(scratch, "restored");
        string path = Path.Combine(scratch, "test.tilestartbackup");
        new AppearancePreferencesStore(source).Save(new() { ThemeStyle = AppThemeStyle.Windows10, TakeoverEnabled = false });
        new TileLayoutStore(source).Save(new()
        {
            Groups = [new() { Name = "Fixture", Tiles = [new() { Name = "Pinned", LaunchTarget = "shell:AppsFolder" }] }]
        });
        var writer = new TileStartBackupService(source);
        var components = BackupComponents.Layout | BackupComponents.Preferences;
        writer.Create(path, components);
        if (writer.Inspect(path).Components != components)
            throw new InvalidDataException("The WinUI backup manifest does not preserve the selected components.");
        new TileStartBackupService(restored).Restore(path, components);
        if (new AppearancePreferencesStore(restored).Load() is not { ThemeStyle: AppThemeStyle.Windows10, TakeoverEnabled: false } ||
            new TileLayoutStore(restored).Load()?.Groups.Single().Tiles.Single().Name != "Pinned")
            throw new InvalidDataException("The WinUI Start Menu archive did not preserve appearance and tile records.");
    }

    private sealed class SmokeLease : IDisposable
    {
        public static readonly SmokeLease Instance = new();
        public void Dispose() { }
    }

    private async Task StopAsync(int exitCode)
    {
        if (closing) return;
        closing = true;
        input?.Close();
        screenshotShortcut?.Dispose();
        screenshotSilentFullscreenShortcut?.Dispose();
        screenshotRecordShortcut?.Dispose();
        startMenuGesture?.Dispose();
        lifetime.Cancel();
        try
        {
            try
            {
                try { if (yanzi != null) await yanzi.DisposeAsync(); }
                finally { await CloseClipboardAsync(); }
            }
            finally
            {
                try { if (startMenu != null) await startMenu.DisposeAsync(); }
                finally
                {
                    try { if (screenshots != null) await screenshots.ShutdownAsync(); }
                    finally { if (runner != null) await runner.DisposeAsync(); }
                }
            }
        }
        finally
        {
            windows?.CloseAll();
            Environment.ExitCode = exitCode;
            Exit();
        }
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(nint window);
}
