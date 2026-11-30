using System.ComponentModel;
using System.Runtime.InteropServices;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

/// <summary>Owns clipboard publications on the worker STA.</summary>
internal sealed class ClipboardOwnerWindow : IDisposable
{
    private const string ClassName = "YequToolCollection.ClipboardOwner";
    private const uint DispatchMessageId = 0x8000;
    private const uint StopMessageId = 0x8001;
    private static readonly WindowProc WindowProcedure = ProcessMessage;
    private static readonly Lazy<nint> ClassInstance = new(RegisterWindowClass);
    [ThreadStatic] private static ClipboardOwnerWindow? current;
    private readonly Queue<Action> callbacks = new();
    private readonly SynchronizationContext? previousContext = SynchronizationContext.Current;
    private int pending;
    private bool stopping;

    public ClipboardOwnerWindow()
    {
        Handle = CreateWindowEx(0, ClassName, null, 0, 0, 0, 0, 0, -3, 0, ClassInstance.Value, 0);
        if (Handle == 0) throw new Win32Exception();
        current = this;
        SynchronizationContext.SetSynchronizationContext(new WindowContext(this));
    }

    public nint Handle { get; }

    public void Run()
    {
        int result;
        while ((result = GetMessage(out var message, 0, 0, 0)) > 0)
        {
            TranslateMessage(in message);
            DispatchMessage(in message);
        }
        if (result < 0) throw new Win32Exception();
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> work, CancellationToken token)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (callbacks)
        {
            ObjectDisposedException.ThrowIf(stopping, this);
            Enqueue(Execute);
            pending++;
        }
        return completion.Task;

        async void Execute()
        {
            try
            {
                token.ThrowIfCancellationRequested();
                completion.TrySetResult(await work());
            }
            catch (OperationCanceledException error) { completion.TrySetCanceled(error.CancellationToken); }
            catch (Exception error) { completion.TrySetException(error); }
            finally
            {
                lock (callbacks)
                {
                    pending--;
                    ExitWhenDrained();
                }
            }
        }
    }

    public void Stop()
    {
        lock (callbacks)
        {
            if (stopping) return;
            stopping = true;
            if (!PostMessage(Handle, StopMessageId, 0, 0)) throw new Win32Exception();
        }
    }

    private void ExitWhenDrained()
    {
        if (stopping && pending == 0) PostQuitMessage(0);
    }

    private void Enqueue(Action callback)
    {
        lock (callbacks)
        {
            // Posting and queuing share the lock so the message cannot observe an empty queue.
            if (!PostMessage(Handle, DispatchMessageId, 0, 0)) throw new Win32Exception();
            callbacks.Enqueue(callback);
        }
    }

    private static nint ProcessMessage(nint handle, uint id, nuint wParam, nint lParam)
    {
        if (current is { } owner && handle == owner.Handle)
        {
            if (id == DispatchMessageId)
            {
                Action? callback;
                lock (owner.callbacks) owner.callbacks.TryDequeue(out callback);
                callback?.Invoke();
                return 0;
            }
            if (id == StopMessageId)
            {
                lock (owner.callbacks) owner.ExitWhenDrained();
                return 0;
            }
        }
        return DefWindowProc(handle, id, wParam, lParam);
    }

    private static nint RegisterWindowClass()
    {
        nint instance = GetModuleHandle(null);
        var definition = new WindowClass { Instance = instance, Procedure = WindowProcedure, ClassName = ClassName };
        if (RegisterClass(in definition) == 0) throw new Win32Exception();
        return instance;
    }

    public void Dispose()
    {
        SynchronizationContext.SetSynchronizationContext(previousContext);
        current = null;
        DestroyWindow(Handle);
    }

    private sealed class WindowContext(ClipboardOwnerWindow owner) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state) => owner.Enqueue(() => callback(state));
        public override SynchronizationContext CreateCopy() => this;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Style;
        public WindowProc Procedure;
        public int ClassExtra, WindowExtra;
        public nint Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        public nint Window;
        public uint Id;
        public nuint WParam;
        public nint LParam;
        public uint Time;
        public int X, Y;
        public uint Private;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint WindowProc(nint handle, uint message, nuint wParam, nint lParam);

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleW", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", EntryPoint = "RegisterClassW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClass(in WindowClass definition);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll", EntryPoint = "DefWindowProcW")]
    private static extern nint DefWindowProc(nint handle, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll", EntryPoint = "GetMessageW", SetLastError = true)]
    private static extern int GetMessage(out Message message, nint handle, uint first, uint last);
    [DllImport("user32.dll")]
    private static extern int TranslateMessage(in Message message);
    [DllImport("user32.dll", EntryPoint = "DispatchMessageW")]
    private static extern nint DispatchMessage(in Message message);
    [DllImport("user32.dll", EntryPoint = "PostMessageW", SetLastError = true)]
    private static extern bool PostMessage(nint handle, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint handle);

    [DllImport("user32.dll")]
    internal static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")]
    internal static extern nint GetClipboardOwner();
}
