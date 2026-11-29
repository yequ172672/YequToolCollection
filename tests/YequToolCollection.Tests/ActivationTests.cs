using System.IO.Pipes;
using System.Threading.Channels;
using Xunit;
using YequToolCollection.Windows;

namespace YequToolCollection.Tests;

public class ActivationTests
{
    [Fact]
    public async Task OccupiedLegacyPipeIsLeftWithItsExistingOwner()
    {
        var pipe = "YequTest-" + Guid.NewGuid().ToString("N");
        var queue = Channel.CreateUnbounded<ActivationRequest>();
        await using var owner = new ActivationServer(pipe, request => queue.Writer.TryWrite(request));
        Assert.Null(ActivationServer.TryStartLegacy(pipe, _ => { }, () => true));
        var request = new ActivationRequest("OpenSettings");
        Assert.True(await ActivationServer.SendAsync(pipe, request, TimeSpan.FromSeconds(2)));
        Assert.Equal(request, await queue.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task PrimaryEndpointValidatesAndDeliversRequests()
    {
        var pipe = "YequTest-" + Guid.NewGuid().ToString("N");
        var queue = Channel.CreateUnbounded<ActivationRequest>();
        await using var server = new ActivationServer(pipe, request => queue.Writer.TryWrite(request));
        var timeout = TimeSpan.FromSeconds(2);
        Assert.False(await ActivationServer.SendAsync(pipe, new("ActivateModule"), timeout));
        foreach (var request in new[] { new ActivationRequest("OpenSettings"), new("ActivateModule", "clipboard", "open"), new("Shutdown") })
        {
            Assert.True(await ActivationServer.SendAsync(pipe, request, timeout));
            Assert.Equal(request, await queue.Reader.ReadAsync().AsTask().WaitAsync(timeout));
        }
    }

    [Fact]
    public async Task LegacyShellOnlyOpensAfterConfirmationAndWhenAvailable()
    {
        var pipe = "YequTest-" + Guid.NewGuid().ToString("N");
        var queue = Channel.CreateUnbounded<ActivationRequest>();
        int available = 0;
        await using var server = new ActivationServer(pipe, r => queue.Writer.TryWrite(r), () => Volatile.Read(ref available) != 0);
        async Task<byte> Shell(bool confirm)
        {
            using var client = new NamedPipeClientStream(".", pipe, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(timeout.Token);
            await client.WriteAsync("SHELL_OPEN"u8.ToArray(), timeout.Token);
            byte[] reply = new byte[1];
            Assert.Equal(1, await client.ReadAsync(reply, timeout.Token));
            if (confirm) await client.WriteAsync(reply, timeout.Token);
            return reply[0];
        }

        Assert.Equal(0, await Shell(false));
        Volatile.Write(ref available, 1);
        Assert.Equal(1, await Shell(false));
        Assert.Equal(1, await Shell(true));
        Assert.Equal(new("ActivateModule", "startmenu", "open"),
            await queue.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(queue.Reader.TryRead(out _));
    }
}
