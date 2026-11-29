using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using YequToolCollection.Contracts;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot;

// The workflow owns the selector, capture and editor session. The host calls the
// module on its dispatcher. Only one interactive selection may be active at a time.
public delegate Task ScreenshotWorkflow(CaptureRequest request, ScreenshotSettings settings, CancellationToken token);

public sealed class ScreenshotModule(ScreenshotWorkflow? workflow = null)
    : IUtilityModule, ISettingsPageProvider, ITrayMenuContribution
{
    private ModuleContext context = null!;
    private ScreenshotSettingsStore store = null!;
    private ScreenshotSettings settings = new();
    private IDisposable? hotkey;
    private CancellationTokenSource? lifetime;
    private Task active = Task.CompletedTask;
    private bool disposed;

    public string Id => "screenshot";
    public string DisplayName => context?.Localization.Text("Screenshot") ?? "Screenshot";

    public Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (this.context != null) throw new InvalidOperationException("Screenshot is already initialized.");
        this.context = context;
        store = new(context.ProfileDirectory);
        settings = store.Load();
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ObjectDisposedException.ThrowIf(disposed, this);
        if (lifetime != null) return Task.CompletedTask;
        try
        {
            var chord = new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Shift, 'A');
            hotkey = context.Hotkeys.RegisterBatch([new(chord, InvokeHotkey)]);
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            // Another application or module can own this chord. Tray and IPC remain available.
            Trace.TraceWarning("Screenshot shortcut unavailable: {0}", error.Message);
        }
        lifetime = new();
        return Task.CompletedTask;
    }

    private async void InvokeHotkey()
    {
        try { await ActivateAsync("capture-region", CancellationToken.None); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Trace.TraceError("Screenshot failed: {0}", error); }
    }

    public Task ActivateAsync(string command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CaptureMode? mode = command.ToLowerInvariant() switch
        {
            "open" or "capture-region" => CaptureMode.Region,
            "capture-fullscreen" => CaptureMode.CurrentMonitor,
            "capture-delayed" => CaptureMode.Delayed,
            "capture-scroll" => CaptureMode.Scrolling,
            _ => null
        };
        if (mode == null || lifetime == null || !active.IsCompleted) return Task.CompletedTask;
        if (workflow == null)
        {
            context.Settings.Open(Id);
            return Task.CompletedTask;
        }
        var request = new CaptureRequest(mode.Value, context.Foreground.Freeze(),
            mode == CaptureMode.Delayed ? TimeSpan.FromSeconds(settings.DelaySeconds) : TimeSpan.Zero);
        active = RunAsync(workflow, request, lifetime.Token, cancellationToken);
        return active;
    }

    private async Task RunAsync(ScreenshotWorkflow run, CaptureRequest request,
        CancellationToken session, CancellationToken caller)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session, caller);
        try { await run(request, settings, linked.Token); }
        catch (OperationCanceledException) when (session.IsCancellationRequested) { }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        using var session = lifetime;
        lifetime = null;
        hotkey?.Dispose();
        hotkey = null;
        session?.Cancel();
        try { await active; }
        finally { active = Task.CompletedTask; }
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        await StopAsync(CancellationToken.None);
    }

    public IEnumerable<TrayAction> GetTrayActions()
    {
        foreach (var (command, label) in new[] { ("capture-region", "ScreenshotRegion"),
            ("capture-fullscreen", "ScreenshotMonitor"), ("capture-delayed", "ScreenshotDelayed"),
            ("capture-scroll", "ScreenshotScroll") })
            yield return new(context.Localization.Text(label), new(Id, command), lifetime != null);
    }

    public IEnumerable<SettingsSectionDescriptor> GetSettingsPages()
    {
        ComboBox? delay = null;
        yield return new(Id, DisplayName, () =>
        {
            var panel = new StackPanel { Margin = new Thickness(12) };
            void Label(string key)
            {
                var label = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 4) };
                label.SetResourceReference(TextBlock.TextProperty, key);
                panel.Children.Add(label);
            }
            if (workflow == null) Label("ScreenshotPending");
            if (lifetime != null && hotkey == null) Label("ScreenshotHotkeyBusy");
            Label("ScreenshotDelaySeconds");
            delay = new ComboBox { ItemsSource = Enumerable.Range(0, 61), SelectedItem = settings.DelaySeconds,
                HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 80 };
            panel.Children.Add(delay);
            return panel;
        }, async token =>
        {
            if (delay?.SelectedItem is not int seconds) return;
            var updated = settings with { DelaySeconds = seconds };
            await store.SaveAsync(updated, token);
            settings = updated;
        }) { TitleResourceKey = "Screenshot" };
    }
}
