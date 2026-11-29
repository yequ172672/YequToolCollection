using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using YequToolCollection.Contracts;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard;

public sealed partial class ClipboardModule : IUtilityModule, ISettingsPageProvider, ITrayMenuContribution
{
    private readonly SemaphoreSlim lifecycle = new(1);
    private ModuleContext? context;
    private Dispatcher Dispatcher { get; set; } = null!;
    private bool exitRequested;
    private bool stopping;
    private bool clearing;
    private string stateDirectory = null!;
    private Task? pasteTask;
    private Task? pauseTask;
    private CancellationTokenSource? profileWork;
    private Task? retention;
    private readonly TierProfileLocator locator = new();
    private TierStorage? storage;
    private Win32ClipboardServices? services;
    private Presentation presentation = null!;
    private SettingsEffects? effects;
    private HistoryWindow? history;
    private HistoryWorkspace? workspace;
    private WeakReference<ContentControl>? settingsHost;
    private ClipboardSettingsPage? SettingsPage =>
        settingsHost?.TryGetTarget(out var host) == true ? host.Content as ClipboardSettingsPage : null;
    private readonly Dictionary<long, StickerWindow> stickers = [];
    private readonly HashSet<long> sensitiveStickers = [];
    private AppSettings settings = new();
    private PopupPlacement? placement;
    private PasteTarget? popupTarget;
    private string? pendingStatus;

    public string Id => "clipboard";
    public string DisplayName => Translate("Clipboard", "Clipboard");

    private string Translate(string key, string fallback) =>
        context?.Localization.Text(key) is { } value && value != key ? value : fallback;

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(exitRequested, this);
        if (this.context is not null)
            throw new InvalidOperationException("The clipboard module has already been initialized.");
        Dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
        this.context = context;
        stateDirectory = Path.GetFullPath(Path.Combine(context.ProfileDirectory, Id));
        presentation = new(context.Theme, context.Localization);
        return Task.CompletedTask;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        Dispatcher.VerifyAccess();
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(exitRequested, this);
            if (services is null)
                await OpenProfileAsync(cancellationToken);
        }
        finally { lifecycle.Release(); }
    }

    public Task ActivateAsync(string command, CancellationToken cancellationToken)
    {
        Dispatcher.VerifyAccess();
        cancellationToken.ThrowIfCancellationRequested();
        if (services is null || stopping || exitRequested)
            return Task.CompletedTask;
        return command.ToLowerInvariant() switch
        {
            "show" or "open" => InvokeHistoryAsync(),
            "toggle" => InvokeHistoryAsync(toggle: true),
            "search" => InvokeHistoryAsync(search: true),
            "toggle-capture" => ToggleCapture(),
            "settings" => OpenSettingsAsync(),
            _ => Task.CompletedTask
        };
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        if (context is null)
            return;
        Dispatcher.VerifyAccess();
        await lifecycle.WaitAsync(cancellationToken);
        try { await StopProfileAsync(); }
        finally { lifecycle.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        if (exitRequested)
            return;
        exitRequested = true;
        await StopAsync(CancellationToken.None);
    }

    public IEnumerable<SettingsSectionDescriptor> GetSettingsPages()
    {
        // Host builds a new descriptor for each settings window. Apply follows its own view.
        ContentControl? host = null;
        yield return new(Id, DisplayName, () =>
        {
            host = new ContentControl();
            settingsHost = new(host);
            RefreshSettingsPage();
            return host;
        }, token => host?.Content is ClipboardSettingsPage page ? page.ApplyAsync(token) : Task.CompletedTask)
        { TitleResourceKey = "Clipboard" };
    }

    public IEnumerable<TrayAction> GetTrayActions()
    {
        bool available = services is not null && !stopping && !exitRequested;
        bool paused = settings.Enabled(SettingsViewModel.Paused);
        yield return new(paused ? Translate("Resume", "Resume Capture") : Translate("Pause", "Pause Capture"),
            new(Id, "toggle-capture"), available && !clearing && pauseTask is not { IsCompleted: false } &&
            SettingsPage is not { IsOperating: true }, paused);
    }

    private string? ReadLocal(string name)
    {
        try { return File.ReadAllText(Path.Combine(stateDirectory, name)).Trim(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private void WriteLocal(string name, string value)
    {
        try
        {
            Directory.CreateDirectory(stateDirectory);
            File.WriteAllText(Path.Combine(stateDirectory, name), value);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError("Clipboard UI state write failed: {0}", error.GetType().Name);
        }
    }
}
