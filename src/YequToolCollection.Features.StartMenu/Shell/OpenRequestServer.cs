using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Windows.Threading;

namespace YequToolCollection.Features.StartMenu.Shell;

internal sealed class OpenRequestServer(Action<HostRequest> handleRequest, Dispatcher dispatcher, string pipeName)
{
    internal const int ShellBudgetMilliseconds = 75;
    private const int MaximumMessageBytes = 64 * 1024;
    private readonly CancellationTokenSource shutdown = new();
    private Task? listener;

    public OpenRequestServer(Action<HostRequest> handleRequest, Dispatcher dispatcher)
        : this(handleRequest, dispatcher, DefaultPipeName()) { }

    private static string DefaultPipeName()
    {
        using var process = Process.GetCurrentProcess();
        return $"YequToolCollection.StartMenu.{process.SessionId}";
    }

    public void Start()
    {
        if (listener is not null) throw new InvalidOperationException("The Start Menu pipe is already listening.");
        // Create the first instance synchronously before the native watcher can send a request.
        var pipe = CreatePipe();
        listener = Task.Run(() => ListenAsync(pipe, shutdown.Token));
    }

    public async Task StopAsync()
    {
        await shutdown.CancelAsync().ConfigureAwait(false);
        try
        {
            if (listener is not null) await listener.ConfigureAwait(false);
        }
        finally { shutdown.Dispose(); }
    }

    private NamedPipeServerStream CreatePipe() => new(pipeName, PipeDirection.InOut, 1,
        PipeTransmissionMode.Message, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private async Task ListenAsync(NamedPipeServerStream pipe, CancellationToken stopping)
    {
        while (true)
        {
            using (pipe)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stopping).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                    timeout.CancelAfter(ShellBudgetMilliseconds);
                    await ExchangeAsync(pipe, timeout.Token, stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }
            if (stopping.IsCancellationRequested) return;
            pipe = CreatePipe();
        }
    }

    private async Task ExchangeAsync(NamedPipeServerStream pipe, CancellationToken budget, CancellationToken stopping)
    {
        using var message = new MemoryStream();
        var buffer = new byte[4096];
        do
        {
            var count = await pipe.ReadAsync(buffer, budget).ConfigureAwait(false);
            if (count == 0 || message.Length + count > MaximumMessageBytes) return;
            message.Write(buffer, 0, count);
        } while (!pipe.IsMessageComplete);

        var command = message.GetBuffer().AsMemory(0, (int)message.Length);
        if (command.Span.SequenceEqual("SHELL_OPEN"u8))
        {
            await pipe.WriteAsync(new byte[] { 1 }, budget).ConfigureAwait(false);
            // Explorer suppresses its input only when it can send this confirmation.
            var count = await pipe.ReadAsync(buffer, budget).ConfigureAwait(false);
            if (count == 1 && buffer[0] == 1 && pipe.IsMessageComplete)
                QueueRequest(new(HostRequestKind.Open), stopping);
            return;
        }

        var accepted = HostRequest.TryDecode(command.Span, out var request) && request.Kind != HostRequestKind.Exit;
        // Write before dispatching so UI work can never delay acknowledgement.
        await pipe.WriteAsync(new[] { accepted ? (byte)1 : (byte)0 }, budget).ConfigureAwait(false);
        if (accepted) QueueRequest(request, stopping);
    }

    private void QueueRequest(HostRequest request, CancellationToken stopping) =>
        dispatcher.InvokeAsync(() => handleRequest(request), DispatcherPriority.Normal, stopping);
}