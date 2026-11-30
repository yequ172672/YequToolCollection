using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.Windows.Ipc;

public static class LegacyActivationClient
{
    public const int MaximumMessageSize = 8192;

    public static async Task<bool> SendAsync(string pipeName, Activation request, TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        // The original WPF endpoint uses PascalCase property names.
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(request);
        if (body.Length > MaximumMessageSize) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false);
            pipe.ReadMode = PipeTransmissionMode.Message;
            await pipe.WriteAsync(body, deadline.Token).ConfigureAwait(false);
            var reply = new byte[1];
            return await pipe.ReadAsync(reply, deadline.Token).ConfigureAwait(false) == 1 &&
                reply[0] == 1 && pipe.IsMessageComplete;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return false; }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }
}
