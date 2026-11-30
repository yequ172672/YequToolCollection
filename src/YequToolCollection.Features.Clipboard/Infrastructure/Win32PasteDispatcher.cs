using System.Runtime.InteropServices;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

/// <summary>Uses the popup's dispatcher to hand foreground permission back to the frozen target.</summary>
internal sealed class Win32PasteDispatcher(SynchronizationContext ui, HostPasteTargets targets) : IPasteDispatcher
{
    private const uint KeyUp = 2;
    private const uint Unicode = 4;
    private const uint Extended = 1;
    private const ushort Control = 0x11, Shift = 0x10, Insert = 0x2D, V = 0x56;
    private static readonly int[] Modifiers = [Shift, Control, 0x12, 0x5B, 0x5C];
    public Task<bool> PasteAsync(PasteTarget target, PasteMethod method, CancellationToken cancellationToken = default) =>
        DispatchAsync(target, method, null, null, cancellationToken);

    public Task<bool> PasteAsync(PasteTarget target, PasteMethod method, uint sequence, string? text,
        CancellationToken cancellationToken = default) =>
        DispatchAsync(target, method, sequence, text, cancellationToken);

    private async Task<bool> DispatchAsync(PasteTarget target, PasteMethod method, uint? sequence, string? text, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ui.Post(async _ =>
        {
            try
            {
                token.ThrowIfCancellationRequested();
                completion.TrySetResult(await PasteOnDispatcherAsync(target, method, sequence, text, token));
            }
            catch (OperationCanceledException canceled) { completion.TrySetCanceled(canceled.CancellationToken); }
            catch (Exception error) { completion.TrySetException(error); }
        }, null);
        return await completion.Task.ConfigureAwait(false);
    }

    private async Task<bool> PasteOnDispatcherAsync(PasteTarget target, PasteMethod method, uint? sequence,
        string? text, CancellationToken token)
    {
        bool OwnsClipboard() => sequence is null || ClipboardOwnerWindow.GetClipboardSequenceNumber() == sequence;
        bool TargetIsCurrent() => Win32Windows.Root(Win32Windows.GetForegroundWindow()) == target.RootWindow;
        bool SafeToActivate()
        {
            var foreground = Win32Windows.GetForegroundWindow();
            return foreground == 0 || Win32Windows.Root(foreground) == target.RootWindow ||
                Win32Windows.ProcessId(foreground) == Environment.ProcessId || Win32Windows.IsShellTransition(foreground);
        }

        for (int attempt = 0; !TargetIsCurrent() && attempt < 6; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!OwnsClipboard() || !targets.IsValid(target) || !SafeToActivate())
                return false;
            if (Win32Windows.IsIconic(target.RootWindow))
                Win32Windows.ShowWindowAsync(target.RootWindow, 9); // SW_RESTORE
            Win32Windows.ActivateWindow(target.RootWindow);
            await Task.Delay(25, token);
        }

        for (int attempt = 0; attempt < 24; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (!OwnsClipboard() || !TargetIsCurrent() || !targets.IsValid(target))
                return false;
            if (Modifiers.All(key => GetAsyncKeyState(key) >= 0) && Win32Windows.RestorePasteFocus(target))
            {
                var resolved = PasteTargetPolicy.Resolve(method, Win32Windows.ClassName(target.RootWindow),
                    target.ExecutablePath ?? Win32Windows.ProcessIdentity(target.ProcessId).Name, clipboardOnly: text is null);
                var inputs = BuildInputs(resolved, text);
                return inputs.Length != 0 && targets.IsValid(target) && OwnsClipboard() && TargetIsCurrent() &&
                    (target.FocusedWindow == 0 || Win32Windows.FocusedChild(target.RootWindow) == target.FocusedWindow) &&
                    Modifiers.All(key => GetAsyncKeyState(key) >= 0) && Send(inputs);
            }
            await Task.Delay(20, token);
        }
        return false;
    }

    private static Input[] BuildInputs(PasteMethod method, string? text)
    {
        if (method == PasteMethod.GameMode && text is not null)
        {
            var keys = new List<Input>(checked(text.Length * 2));
            foreach (char c in ContentPolicy.NormalizeLineEndings(text))
            {
                if (c == '\n' || c == '\t')
                {
                    ushort key = c == '\n' ? (ushort)0x0D : (ushort)0x09;
                    keys.Add(Key(key));
                    keys.Add(Key(key, KeyUp));
                }
                else
                {
                    keys.Add(Key(0, Unicode, c));
                    keys.Add(Key(0, Unicode | KeyUp, c));
                }
            }
            return [.. keys];
        }

        return method switch
        {
            PasteMethod.CtrlShiftV => [Key(Control), Key(Shift), Key(V), Key(V, KeyUp), Key(Shift, KeyUp), Key(Control, KeyUp)],
            PasteMethod.ShiftInsert => [Key(Shift), Key(Insert, Extended), Key(Insert, Extended | KeyUp), Key(Shift, KeyUp)],
            _ => [Key(Control), Key(V), Key(V, KeyUp), Key(Control, KeyUp)]
        };
    }

    private static bool Send(Input[] inputs)
    {
        int size = Marshal.SizeOf<Input>();
        uint count = SendInput((uint)inputs.Length, inputs, size);
        if (count == inputs.Length)
            return true;

        // Only release keys whose down events were actually inserted.
        var held = new List<Input>();
        foreach (var input in inputs.Take((int)count))
        {
            if ((input.Data.Key.Flags & KeyUp) == 0)
                held.Add(input);
            else
                held.RemoveAt(held.Count - 1);
        }
        var releases = held.AsEnumerable().Reverse()
            .Select(input => Key(input.Data.Key.VirtualKey, input.Data.Key.Flags | KeyUp, input.Data.Key.Scan)).ToArray();
        if (releases.Length != 0)
            SendInput((uint)releases.Length, releases, size);
        return false;
    }

    private static Input Key(ushort key, uint flags = 0, ushort scan = 0) =>
        new() { Type = 1, Data = new() { Key = new() { VirtualKey = key, Flags = flags, Scan = scan } } };

    [StructLayout(LayoutKind.Sequential)]
    private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KeyboardInput Key;
        [FieldOffset(0)] public MouseInput Mouse; // The native union is sized by its largest member.
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public nuint ExtraInfo;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint ExtraInfo;
    }

    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, [In] Input[] inputs, int size);
}
