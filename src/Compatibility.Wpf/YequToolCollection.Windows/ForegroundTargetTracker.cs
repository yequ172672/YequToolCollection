using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Threading;
using YequToolCollection.Contracts;

namespace YequToolCollection.Windows;

public sealed class ForegroundTargetTracker : IForegroundTargetService, IDisposable
{
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly HashSet<nint> editable = [];
    private readonly Dictionary<Guid, FrameworkElement> wpfEditors = [];
    private readonly WinEvent callback;
    private readonly bool trackExternal;
    private nint hook;
    private ForegroundTarget? last;
    private const uint Foreground = 3;

    public ForegroundTargetTracker() : this(true) { }

    public ForegroundTargetTracker(bool trackExternal)
    {
        this.trackExternal = trackExternal;
        callback = (_, _, hwnd, _, _, _, _) => Observe(hwnd);
        if (!trackExternal) return;
        hook = SetWinEventHook(Foreground, Foreground, 0, callback, 0, 0, 0);
        if (hook == 0) throw new Win32Exception();
        Observe(GetForegroundWindow());
    }

    private void Observe(nint hwnd)
    {
        if (hwnd == 0 || GetWindowThreadProcessId(hwnd, out uint pid) == 0) return;
        if (pid != Environment.ProcessId) last = new(hwnd, pid);
    }

    public ForegroundTarget? Freeze()
    {
        dispatcher.VerifyAccess();
        var current = GetForegroundWindow();
        if (trackExternal) Observe(current);
        if (GetWindowThreadProcessId(current, out uint pid) != 0 && pid == Environment.ProcessId)
        {
            foreach (var (id, editor) in wpfEditors)
                if (editor.IsKeyboardFocusWithin && EditorHandle(editor) == current)
                    return new(current, pid, id);
            var focus = GetFocus();
            if (editable.Contains(focus) && (focus == current || IsChild(current, focus))) return new(focus, pid);
        }
        return last is { } target && IsValid(target) ? target : null;
    }

    public bool IsValid(ForegroundTarget target)
    {
        dispatcher.VerifyAccess();
        if (!IsWindow(target.Handle) || GetWindowThreadProcessId(target.Handle, out uint pid) == 0 ||
            pid != target.ProcessId) return false;
        if (pid != Environment.ProcessId) return true;
        if (target.EditorId == Guid.Empty) return editable.Contains(target.Handle);
        if (!wpfEditors.TryGetValue(target.EditorId, out var editor) || EditorHandle(editor) != target.Handle)
            return false;
        var logicalFocus = FocusManager.GetFocusedElement(FocusManager.GetFocusScope(editor));
        return editor.IsKeyboardFocusWithin || ReferenceEquals(logicalFocus, editor) ||
            logicalFocus is System.Windows.Media.Visual child && editor.IsAncestorOf(child);
    }

    private static nint EditorHandle(FrameworkElement editor) =>
        (PresentationSource.FromVisual(editor) as HwndSource)?.Handle ?? 0;

    public IDisposable RegisterInternalEditable(FrameworkElement editor)
    {
        dispatcher.VerifyAccess();
        ArgumentNullException.ThrowIfNull(editor);
        if (editor.Dispatcher != dispatcher) throw new ArgumentException("Expected a host dispatcher editor.", nameof(editor));
        var id = Guid.NewGuid();
        wpfEditors.Add(id, editor);
        return new Lease(() => wpfEditors.Remove(id));
    }

    public IDisposable RegisterInternalEditable(nint handle)
    {
        dispatcher.VerifyAccess();
        if (GetWindowThreadProcessId(handle, out uint pid) == 0 || pid != Environment.ProcessId)
            throw new ArgumentException("Expected a live host-owned editor HWND.", nameof(handle));
        if (!editable.Add(handle)) throw new InvalidOperationException("Editor already registered.");
        return new Lease(() => editable.Remove(handle));
    }

    public void Dispose()
    {
        if (hook != 0) UnhookWinEvent(hook);
        hook = 0;
        editable.Clear();
        wpfEditors.Clear();
        last = null;
    }

    private delegate void WinEvent(nint hook, uint type, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32", SetLastError = true)] private static extern nint SetWinEventHook(uint min, uint max,
        nint module, WinEvent callback, uint processId, uint threadId, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetFocus();
    [DllImport("user32")] private static extern bool IsChild(nint parent, nint child);
    [DllImport("user32")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
}
