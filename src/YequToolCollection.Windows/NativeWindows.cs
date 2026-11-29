using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;
using YequToolCollection.Contracts;

namespace YequToolCollection.Windows;

public sealed class MessageOnlyWindow : IDisposable, IClipboardNotifications
{
    private readonly HwndSource source;
    private Action? updated;
    public nint Handle => source.Handle;
    internal event Action<int>? HotkeyPressed;

    public MessageOnlyWindow(Dispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        source = new(new HwndSourceParameters("YequToolCollection.Messages") { ParentWindow = -3, WindowStyle = 0 });
        source.AddHook(OnMessage);
    }

    public event Action? Updated
    {
        add
        {
            source.Dispatcher.VerifyAccess();
            if (value == null) return;
            if (updated == null && !AddClipboardFormatListener(Handle)) throw new Win32Exception();
            updated += value;
        }
        remove
        {
            source.Dispatcher.VerifyAccess();
            updated -= value;
            if (updated == null) RemoveClipboardFormatListener(Handle);
        }
    }

    private nint OnMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == 0x0312) HotkeyPressed?.Invoke((int)wParam);
        if (msg == 0x031D) updated?.Invoke();
        return 0;
    }

    public void Dispose()
    {
        if (updated != null) RemoveClipboardFormatListener(Handle);
        source.Dispose();
    }

    [DllImport("user32", SetLastError = true)] private static extern bool AddClipboardFormatListener(nint hwnd);
    [DllImport("user32")] private static extern bool RemoveClipboardFormatListener(nint hwnd);
}

public sealed class BroadcastWatcherWindow : IDisposable
{
    private readonly uint taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HwndSource source;
    public event Action? TaskbarRestored;

    public BroadcastWatcherWindow(Dispatcher dispatcher)
    {
        dispatcher.VerifyAccess();
        if (taskbarCreated == 0) throw new Win32Exception();
        source = new(new HwndSourceParameters("YequToolCollection.Broadcast") { WindowStyle = unchecked((int)0x80000000),
            ExtendedWindowStyle = 0x80, Width = 0, Height = 0 });
        source.AddHook(OnMessage);
    }

    private nint OnMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == taskbarCreated) source.Dispatcher.InvokeAsync(() => TaskbarRestored?.Invoke());
        return 0;
    }

    public void Dispose() => source.Dispose();
    [DllImport("user32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string name);
}

internal sealed class Lease(Action release) : IDisposable
{
    private Action? release = release;
    public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
}
