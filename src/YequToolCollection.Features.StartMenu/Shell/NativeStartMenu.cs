using System.ComponentModel;
using System.Runtime.InteropServices;

namespace YequToolCollection.Features.StartMenu.Shell;

internal static class NativeStartMenu
{
    private const string BypassName = @"Local\YequToolCollection.StartMenu.NativeStart";

    public static async Task OpenAsync()
    {
        using var bypass = new EventWaitHandle(false, EventResetMode.ManualReset, BypassName);
        bypass.Set();
        try
        {
            Input[] keys =
            [
                new() { Type = 1, Data = new() { Key = new() { VirtualKey = 0x5b, Flags = 1 } } },
                new() { Type = 1, Data = new() { Key = new() { VirtualKey = 0x5b, Flags = 3 } } },
            ];
            if (SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>()) != keys.Length)
                throw new Win32Exception();
            await Task.Delay(250);
        }
        finally { bypass.Reset(); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)] public KeyboardInput Key;
        [FieldOffset(0)] public MouseInput Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey, Scan;
        public uint Flags, Time;
        public nuint Extra;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);
}