using System.Diagnostics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Contracts.Core;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Features.Yanzi.Commands;
using YequToolCollection.Features.Yanzi.Extensions;
using YequToolCollection.Features.Yanzi.Menus;
using YequToolCollection.Features.Yanzi.Search;
using YequToolCollection.Features.Yanzi.Settings;
using YequToolCollection.Windows.Ipc;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed class YanziModule : IUtilityModule
{
    private readonly RunnerClient runner;
    private readonly Func<InputConfiguration, CancellationToken, Task>? publishInput;
    private readonly SearchPipeline search;
    private readonly Func<(Window Owner, YanziSettingsPage Page)>? openHostSettings;
    private readonly Func<string, string, bool>? launchApplication;
    private readonly HashSet<Window> windows = [];
    private DispatcherQueue dispatcher = null!;
    private ModuleContext context = null!;
    private YanziSettingsStore store = null!;
    private YanziText text = null!;
    private ExtensionCatalog catalog = null!;
    private ExtensionImporter importer = null!;
    private LocalActionDispatcher actions = null!;
    private YanziSettings settings = new YanziSettings().Normalize();
    private ExtensionCatalogSnapshot extensions = new([], []);
    private CancellationTokenSource? lifetime;
    private GestureOverlay? overlay;
    private LauncherWindow? launcher;
    private QuickPanelWindow? panelWindow;
    private RadialMenuWindow? radialWindow;
    private bool launcherOpening;
    private Window? settingsWindow;
    private bool inputError;
    private readonly SemaphoreSlim inputUpdate = new(1);

    public YanziModule(RunnerClient runner, Func<InputConfiguration, CancellationToken, Task>? publishInput = null,
        IApplicationCatalog? applications = null, IFileSearchProvider? files = null, string? scriptWorkerPath = null,
        Func<(Window Owner, YanziSettingsPage Page)>? openHostSettings = null, Func<string, string, bool>? launchApplication = null)
    {
        this.runner = runner;
        this.publishInput = publishInput;
        this.openHostSettings = openHostSettings;
        this.launchApplication = launchApplication;
        search = new(applications ?? new DesktopApplicationCatalog(), files ?? new DesktopFileSearch(() => settings));
        ScriptWorkerPath = scriptWorkerPath ?? Path.Combine(AppContext.BaseDirectory, "YequToolCollection.Yanzi.ScriptHost.exe");
    }

    public string Id => "yanzi";
    public string DisplayName => "Yanzi";
    public string ScriptWorkerPath { get; }

    public async Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        dispatcher = DispatcherQueue.GetForCurrentThread()
            ?? throw new InvalidOperationException("Initialize Yanzi on the WinUI dispatcher.");
        this.context = context with { ProfileDirectory = Path.GetFullPath(context.ProfileDirectory) };
        text = new(this.context.ProfileDirectory);
        store = new(this.context.ProfileDirectory);
        catalog = new(this.context.ProfileDirectory);
        importer = new(this.context.ProfileDirectory);
        actions = new(this.context.ProfileDirectory, new ScriptWorkerClient(ScriptWorkerPath));
        settings = await store.LoadAsync(cancellationToken);
        await RefreshExtensionsAsync(cancellationToken);
    }

    public Task StartAsync(CancellationToken cancellationToken) => OnUiAsync(async () =>
    {
        if (lifetime is not null)
            return;

        lifetime = new();
        runner.Notification += OnNotification;
        runner.GestureStarted += OnGestureStarted;
        runner.GestureEnded += OnGestureEnded;
        runner.Disconnected += OnDisconnected;
        try
        {
            await PublishAsync(GetInputConfiguration(settings), cancellationToken);
            inputError = false;
        }
        catch (Exception error) when (error is InvalidOperationException or InvalidDataException or YanziInput.ShortcutException)
        {
            // Runner applies input.replace atomically. Keep tray and settings available
            // so a shortcut occupied by another program can be changed in the host.
            inputError = true;
            Trace.TraceWarning(error.ToString());
        }
        catch
        {
            Detach();
            throw;
        }
    });

    public Task ActivateAsync(string command, CancellationToken cancellationToken) =>
        OnUiAsync(() => ActivateCoreAsync(command, null, cancellationToken));

    public Task StopAsync(CancellationToken cancellationToken) => OnUiAsync(async () =>
    {
        if (lifetime is null)
            return;

        Detach();
        await inputUpdate.WaitAsync(CancellationToken.None);
        try
        {
            await PublishAsync(new([], [], MouseHold: new(Enabled: false)), cancellationToken);
        }
        finally
        {
            inputUpdate.Release();
            CloseOverlay();
            foreach (var window in windows.ToArray())
                window.Close();
        }
    });

    public async ValueTask DisposeAsync()
    {
        if (dispatcher is not null)
            await StopAsync(CancellationToken.None);
    }

    public static InputConfiguration GetInputConfiguration(YanziSettings settings) => YanziInput.Create(settings);

    private Task PublishAsync(InputConfiguration configuration, CancellationToken token) => publishInput is not null
        ? publishInput(configuration, token)
        : context.Runner.ReplaceInputAsync(configuration, token);

    private void Detach()
    {
        runner.Notification -= OnNotification;
        runner.GestureStarted -= OnGestureStarted;
        runner.GestureEnded -= OnGestureEnded;
        runner.Disconnected -= OnDisconnected;
        var previous = lifetime;
        lifetime = null;
        previous?.Cancel();
        previous?.Dispose();
    }

    private void OnNotification(Envelope message)
    {
        if (message.Type != "input.triggered")
            return;
        var input = message.ReadPayload<InputTriggered>();
        var command = input.Id switch { YanziInput.LauncherId => "open", YanziInput.PanelId => "panel", _ => null };
        if (command is not null)
            Enqueue(token => ActivateCoreAsync(command, input.Target, token));
    }

    private void OnGestureStarted(GestureStarted gesture) => Enqueue(token => ShowGestureAsync(gesture, token));

    private void OnGestureEnded(GestureEnded gesture) => Enqueue(_ =>
    {
        if (overlay is not { } active || active.Generation != gesture.Generation)
            return Task.CompletedTask;

        overlay = null;
        if (gesture.Reason != "released")
            active.Window.Close();
        else if (active.Window is RadialMenuWindow radial)
            radial.Release(gesture.Point);
        else
            active.Window.Activate();

        return Task.CompletedTask;
    });

    private void OnDisconnected() => Enqueue(_ =>
    {
        CloseOverlay();
        return Task.CompletedTask;
    });

    private async Task ShowGestureAsync(GestureStarted gesture, CancellationToken token)
    {
        text.RefreshPreferences();
        CloseOverlay();
        var owner = settings.RightHoldOwner;
        if (!settings.RightHoldEnabled || owner == "none")
        {
            await runner.DismissGestureAsync(new(gesture.Generation), token);
            return;
        }

        Window window;
        FrameworkElement surface;
        Action show;
        if (owner == "panel")
        {
            var panel = CreatePanel(gesture.Target);
            (window, surface, show) = (panel, panel.Surface, () => panel.ShowAt(gesture.Point, gesture: true));
        }
        else
        {
            var radial = CreateRadial(gesture.Target);
            (window, surface, show) = (radial, radial.Surface, () => radial.ShowAt(gesture.Point, gesture: true));
        }

        var active = new GestureOverlay(gesture.Generation, window);
        overlay = active;
        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object sender, RoutedEventArgs args) => loaded.TrySetResult();
        surface.Loaded += OnLoaded;
        window.Closed += (_, _) =>
        {
            loaded.TrySetCanceled();
            if (ReferenceEquals(overlay, active))
            {
                overlay = null;
                Enqueue(current => runner.DismissGestureAsync(new(active.Generation), current));
            }
        };

        try
        {
            show();
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(1), token);
            if (!ReferenceEquals(overlay, active))
                return;
            if (!window.AppWindow.IsVisible)
            {
                window.Close();
                return;
            }

            using var acknowledgement = CancellationTokenSource.CreateLinkedTokenSource(token);
            acknowledgement.CancelAfter(TimeSpan.FromSeconds(2));
            await runner.ShowGestureAsync(new(gesture.Generation), acknowledgement.Token);
        }
        catch (OperationCanceledException) when (!ReferenceEquals(overlay, active) || token.IsCancellationRequested) { }
        catch
        {
            if (ReferenceEquals(overlay, active))
                window.Close();
            throw;
        }
        finally { surface.Loaded -= OnLoaded; }
    }

    private void CloseOverlay()
    {
        var current = overlay;
        overlay = null;
        if (current is not null)
            current.Window.Close();
    }

    private async Task ActivateCoreAsync(string command, ForegroundTarget? target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (lifetime is null)
            throw new InvalidOperationException("Start Yanzi before activating it.");
        using var activation = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        token = activation.Token;
        text.RefreshPreferences();

        switch (command.Trim().ToLowerInvariant())
        {
            case "":
            case "open":
                await ShowLauncherAsync(target, token);
                break;
            case "panel":
                target ??= await context.Runner.FreezeForegroundAsync(token);
                token.ThrowIfCancellationRequested();
                CreatePanel(target).ShowAt(YanziWindowPlacement.Cursor, gesture: false);
                break;
            case "radial":
                target ??= await context.Runner.FreezeForegroundAsync(token);
                token.ThrowIfCancellationRequested();
                CreateRadial(target).ShowAt(YanziWindowPlacement.Cursor, gesture: false);
                break;
            case "settings":
                OpenSettingsPage();
                break;
            case "extensions":
                var (owner, page) = OpenSettingsPage();
                await ShowExtensionsAsync(owner, page);
                break;
            default:
                throw new ArgumentException($"Unknown Yanzi command '{command}'.", nameof(command));
        }
    }

    private async Task ShowLauncherAsync(ForegroundTarget? target, CancellationToken token)
    {
        if (launcher is not null)
        {
            launcher.Show();
            return;
        }
        if (launcherOpening)
            return;

        launcherOpening = true;
        try
        {
            target ??= await context.Runner.FreezeForegroundAsync(token);
            await RefreshExtensionsAsync(token);
            token.ThrowIfCancellationRequested();
            var window = Track(new LauncherWindow(text,
                (query, searchToken) => search.SearchAsync(query, Commands(), cancellationToken: searchToken),
                (result, raw) => ExecuteAsync(result, raw, "launcher", target),
                route => Enqueue(current => ActivateCoreAsync(route, target, current))));
            launcher = window;
            window.Closed += (_, _) => launcher = null;
            YanziWindowPlacement.Place(window, YanziWindowPlacement.Cursor, 720, 420);
            window.Show();
        }
        finally { launcherOpening = false; }
    }

    private RadialMenuWindow CreateRadial(ForegroundTarget? target)
    {
        var process = ProcessName(target);
        var preferred = settings.RadialPages.First(item => item.Id == settings.SelectedRadialPageId);
        var page = MatchesProcess(preferred.ContextProcessName, process) ? preferred :
            settings.RadialPages.FirstOrDefault(item => MatchesProcess(item.ContextProcessName, process)) ?? preferred;
        radialWindow?.Close();
        var window = Track(new RadialMenuWindow(text, page, settings.RadialPages, ExtensionTitle,
            id => RunMenu(id, "radial", target)));
        radialWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(radialWindow, window)) radialWindow = null; };
        return window;
    }

    private QuickPanelWindow CreatePanel(ForegroundTarget? target)
    {
        var process = ProcessName(target);
        var contextual = settings.QuickPanelContextGroups.Where(group => MatchesProcess(group.ContextProcessName, process)
            || string.IsNullOrWhiteSpace(group.ContextProcessName)).ToArray();
        var groups = contextual.Concat(settings.QuickPanelGlobalGroups).ToArray();
        var matching = contextual.Where(group => MatchesProcess(group.ContextProcessName, process)).ToArray();
        var selected = matching.FirstOrDefault(group => group.Id == settings.SelectedQuickPanelContextGroupId)
            ?? matching.FirstOrDefault()
            ?? settings.QuickPanelGlobalGroups.First(group => group.Id == settings.SelectedQuickPanelGlobalGroupId);
        panelWindow?.Close();
        var window = Track(new QuickPanelWindow(text, groups, selected, ExtensionTitle, id => RunMenu(id, "panel", target)));
        panelWindow = window;
        window.Closed += (_, _) => { if (ReferenceEquals(panelWindow, window)) panelWindow = null; };
        return window;
    }

    private static string? ProcessName(ForegroundTarget? target)
    {
        if (target is null)
            return null;
        try
        {
            using var process = Process.GetProcessById((int)target.ProcessId);
            return process.ProcessName;
        }
        catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static bool MatchesProcess(string? configured, string? process) =>
        !string.IsNullOrWhiteSpace(configured) && process is not null &&
        string.Equals(configured.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? configured[..^4] : configured,
            process, StringComparison.OrdinalIgnoreCase);

    private void RunMenu(string id, string source, ForegroundTarget? target) => Enqueue(async _ =>
    {
        if (FindExtension(id) is not { } extension)
            return;

        try
        {
            if (await ExecuteAsync(new(extension.Manifest.ToCommand(), 0), "", source, target) is { Length: > 0 } text)
                ShowMessage(extension.Manifest.Name, text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Trace.TraceError(exception.ToString());
            ShowMessage(extension.Manifest.Name, null, "ActionFailed");
        }
    });

    private Task<string?> ExecuteAsync(SearchResult result, string query, string source, ForegroundTarget? target)
    {
        if (result.Command.Kind == CommandKind.Application && launchApplication is not null)
        {
            if (result.Command.OpenTarget is not { Length: > 0 } targetPath ||
                !launchApplication(result.Command.Title, targetPath))
                throw new InvalidOperationException(text.Text("ActionFailed", result.Command.Title));
            return Task.FromResult<string?>(null);
        }
        return actions.ExecuteAsync(result, result.Command.Kind == CommandKind.Extension ? FindExtension(result.Command.Id) : null,
            query, source, token => SelectionContext.CaptureAsync(context.Runner, target, token),
            lifetime?.Token ?? new CancellationToken(canceled: true));
    }

    public YanziSettingsPage CreateSettingsPage(Window owner)
    {
        if (openHostSettings is not null)
            text.FollowHost(owner);
        var page = new YanziSettingsPage();
        if (openHostSettings is not null) page.UseHostApply();
        page.LoadSettings(text, owner, settings, Commands(), SaveSettingsAsync, () => ShowExtensionsAsync(owner, page));
        page.Loaded += (_, _) =>
        {
            if (inputError)
                page.ShowInputError();
        };
        return page;
    }

    private (Window, YanziSettingsPage) OpenSettingsPage()
    {
        if (openHostSettings is not null) return openHostSettings();
        if (settingsWindow is not null)
        {
            settingsWindow.Activate();
            return (settingsWindow, (YanziSettingsPage)settingsWindow.Content);
        }

        var window = Track(new Window { Title = text["YanziSettings"] });
        var page = CreateSettingsPage(window);
        text.Attach(page, () => window.Title = text["YanziSettings"]);
        window.Content = page;
        settingsWindow = window;
        window.Closed += (_, _) => settingsWindow = null;
        YanziWindowPlacement.Place(window, YanziWindowPlacement.Cursor, 670, 680);
        window.Activate();
        return (window, page);
    }

    private bool editingExtensions;

    private async Task ShowExtensionsAsync(Window owner, YanziSettingsPage page)
    {
        if (editingExtensions)
            return;

        editingExtensions = true;
        try
        {
            var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object sender, RoutedEventArgs args) => ready.TrySetResult();
            page.Loaded += OnLoaded;
            try
            {
                if (page.XamlRoot is null)
                    await ready.Task.WaitAsync(TimeSpan.FromSeconds(3), lifetime!.Token);
            }
            finally { page.Loaded -= OnLoaded; }

            var token = lifetime?.Token ?? new CancellationToken(canceled: true);
            var snapshot = await RefreshExtensionsAsync(token);
            token.ThrowIfCancellationRequested();
            var dialog = new ExtensionEditorDialog(text, importer, snapshot,
                async () =>
                {
                    var refreshed = await RefreshExtensionsAsync(token);
                    page.SetCommands(Commands());
                    return refreshed;
                },
                WinRT.Interop.WindowNative.GetWindowHandle(owner), token) { XamlRoot = page.XamlRoot };
            using var closeOnStop = token.Register(() => dispatcher.TryEnqueue(dialog.Hide));
            await dialog.ShowAsync();
        }
        finally { editingExtensions = false; }
    }

    private async Task SaveSettingsAsync(YanziSettings updated)
    {
        var token = lifetime?.Token ?? new CancellationToken(true);
        var normalized = updated.Normalize();
        var input = GetInputConfiguration(normalized);
        await inputUpdate.WaitAsync(token);
        try
        {
            try { await PublishAsync(input, token); }
            catch (Exception error) when (error is InvalidOperationException or InvalidDataException or IOException)
            {
                throw new InputRegistrationException(error);
            }

            try
            {
                await store.SaveAsync(normalized, token);
                settings = normalized;
                inputError = false;
            }
            catch
            {
                if (!token.IsCancellationRequested)
                    await PublishAsync(inputError ? new([], [], MouseHold: new(Enabled: false)) :
                        GetInputConfiguration(settings), token);
                throw;
            }
        }
        finally { inputUpdate.Release(); }
    }

    private async Task<ExtensionCatalogSnapshot> RefreshExtensionsAsync(CancellationToken token) =>
        extensions = await catalog.LoadAsync(token);

    private CommandDescriptor[] Commands() => extensions.Extensions.Where(extension => extension.Manifest.Enabled)
        .Select(extension => extension.Manifest.ToCommand()).ToArray();

    private LocalExtension? FindExtension(string id) => extensions.Extensions.FirstOrDefault(extension =>
        extension.Manifest.Enabled && string.Equals(extension.Manifest.Id, id, StringComparison.OrdinalIgnoreCase));

    private string? ExtensionTitle(string id) => FindExtension(id)?.Manifest.Name;

    private void ShowMessage(string title, string? output, string? resourceKey = null)
    {
        var contents = new TextBox
        {
            Text = output ?? "", IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(16), AcceptsReturn = true
        };
        text.Attach(contents, () =>
        {
            if (resourceKey is not null)
                contents.Text = text.Text(resourceKey, title);
        });
        var window = Track(new Window { Title = title, Content = contents });
        YanziWindowPlacement.Place(window, YanziWindowPlacement.Cursor, 540, 320);
        window.Activate();
    }

    private T Track<T>(T window) where T : Window
    {
        windows.Add(window);
        window.Closed += (_, _) => windows.Remove(window);
        return window;
    }

    private void Enqueue(Func<CancellationToken, Task> action) => dispatcher.TryEnqueue(async () =>
    {
        if (lifetime is not { } current)
            return;
        var token = current.Token;
        try { await action(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception) { Trace.TraceError(exception.ToString()); }
    });

    private Task OnUiAsync(Func<Task> action)
    {
        if (dispatcher.HasThreadAccess)
            return action();

        var result = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!dispatcher.TryEnqueue(async () =>
        {
            try
            {
                await action();
                result.SetResult();
            }
            catch (OperationCanceledException exception) { result.SetCanceled(exception.CancellationToken); }
            catch (Exception exception) { result.SetException(exception); }
        }))
            result.SetException(new InvalidOperationException("The Yanzi dispatcher is closed."));
        return result.Task;
    }

    internal sealed class InputRegistrationException(Exception cause) : Exception(null, cause);

    private sealed record GestureOverlay(long Generation, Window Window);
}
