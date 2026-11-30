using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using YequToolCollection.Contracts;

namespace YequToolCollection.Windows;

public interface IHotkeyBackend
{
    bool Register(int id, Hotkey gesture);
    void Unregister(int id);
}

public sealed class UnifiedHotkeyManager : IHotkeyService, IDisposable
{
    private readonly IHotkeyBackend backend;
    private readonly Dictionary<int, HotkeyBinding> active = [];
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private readonly MessageOnlyWindow? window;
    private int nextId;
    private bool disposed;

    public UnifiedHotkeyManager(IHotkeyBackend backend) => this.backend = backend;
    public UnifiedHotkeyManager(MessageOnlyWindow window) : this(new NativeBackend(window.Handle))
    {
        this.window = window;
        window.HotkeyPressed += OnPressed;
    }

    public IDisposable RegisterBatch(IReadOnlyList<HotkeyBinding> bindings)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        var gestures = active.Values.Select(binding => binding.Gesture).ToHashSet();
        foreach (var binding in bindings)
        {
            ArgumentNullException.ThrowIfNull(binding.Invoke);
            if (!gestures.Add(binding.Gesture)) throw new InvalidOperationException($"Duplicate shortcut {binding.Gesture}.");
        }

        List<int> acquired = [];
        try
        {
            foreach (var binding in bindings)
            {
                int id = AllocateId();
                if (!backend.Register(id, binding.Gesture))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"Cannot register shortcut {binding.Gesture}.");
                acquired.Add(id);
                active.Add(id, binding);
            }
        }
        catch
        {
            Release(acquired);
            throw;
        }
        return new Lease(() => Release(acquired));
    }

    private int AllocateId()
    {
        for (int i = 0; i < 0xbfff; i++)
        {
            nextId = nextId % 0xbfff + 1;
            if (!active.ContainsKey(nextId)) return nextId;
        }
        throw new InvalidOperationException("Hotkey identifiers exhausted.");
    }

    private void OnPressed(int id)
    {
        dispatcher.InvokeAsync(() => { if (active.TryGetValue(id, out var binding)) binding.Invoke(); });
    }

    private void Release(IEnumerable<int> ids)
    {
        dispatcher.VerifyAccess();
        foreach (int id in ids.Reverse())
            if (active.Remove(id)) backend.Unregister(id);
    }

    public void Dispose()
    {
        if (disposed) return;
        if (window != null) window.HotkeyPressed -= OnPressed;
        Release(active.Keys.ToArray());
        disposed = true;
    }

    private sealed class NativeBackend(nint hwnd) : IHotkeyBackend
    {
        public bool Register(int id, Hotkey gesture) =>
            RegisterHotKey(hwnd, id, (uint)gesture.Modifiers | 0x4000, gesture.VirtualKey);
        public void Unregister(int id) => UnregisterHotKey(hwnd, id);

        [DllImport("user32", SetLastError = true)]
        private static extern bool RegisterHotKey(nint hwnd, int id, uint modifiers, uint key);
        [DllImport("user32")] private static extern bool UnregisterHotKey(nint hwnd, int id);
    }
}
