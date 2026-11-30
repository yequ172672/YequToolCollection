using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public class ClipboardPublicationTests
{
    [Fact]
    public async Task Unicode_publication_returns_the_sequence_seen_by_the_paste_dispatcher()
    {
        // The window station belongs to the process, so run this check outside the shared testhost.
        var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
            ArgumentList = { typeof(ClipboardPublicationTests).Assembly.Location, "--clipboard-publication" }
        };
        using var child = Process.Start(start)!;
        var error = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        finally { if (!child.HasExited) child.Kill(); }
        Assert.True(child.ExitCode == 0, await error);
    }

    public static int Main(string[] args)
    {
        if (args is not ["--clipboard-publication"]) return 0;
        // A null station name asks Windows for the noninteractive station for this logon.
        // Never write to the desktop user's clipboard, even when run by a service.
        var station = CreateWindowStation(null, 0, 0x02000000, 0); // MAXIMUM_ALLOWED
        if (station == 0) throw new Win32Exception();
        var name = new StringBuilder(256);
        if (!GetUserObjectInformation(station, 2, name, name.Capacity * sizeof(char), out _) ||
            !name.ToString().StartsWith("Service-", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Could not isolate the test clipboard.");
        if (!SetProcessWindowStation(station)) throw new Win32Exception();
        var desktop = CreateDesktop("ClipboardPublication", 0, 0, 0, 0x02000000, 0);
        if (desktop == 0 || !SetThreadDesktop(desktop)) throw new Win32Exception();

        using var gate = new Mutex(false, @"Local\YequToolCollection.Tests.ClipboardPublication");
        if (!gate.WaitOne(TimeSpan.FromSeconds(10))) throw new TimeoutException();
        try { VerifyReceiptAsync().GetAwaiter().GetResult(); }
        finally { gate.ReleaseMutex(); }
        return 0;
    }

    private static async Task VerifyReceiptAsync()
    {
        await using var port = new Win32ClipboardPort();
        var transient = await port.WriteTransientAsync(new(0, "Clipboard publication fixture"));
        try { Assert.Equal(ClipboardOwnerWindow.GetClipboardSequenceNumber(), transient.Sequence); }
        finally { await transient.RestoreIfCurrentAsync(); }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowStation(string? name, uint flags, uint access, nint security);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetUserObjectInformation(nint handle, int index, StringBuilder name, int size, out int required);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetProcessWindowStation(nint station);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateDesktop(string name, nint device, nint mode, uint flags, uint access, nint security);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetThreadDesktop(nint desktop);
}
