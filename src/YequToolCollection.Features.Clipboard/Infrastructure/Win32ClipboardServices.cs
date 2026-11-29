using System.Windows.Threading;
using YequToolCollection.Contracts;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

/// <summary>Connects profile services and the clipboard STA to the host dispatcher.</summary>
internal sealed class Win32ClipboardServices : IAsyncDisposable
{
    private readonly IClipboardNotifications notifications;
    private bool disposed;

    public Win32ClipboardServices(TierStorage profile, ModuleContext context, Dispatcher dispatcher, AppSettings settings)
    {
        notifications = context.ClipboardNotifications;
        var clock = new SystemClock();
        Foreground = new(context.Foreground);
        Hotkeys = new(context);
        Clipboard = new();
        Sound = new();
        SessionHistory = new(profile.Settings, clock);
        var echoes = new ClipboardEchoGuard(clock);
        Capture = new(Clipboard, profile.History, profile.Settings, clock, SessionHistory, echoes: echoes, sound: Sound)
        {
            IsPaused = settings.Enabled("clipboardplus.capture_paused")
        };
        PasteDispatcher = new(dispatcher, Foreground);
        PasteQueue = new(profile.History, profile.Settings, Clipboard,
            new Win32PastePayloadResolver(profile.Attachments), PasteDispatcher, SessionHistory, echoes, Sound);
        ItemShortcuts = new(profile.History, SessionHistory, Hotkeys, PasteQueue, Foreground, dispatcher);
        notifications.Updated += OnClipboardUpdated;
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
        notifications.Updated -= OnClipboardUpdated;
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
