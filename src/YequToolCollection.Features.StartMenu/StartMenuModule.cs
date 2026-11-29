using System.IO;
using System.Windows;
using System.Windows.Threading;
using YequToolCollection.Contracts;
using YequToolCollection.Features.StartMenu.Backup;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Settings;
using YequToolCollection.Features.StartMenu.Shell;
using YequToolCollection.Features.StartMenu.Themes;
using YequToolCollection.Features.StartMenu.Utilities;
using Application = System.Windows.Application;

namespace YequToolCollection.Features.StartMenu;

public sealed class StartMenuModule : IUtilityModule, ISettingsPageProvider, ITrayMenuContribution
{
    private const string ToggleCommand = "toggle";
    private const string PauseCommand = "pause-takeover";
    private const string SystemStartCommand = "system-start";
    private readonly SemaphoreSlim lifecycle = new(1, 1);
    private ModuleContext context = null!;
    private Dispatcher dispatcher = null!;
    private StartMenuPresentation presentation = null!;
    private string dataRoot = null!;
    private AppearancePreferencesStore appearanceStore = null!;
    private AppearancePreferences appearance = null!;
    private MainWindow? menu;
    private IShellIntegration? shell;
    private readonly Func<IShellIntegration> createShell;
    private readonly string? privatePipeName;
    private OpenRequestServer? server;
    private NativeStartPinWatcher? pins;
    private IDisposable? bareWin;
    private bool started;
    private bool disposed;

    public StartMenuModule() : this(() => new ShellIntegrationManager(), null) { }

    internal StartMenuModule(Func<IShellIntegration> createShell, string? privatePipeName)
    {
        this.createShell = createShell;
        this.privatePipeName = privatePipeName;
    }

    public string Id => "startmenu";
    public string DisplayName => "Start Menu";
    internal bool TakeoverEnabled => appearance.TakeoverEnabled;
    internal AppThemeStyle TileStyle => appearance.ThemeStyle;

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        this.context = context;
        dispatcher = Application.Current?.Dispatcher ?? Dispatcher.CurrentDispatcher;
        dataRoot = Path.Combine(context.ProfileDirectory, Id);
        appearanceStore = new(dataRoot);
        appearance = appearanceStore.Load();
        return DispatchAsync(() =>
        {
            presentation = new(context, dispatcher);
            return Task.CompletedTask;
        }, cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => SerializeAsync(async () =>
    {
        if (started) return;
        EnsureMenu();
        started = true;
        try
        {
            if (TakeoverEnabled) StartTakeover();
            if (privatePipeName is null)
                pins = new(dispatcher, SyncNativePinsAsync, NativeStartPinWatcher.WindowsSources());
        }
        catch
        {
            started = false;
            await StopTakeoverAsync();
            CloseMenu();
            throw;
        }
    }, cancellationToken);

    public Task ActivateAsync(string command, CancellationToken cancellationToken) => SerializeAsync(async () =>
    {
        if (!started) return;
        switch (command)
        {
            case "open":
                ShowMenu();
                break;
            case ToggleCommand:
                var window = EnsureMenu();
                if (window.IsVisible) window.HideMenu();
                else ShowMenu();
                break;
            case PauseCommand:
                await SetTakeoverCoreAsync(!TakeoverEnabled);
                break;
            case SystemStartCommand:
                menu?.HideMenu();
                await NativeStartMenu.OpenAsync();
                break;
        }
    }, cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) => SerializeAsync(async () =>
    {
        started = false;
        StopPinSync();
        try { await StopTakeoverAsync(); }
        finally { CloseMenu(); }
    }, cancellationToken);

    public IEnumerable<SettingsSectionDescriptor> GetSettingsPages()
    {
        StartMenuSettingsPage? settingsPage = null;
        yield return new(Id, presentation.Text("Title"), () => settingsPage ??= new(this, presentation),
            token => settingsPage?.ApplyAsync(token) ?? Task.CompletedTask);
        yield return new("startmenu.backup", presentation.Text("BackupTitle"), () =>
            new BackupRestorePage(this, presentation, new TileStartBackupService(dataRoot, TaskbarPinner.ShortcutRoot)));
    }

    public IEnumerable<TrayAction> GetTrayActions()
    {
        yield return new(presentation.Text("Toggle"), new(Id, ToggleCommand), started);
        yield return new(presentation.Text(TakeoverEnabled ? "PauseAction" : "Resume"), new(Id, PauseCommand),
            started, !TakeoverEnabled);
        yield return new(presentation.Text("SystemStart"), new(Id, SystemStartCommand), started);
    }

    internal Task ApplySettingsAsync(bool? enabled, AppThemeStyle? style) => SerializeAsync(async () =>
    {
        if (enabled is { } value) await SetTakeoverCoreAsync(value);
        if (style is not { } tileStyle || appearance.ThemeStyle == tileStyle) return;
        var updated = new AppearancePreferences { TakeoverEnabled = TakeoverEnabled, ThemeStyle = tileStyle };
        appearanceStore.Save(updated);
        appearance = updated;
        menu?.UpdateTileStyle(tileStyle);
    }, CancellationToken.None);

    internal async Task<Applications.NativeStartImportResult> ImportPinsAsync(CancellationToken token)
    {
        Applications.NativeStartImportResult result = default;
        await SerializeAsync(async () =>
        {
            try { result = await EnsureMenu().ImportNativeStartPinsAsync(token); }
            finally { if (!started) CloseMenu(); }
        }, token);
        return result;
    }

    internal Task CreateBackupAsync(TileStartBackupService backup, string path, BackupComponents components) =>
        SerializeAsync(() => Task.Run(() => backup.Create(path, components)), CancellationToken.None);

    internal Task RestoreAsync(TileStartBackupService backup, BackupRestoreRequest request) => SerializeAsync(async () =>
    {
        await StopTakeoverAsync();
        CloseMenu();
        try
        {
            await Task.Run(() => backup.Restore(request.ArchivePath, request.Components));
        }
        finally
        {
            appearance = appearanceStore.Load();
            if (started)
            {
                EnsureMenu();
                pins?.MarkDirty();
                if (TakeoverEnabled) StartTakeover();
            }
        }
    }, CancellationToken.None);

    private async Task SetTakeoverCoreAsync(bool enabled)
    {
        if (TakeoverEnabled == enabled) return;
        if (started)
        {
            if (enabled)
            {
                try { StartTakeover(); }
                catch
                {
                    await StopTakeoverAsync();
                    throw;
                }
            }
            else await StopTakeoverAsync();
        }

        var updated = new AppearancePreferences { TakeoverEnabled = enabled, ThemeStyle = TileStyle };
        try { appearanceStore.Save(updated); }
        catch
        {
            if (started)
            {
                if (enabled) await StopTakeoverAsync();
                else StartTakeover();
            }
            throw;
        }
        appearance = updated;
    }

    private async Task SyncNativePinsAsync(CancellationToken token)
    {
        if (started) await EnsureMenu().ImportNativeStartPinsAsync(token);
    }

    private void StopPinSync()
    {
        pins?.Dispose();
        pins = null;
    }

    private void ShowMenu()
    {
        EnsureMenu().ShowFromShell();
        pins?.RequestPending();
    }

    private MainWindow EnsureMenu() => menu ??= new(dataRoot, TileStyle, presentation, () => context.Settings.Open(Id));

    private void CloseMenu()
    {
        if (menu is not { } window) return;
        menu = null;
        window.AllowClose();
        window.Close();
    }

    private void StartTakeover()
    {
        server = privatePipeName is null
            ? new OpenRequestServer(HandleShellRequest, dispatcher)
            : new OpenRequestServer(HandleShellRequest, dispatcher, privatePipeName);
        server.Start();
        bareWin = context.Keyboard.Bind(ShellGesture.BareWin, () =>
        {
            if (started && TakeoverEnabled) ShowMenu();
        });
        shell = createShell();
        if (!shell.Start())
            DiagnosticLog.Write("Native Start button integration could not start.");
    }

    private void HandleShellRequest(HostRequest request)
    {
        if (!started || !TakeoverEnabled) return;
        var window = EnsureMenu();
        if (request.Kind == HostRequestKind.Open) ShowMenu();
        else window.HandleHostRequest(request);
    }

    private async Task StopTakeoverAsync()
    {
        bareWin?.Dispose();
        bareWin = null;
        var activeServer = server;
        server = null;
        try
        {
            if (activeServer is not null) await activeServer.StopAsync();
        }
        finally
        {
            if (shell is { } activeShell)
            {
                shell = null;
                await activeShell.DisposeAsync();
            }
        }
    }

    private Task DispatchAsync(Func<Task> action, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return dispatcher.CheckAccess() ? action() :
            dispatcher.InvokeAsync(action, DispatcherPriority.Normal, token).Task.Unwrap();
    }

    private async Task SerializeAsync(Func<Task> action, CancellationToken token)
    {
        await lifecycle.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await DispatchAsync(action, token);
        }
        finally { lifecycle.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (dispatcher is null) return;
        await lifecycle.WaitAsync();
        try
        {
            if (disposed) return;
            await DispatchAsync(async () =>
            {
                started = false;
                StopPinSync();
                try { await StopTakeoverAsync(); }
                finally
                {
                    CloseMenu();
                    presentation.Dispose();
                    disposed = true;
                }
            }, CancellationToken.None);
        }
        finally { lifecycle.Release(); }
    }
}
