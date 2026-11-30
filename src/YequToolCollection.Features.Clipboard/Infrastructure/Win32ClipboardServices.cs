using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

/// <summary>Connects profile services and the clipboard STA to the host dispatcher.</summary>
internal sealed class Win32ClipboardServices : IAsyncDisposable
{
    private readonly Action<Action> unsubscribe;
    private bool disposed;

    public Win32ClipboardServices(TierStorage profile, HostPasteTargets foreground, HostHotkeys hotkeys,
        Action<Action> subscribe, Action<Action> unsubscribe, SynchronizationContext ui, AppSettings settings)
    {
        this.unsubscribe = unsubscribe;
        var clock = new SystemClock();
        Foreground = foreground;
        Hotkeys = hotkeys;
        Clipboard = new();
        Sound = new();
        SessionHistory = new(profile.Settings, clock);
        var echoes = new ClipboardEchoGuard(clock);
        Capture = new(Clipboard, profile.History, profile.Settings, clock, SessionHistory, echoes: echoes, sound: Sound)
        {
            IsPaused = settings.Enabled("clipboardplus.capture_paused")
        };
        PasteDispatcher = new(ui, Foreground);
        PasteQueue = new(profile.History, profile.Settings, Clipboard,
            new Win32PastePayloadResolver(profile.Attachments), PasteDispatcher, SessionHistory, echoes, Sound);
        ItemShortcuts = new(profile.History, SessionHistory, Hotkeys, PasteQueue, Foreground, ui);
        subscribe(OnClipboardUpdated);
    }

    public Win32ClipboardPort Clipboard { get; }
    public HostPasteTargets Foreground { get; }
    public HostHotkeys Hotkeys { get; }
    public Win32PasteDispatcher PasteDispatcher { get; }
    public Win32UiSound Sound { get; }
    public Win32ItemShortcuts ItemShortcuts { get; }
    public SessionClipboardHistory SessionHistory { get; }
    public CapturePipelineService Capture { get; }
    public PasteQueueService PasteQueue { get; }

    private void OnClipboardUpdated() => Capture.Enqueue(new(ClipboardOwnerWindow.GetClipboardSequenceNumber()));

    public void Disconnect()
    {
        unsubscribe(OnClipboardUpdated);
        Capture.IsPaused = true;
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed)
            return;
        disposed = true;
        Disconnect();
        try { await ItemShortcuts.DisposeAsync(); }
        finally
        {
            try { await Capture.DisposeAsync(); }
            finally
            {
                try { await Sound.DisposeAsync(); }
                finally { await Clipboard.DisposeAsync(); }
            }
        }
    }
}
