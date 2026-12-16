using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using YequToolCollection.Contracts;

namespace YequToolCollection.Windows;

public sealed class UnifiedKeyboardArbitrator : IKeyboardArbitrator, IDisposable
{
    private readonly KeyboardGestureState state = new();
    private readonly Dictionary<ShellGesture, Action> bindings = [];
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly HookProc callback;
    private nint hook;
    private int recording;
    private bool disposed;

    public UnifiedKeyboardArbitrator() => callback = Filter;

    public IDisposable Bind(ShellGesture gesture, Action invoke)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        ArgumentNullException.ThrowIfNull(invoke);
        if (hook == 0)
        {
            hook = SetWindowsHookEx(13, callback, GetModuleHandle(null), 0);
            if (hook == 0) throw new Win32Exception();
            // Include keys held before the first registration, including Ctrl/Shift/Alt.
            for (int vk = 8; vk <= 254; vk++)
                if (vk is not (0x10 or 0x11 or 0x12) && GetAsyncKeyState(vk) < 0)
                    state.Process(vk, true, false, false, false, true);
        }
        bindings.Add(gesture, invoke);
        return new Lease(() => bindings.Remove(gesture));
    }

    public IDisposable SuspendForRecording()
    {
        dispatcher.VerifyAccess();
        recording++;
        state.CancelCandidate();
        return new Lease(() => recording--);
    }

    private nint Filter(int code, nint message, nint data)
    {
        if (code >= 0)
        {
            var key = Marshal.PtrToStructure<HookKey>(data);
            bool injected = (key.Flags & 0x10) != 0;
            if (!injected) state.Reconcile(vk => GetAsyncKeyState(vk) < 0);
            var decision = state.Process((int)key.Key, (key.Flags & 0x80) == 0, injected,
                bindings.ContainsKey(ShellGesture.BareWin), bindings.ContainsKey(ShellGesture.WinV), recording > 0);
            if (decision.MaskWinRelease && !SendMaskedRelease((ushort)key.Key))
                return CallNextHookEx(0, code, message, data);
            if (decision.Activate is { } gesture && bindings.TryGetValue(gesture, out var action))
                dispatcher.InvokeAsync(() => { if (bindings.GetValueOrDefault(gesture) == action) action(); });
            if (decision.Suppress) return 1;
        }
        return CallNextHookEx(0, code, message, data);
    }

    // Deliver a balanced Win-up after a neutral unassigned key so Explorer does not also open Start.
    private static bool SendMaskedRelease(ushort win)
    {
        Input[] sequence = [Key(0xe8, 0), Key(0xe8, 2), Key(win, 3)];
        return SendInput(3, sequence, Marshal.SizeOf<Input>()) == 3;
    }

    private static Input Key(ushort vk, uint flags) => new() { Type = 1,
        Data = new() { Keyboard = new() { Key = vk, Flags = flags } } };

    public void Dispose()
    {
        dispatcher.VerifyAccess();
        if (hook != 0) UnhookWindowsHookEx(hook);
        hook = 0;
        disposed = true;
        bindings.Clear();
    }

    [StructLayout(LayoutKind.Sequential)] private struct HookKey { public uint Key, Scan, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct Mouse { public int X, Y; public uint Data, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Explicit)] private struct Payload
    {
        [FieldOffset(0)] public Mouse Mouse;
        [FieldOffset(0)] public Keyboard Keyboard;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public Payload Data; }

    private delegate nint HookProc(int code, nint message, nint data);
    [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern nint SetWindowsHookEx(int id, HookProc callback, nint module, uint thread);
    [DllImport("user32")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] private static extern nint CallNextHookEx(nint hook, int code, nint message, nint data);
    [DllImport("user32")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32")] private static extern uint SendInput(uint count, Input[] inputs, int size);
}
