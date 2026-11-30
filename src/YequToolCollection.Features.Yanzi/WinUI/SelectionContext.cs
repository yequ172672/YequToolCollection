using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using YequToolCollection.Contracts.Core;
using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed record SelectionContext(string Text, IReadOnlyList<string> Files)
{
    public static SelectionContext Empty { get; } = new("", []);

    internal static async Task<SelectionContext> CaptureAsync(IRunnerServices runner, ForegroundTarget? target,
        CancellationToken token)
    {
        if (target is null || !await runner.IsForegroundValidAsync(target, token))
            return Empty;

        var handle = (nint)target.Handle;
        if (GetForegroundWindow() != handle)
        {
            SetForegroundWindow(handle);
            if (GetForegroundWindow() != handle)
                return Empty;
        }

        if (OleGetClipboard(out var previous) != 0)
            return Empty;

        var sequence = GetClipboardSequenceNumber();
        uint? copiedSequence = null;
        try
        {
            // Use a balanced Ctrl+C without changing the inherited selection.
            if ((GetAsyncKeyState(0x11) & 0x8000) != 0 || (GetAsyncKeyState(0x12) & 0x8000) != 0 ||
                (GetAsyncKeyState(0x10) & 0x8000) != 0 || (GetAsyncKeyState(0x5B) & 0x8000) != 0 ||
                (GetAsyncKeyState(0x5C) & 0x8000) != 0 || GetForegroundWindow() != handle)
                return Empty;

            KeyboardInput[] copy = [new(0x11, false), new(0x43, false), new(0x43, true), new(0x11, true)];
            if (SendInput((uint)copy.Length, copy, Marshal.SizeOf<KeyboardInput>()) != copy.Length)
                return Empty;

            for (var attempt = 0; attempt < 15; attempt++)
            {
                await Task.Delay(20, token);
                var current = GetClipboardSequenceNumber();
                if (current == sequence)
                    continue;
                if (GetForegroundWindow() != handle)
                    return Empty;
                if (!OpenClipboard(0))
                    continue;

                copiedSequence = GetClipboardSequenceNumber();
                try { return ReadSelection(); }
                finally { CloseClipboard(); }
            }
            return Empty;
        }
        finally
        {
            if (copiedSequence == GetClipboardSequenceNumber() && OleSetClipboard(previous) == 0 && previous is not null)
                OleFlushClipboard();
        }
    }

    private static SelectionContext ReadSelection()
    {
        var files = GetClipboardData(15); // CF_HDROP
        if (files != 0)
        {
            List<string> paths = [];
            var count = DragQueryFile(files, uint.MaxValue, null, 0);
            for (uint index = 0; index < count; index++)
            {
                var length = (int)DragQueryFile(files, index, null, 0) + 1;
                var buffer = new System.Text.StringBuilder(length);
                if (DragQueryFile(files, index, buffer, (uint)length) > 0)
                    paths.Add(buffer.ToString());
            }
            return new(string.Join(Environment.NewLine, paths), paths);
        }

        var data = GetClipboardData(13); // CF_UNICODETEXT
        var text = data == 0 ? 0 : GlobalLock(data);
        if (text == 0)
            return Empty;
        try { return new(Marshal.PtrToStringUni(text) ?? "", []); }
        finally { GlobalUnlock(data); }
    }

    // INPUT's union is sized by MOUSEINPUT, including the native alignment of ULONG_PTR.
    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput(ushort key, bool up)
    {
        private uint type = 1;
        private InputUnion details = new() { Key = key, Flags = up ? 2u : 0u };
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public ushort Key;
        [FieldOffset(4)] public uint Flags;
        [FieldOffset(0)] private MouseInput size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        private int x, y;
        private uint mouseData, flags, time;
        private nuint extraInfo;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint handle);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint SendInput(uint count, KeyboardInput[] inputs, int size);
    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint handle);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern nint GetClipboardData(uint format);
    [DllImport("kernel32.dll")] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(nint memory);
    [DllImport("ole32.dll")] private static extern int OleGetClipboard(out IDataObject? data);
    [DllImport("ole32.dll")] private static extern int OleSetClipboard(IDataObject? data);
    [DllImport("ole32.dll")] private static extern int OleFlushClipboard();
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint files, uint index, System.Text.StringBuilder? path, uint size);
}
