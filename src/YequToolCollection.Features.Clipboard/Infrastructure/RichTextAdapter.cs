using System.Runtime.InteropServices;
using System.Text;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class RichTextAdapter
{
    private const uint StreamIn = 0x0400 + 73;
    private const uint RichText = 2;
    private const uint TextLength = 0x000E, GetText = 0x000D;
    private static readonly Lazy<nint> Library = new(() =>
        NativeLibrary.Load(Path.Combine(Environment.SystemDirectory, "msftedit.dll")));

    public static string? Read(byte[] rtf)
    {
        if (!rtf.AsSpan().StartsWith(@"{\rtf"u8)) return null;
        _ = Library.Value;
        nint window = CreateWindowEx(0, "RICHEDIT50W", null, 0x80000004, 0, 0, 0, 0, 0, 0, 0, 0);
        if (window == 0) return null;
        try
        {
            int position = 0;
            StreamCallback callback = (nuint _, nint buffer, int count, out int actual) =>
            {
                actual = Math.Min(count, rtf.Length - position);
                if (actual > 0) Marshal.Copy(rtf, position, buffer, actual);
                position += actual;
                return 0;
            };
            var stream = new EditStream { Callback = callback };
            SendMessage(window, StreamIn, RichText, ref stream);
            GC.KeepAlive(callback);
            if (stream.Error != 0) return null;
            int length = checked((int)SendMessage(window, TextLength, 0, 0));
            if (length == 0) return string.Empty;
            var text = new StringBuilder(length + 1);
            SendMessage(window, GetText, (nuint)text.Capacity, text);
            return text.ToString().ReplaceLineEndings("\r\n");
        }
        finally { DestroyWindow(window); }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct EditStream
    {
        public nuint Cookie;
        public uint Error;
        public StreamCallback Callback;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint StreamCallback(nuint cookie, nint buffer, int count, out int actual);

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint exStyle, string className, string? title, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nuint wParam, ref EditStream stream);
    [DllImport("user32.dll", EntryPoint = "SendMessageW", CharSet = CharSet.Unicode)]
    private static extern nint SendMessage(nint window, uint message, nuint wParam, StringBuilder text);
    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    private static extern nint SendMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint window);
}
