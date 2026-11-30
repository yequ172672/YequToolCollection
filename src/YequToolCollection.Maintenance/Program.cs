using System.Diagnostics;
using System.Runtime.InteropServices;

namespace YequToolCollection.Maintenance;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var options = LaunchOptions.Parse(args);
            using var startup = SelfInstaller.CreateStartupMutex();
            SelfInstaller.EnterStartupMutex(startup);
            try { return new SelfInstaller(options).Handle() ? 0 : 10; }
            finally { startup.ReleaseMutex(); }
        }
        catch (Exception error)
        {
            Trace.TraceError(error.ToString());
            if (!args.Contains("--quiet", StringComparer.Ordinal)) ShowMessage(error.Message, 0x10);
            return 1;
        }
    }

    internal static void ShowMessage(string text, uint flags = 0) =>
        MessageBox(0, text, SelfInstaller.Product, flags);

    [LibraryImport("user32.dll", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    private static partial int MessageBox(nint owner, string text, string caption, uint type);
}
