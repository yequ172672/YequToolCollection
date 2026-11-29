using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

/// <summary>Owns clipboard publications on the worker STA.</summary>
internal sealed class ClipboardOwnerWindow : IDisposable
{
    private readonly HwndSource source = new(new HwndSourceParameters("YequToolCollection.ClipboardOwner")
    {
        WindowStyle = unchecked((int)0x80000000), // WS_POPUP, hidden
        ExtendedWindowStyle = 0x08000080 // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
    });

    public nint Handle => source.Handle;
    public Dispatcher Dispatcher => source.Dispatcher;

    public void Dispose() => source.Dispose();

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    internal static extern nint GetClipboardOwner();
}
