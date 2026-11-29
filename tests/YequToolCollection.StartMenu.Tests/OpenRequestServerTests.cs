using System.IO;
using System.IO.Pipes;
using System.Windows.Threading;
using YequToolCollection.Features.StartMenu.Shell;

namespace YequToolCollection.StartMenu.Tests;

[Collection("Host pipe")]
public sealed class OpenRequestServerTests
{
    [Theory]
    [InlineData("OPEN", 1)]
    [InlineData("EXIT", 0)]
    [InlineData("NOPE", 0)]
    public async Task CommandsAreAcknowledgedWithoutWaitingForUiWork(string command, byte expectedResponse)
    {
        using var unblock = new ManualResetEventSlim();
        await WithServerAsync(async (_, pipeName, _) =>
        {
            using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await client.ConnectAsync(timeout.Token);
            await client.WriteAsync(System.Text.Encoding.ASCII.GetBytes(command), timeout.Token);
            await client.FlushAsync(timeout.Token);

            var response = new byte[1];
            Assert.Equal(1, await client.ReadAsync(response, timeout.Token));
            Assert.Equal(expectedResponse, response[0]);
        }, unblock);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public Task ShellOpenRequiresConfirmationBeforeItIsQueued(bool confirm) =>
        WithServerAsync(async (dispatcher, pipeName, requests) =>
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using (var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous))
            {
                await client.ConnectAsync(timeout.Token);
                await client.WriteAsync("SHELL_OPEN"u8.ToArray(), timeout.Token);
                var response = new byte[1];
                Assert.Equal(1, await client.ReadAsync(response, timeout.Token));
                Assert.Equal(1, response[0]);
                Assert.Empty(await dispatcher.InvokeAsync(() => requests.ToArray(), DispatcherPriority.Normal, timeout.Token));
                if (confirm)
                {
                    await client.WriteAsync(new byte[] { 1 }, timeout.Token);
                }
            }

            // The next connection is acknowledged after the previous client has been processed.
            using var next = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await next.ConnectAsync(timeout.Token);
            await next.WriteAsync("NOPE"u8.ToArray(), timeout.Token);
            var rejected = new byte[1];
            Assert.Equal(1, await next.ReadAsync(rejected, timeout.Token));
            Assert.Equal(0, rejected[0]);

            var handled = await dispatcher.InvokeAsync(() => requests.ToArray(), DispatcherPriority.Normal, timeout.Token);
            Assert.Equal(confirm ? [new HostRequest(HostRequestKind.Open)] : [], handled);
        });

    [Fact]
    public Task UnconfirmedShellRequestTimesOutWithoutBlockingTheNextClient() =>
        WithServerAsync(async (dispatcher, pipeName, requests) =>
        {
            Assert.Equal(75, OpenRequestServer.ShellBudgetMilliseconds);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var stalled = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await stalled.ConnectAsync(timeout.Token);
            await stalled.WriteAsync("SHELL_OPEN"u8.ToArray(), timeout.Token);
            var response = new byte[1];
            Assert.Equal(1, await stalled.ReadAsync(response, timeout.Token));
            Assert.Equal(1, response[0]);

            // Keep the original client connected while the server expires its confirmation deadline.
            using var next = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            await next.ConnectAsync(timeout.Token);
            await next.WriteAsync("NOPE"u8.ToArray(), timeout.Token);
            Assert.Equal(1, await next.ReadAsync(response, timeout.Token));
            Assert.Equal(0, response[0]);
            Assert.Empty(await dispatcher.InvokeAsync(() => requests.ToArray(), DispatcherPriority.Normal, timeout.Token));
        });

    private static async Task WithServerAsync(
        Func<Dispatcher, string, List<HostRequest>, Task> verify,
        ManualResetEventSlim? unblock = null)
    {
        var pipeName = $"YequToolCollection.StartMenu.Tests.{Guid.NewGuid():N}";
        var requests = new List<HostRequest>();
        var started = new TaskCompletionSource<(Dispatcher Dispatcher, OpenRequestServer Server)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            _ = dispatcher.BeginInvoke(() =>
            {
                var server = new OpenRequestServer(requests.Add, dispatcher, pipeName);
                server.Start();
                started.SetResult((dispatcher, server));
                unblock?.Wait(TimeSpan.FromSeconds(5));
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var (dispatcher, server) = await started.Task.WaitAsync(TimeSpan.FromSeconds(5));

        try
        {
            await verify(dispatcher, pipeName, requests);
        }
        finally
        {
            unblock?.Set();
            try
            {
                await server.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            finally
            {
                dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            }
        }
    }
}

[CollectionDefinition("Host pipe", DisableParallelization = true)]
public sealed class HostPipeCollection;
