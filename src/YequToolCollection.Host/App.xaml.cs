using System.Drawing;
using System.IO;
using System.Windows;
using YequToolCollection.Contracts;
using YequToolCollection.Features.Clipboard;
using YequToolCollection.Features.Screenshot;
using YequToolCollection.Features.StartMenu;
using YequToolCollection.UI;
using YequToolCollection.Windows;
using Forms = System.Windows.Forms;

namespace YequToolCollection.Host;

public partial class App : Application, IHostLifecycle, ISettingsNavigator
{
    private readonly ModuleRegistry modules = new();
    private readonly WindowManager windows = new();
    private SingleInstance? instance;
    private ThemeAndLocalizationService presentation = null!;
    private MessageOnlyWindow? messages;
    private BroadcastWatcherWindow? broadcasts;
    private UnifiedHotkeyManager? hotkeys;
    private UnifiedKeyboardArbitrator? keyboard;
    private ForegroundTargetTracker? foreground;
    private ActivationServer? activation, legacy;
    private Forms.NotifyIcon? tray;
    private Forms.ContextMenuStrip? menu;
    private Icon? icon;
    private string? profile;
    private HostPreferences prefs = new();
    private bool closing;
    private volatile bool startMenuRunning;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        LaunchOptions? options = null;
        try
        {
            options = LaunchOptions.Parse(e.Args, Environment.ProcessPath);
            if (options.Uninstall || options.Request.Kind != "Shutdown")
            {
                using var startup = SelfInstaller.CreateStartupMutex();
                await SelfInstaller.EnterStartupMutexAsync(startup);
                try
                {
                    if (await new SelfInstaller(options).HandleAsync()) { Shutdown(); return; }
                    instance = new SingleInstance();
                }
                finally { startup.ReleaseMutex(); }
            }
            else instance = new SingleInstance();
            if (!instance.IsPrimary)
            {
                var sent = await ActivationServer.SendAsync(instance.PipeName, options.Request, TimeSpan.FromSeconds(2));
                Shutdown(sent ? 0 : 2);
                return;
            }
            if (options.Request.Kind == "Shutdown") { Shutdown(); return; }
            profile = options.Profile;
            Directory.CreateDirectory(profile);
            prefs = HostPreferences.Load(profile);
            presentation = new(Resources);
            presentation.Apply(prefs.Theme, prefs.Language);
            messages = new(Dispatcher);
            broadcasts = new(Dispatcher);
            hotkeys = new(messages);
            keyboard = new();
            foreground = new();
            var context = new ModuleContext(profile, presentation, presentation, hotkeys, keyboard,
                foreground, windows, this, this, messages);

            foreach (var module in BuiltInModules.Create()) modules.Register(module);
            await modules.StartAsync(context);
            startMenuRunning = modules.IsRunning("startmenu");
            activation = new(instance.PipeName, QueueActivation);
            if (modules.Modules.Any(module => module.Id.Equals("startmenu", StringComparison.OrdinalIgnoreCase)))
                legacy = ActivationServer.TryStartLegacy("TileStart.Host", QueueActivation, () => startMenuRunning);
            CreateTray();
            if (!options.Background || options.Request.Kind == "ActivateModule") await HandleAsync(options.Request);
        }
        catch (Exception ex)
        {
            Log(ex);
            if (profile == null && options?.Quiet != true && !e.Args.Contains("--quiet"))
                MessageBox.Show(ex.Message, SelfInstaller.Product, MessageBoxButton.OK, MessageBoxImage.Error);
            await CloseHostAsync(1);
        }
    }

    private void QueueActivation(ActivationRequest request) =>
        Dispatcher.InvokeAsync(() => RunCommand(() => HandleAsync(request)));

    private async Task HandleAsync(ActivationRequest request)
    {
        if (closing) return;
        switch (request.Kind)
        {
            case "Shutdown": RequestShutdown(); break;
            case "OpenSettings": Open(request.Command ?? "general"); break;
            case "ActivateModule": await modules.ActivateAsync(new(request.ModuleId!, request.Command!)); break;
        }
    }

    public void Open(string sectionId = "general")
    {
        if (closing) return;
        var window = (SettingsWindow)windows.Show("host.settings", () =>
            new SettingsWindow(presentation, prefs, Save, modules.Modules.OfType<ISettingsPageProvider>()));
        window.SelectSection(sectionId);
    }

    private void Save(HostPreferences next, StartupMode? startup)
    {
        next.Save(profile!);
        try
        {
            if (startup.HasValue) Autostart.Change(startup.Value, profile!);
        }
        catch
        {
            prefs.Save(profile!);
            throw;
        }
        prefs = next;
        presentation.Apply(next.Theme, next.Language);
    }

    private void CreateTray()
    {
        using var stream = GetResourceStream(new Uri("/YequToolCollection;component/Assets/app.ico", UriKind.Relative)).Stream;
        using var sourceIcon = new Icon(stream);
        icon = (Icon)sourceIcon.Clone();
        menu = new Forms.ContextMenuStrip();
        PopulateMenu();
        menu.Opening += (_, _) => PopulateMenu();
        tray = new Forms.NotifyIcon { Icon = icon, Text = "YequToolCollection", ContextMenuStrip = menu, Visible = true };
        tray.DoubleClick += (_, _) => Open();
        broadcasts!.TaskbarRestored += RestoreTray;
    }

    private void RestoreTray()
    {
        if (closing || tray == null) return;
        tray.Visible = false;
        tray.Visible = true;
    }

    private void PopulateMenu()
    {
        if (menu == null) return;
        while (menu.Items.Count > 0) menu.Items[0].Dispose();
        string T(string key) => presentation.Text(key);
        void Item(string text, Func<Task> action, bool enabled = true, bool check = false)
        {
            var item = new Forms.ToolStripMenuItem(text) { Enabled = enabled, Checked = check };
            item.Click += (_, _) => RunCommand(action);
            menu.Items.Add(item);
        }
        Item(T("History"), () => modules.ActivateAsync(new("clipboard", "open")), modules.IsRunning("clipboard"));
        Item(T("StartMenu"), () => modules.ActivateAsync(new("startmenu", "open")), modules.IsRunning("startmenu"));
        foreach (var module in modules.Modules)
        {
            var paused = !modules.IsRunning(module.Id);
            Item(string.Format(T("PauseModule"), module.DisplayName), async () =>
            {
                await modules.SetPausedAsync(module.Id, !paused);
                startMenuRunning = modules.IsRunning("startmenu");
            }, check: paused);
            if (module is ITrayMenuContribution contributor)
            {
                foreach (var item in contributor.GetTrayActions())
                    Item(item.Label, () => modules.ActivateAsync(item.Command), item.Enabled && modules.IsRunning(item.Command.ModuleId), item.Checked);
            }
        }
        menu.Items.Add(new Forms.ToolStripSeparator());
        Item(T("Settings"), () => { Open(); return Task.CompletedTask; });
        Item(T("AboutLicenses"), () => { Open("about"); return Task.CompletedTask; });
        Item(T("Exit"), () => CloseHostAsync(0));
    }

    private async void RunCommand(Func<Task> action)
    {
        try { if (!closing) await action(); }
        catch (Exception ex)
        {
            Log(ex);
            if (!closing)
            {
                Open();
                Windows.OfType<SettingsWindow>().First().Report(ex.Message);
            }
        }
    }

    private void Log(Exception error)
    {
        System.Diagnostics.Trace.WriteLine(error);
        if (profile == null) return;
        try { File.AppendAllText(Path.Combine(profile, "host-errors.log"), $"{DateTimeOffset.Now:u} {error}\n"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void RequestShutdown() => Dispatcher.InvokeAsync(() => RunCommand(() => CloseHostAsync(0)));

    private async Task CloseHostAsync(int code)
    {
        if (closing) return;
        closing = true;
        startMenuRunning = false;
        try
        {
            if (legacy != null) await legacy.DisposeAsync();
            if (activation != null) await activation.DisposeAsync();
        }
        catch (Exception ex) { Log(ex); code = 1; }
        try { await modules.DisposeAsync(); }
        catch (Exception ex) { Log(ex); code = 1; }
        Shutdown(code);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        tray?.Dispose();
        menu?.Dispose();
        icon?.Dispose();
        foreground?.Dispose();
        keyboard?.Dispose();
        hotkeys?.Dispose();
        broadcasts?.Dispose();
        messages?.Dispose();
        presentation?.Dispose();
        instance?.Dispose();
        base.OnExit(e);
    }
}

internal static class BuiltInModules
{
    public static IEnumerable<IUtilityModule> Create() => [new ClipboardModule(), new StartMenuModule(), new ScreenshotModule()];
}
