using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Contracts.Core;

namespace YequToolCollection.Windows.Ipc;

public sealed class RunnerClient(string pipeName) : IAsyncDisposable, IRunnerServices
{
    private readonly SemaphoreSlim connectGate = new(1);
    private readonly CancellationTokenSource lifetime = new();
    private Connection? current;
    public event Action<Envelope>? Notification;
    public event Action? Disconnected;
    public event Action<GestureStarted>? GestureStarted;
    public event Action<GestureEnded>? GestureEnded;

    public static string CurrentPipeName()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        return $"YequToolCollection.{identity.User!.Value}.{process.SessionId}.Control.v1";
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        _ = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<InputSnapshot> ReplaceInputAsync(InputConfiguration configuration, CancellationToken cancellationToken = default) =>
        (await RequestAsync("input.replace", configuration, cancellationToken).ConfigureAwait(false)).ReadPayload<InputSnapshot>();

    Task IRunnerServices.ReplaceInputAsync(InputConfiguration configuration, CancellationToken token) =>
        ReplaceInputAsync(configuration, token);

    public async Task<ForegroundTarget?> FreezeForegroundAsync(CancellationToken token) =>
        (await RequestAsync("foreground.freeze", new { }, token).ConfigureAwait(false)).ReadPayload<ForegroundSnapshot>().Target;

    public async Task<bool> IsForegroundValidAsync(ForegroundTarget target, CancellationToken token) =>
        (await RequestAsync("foreground.validate", target, token).ConfigureAwait(false)).ReadPayload<ForegroundValidation>().Valid;

    public Task ReplaceTrayAsync(TrayConfiguration configuration, CancellationToken token) =>
        RequestAsync("tray.replace", configuration, token);

    public Task RequestShutdownAsync(CancellationToken token) => RequestAsync("shutdown", new { }, token);

    public async Task<InputSnapshot> GetInputSnapshotAsync(CancellationToken cancellationToken = default) =>
        (await RequestAsync("input.snapshot", new { }, cancellationToken).ConfigureAwait(false)).ReadPayload<InputSnapshot>();

    public Task ShowGestureAsync(GestureShown gesture, CancellationToken cancellationToken = default) =>
        RequestAsync("input.gesture.shown", gesture, cancellationToken);

    public Task DismissGestureAsync(GestureDismiss gesture, CancellationToken cancellationToken = default) =>
        RequestAsync("input.gesture.dismiss", gesture, cancellationToken);

    public async Task<Envelope> RequestAsync<T>(string type, T payload, CancellationToken cancellationToken = default)
    {
        var connection = await GetConnectionAsync(cancellationToken).ConfigureAwait(false);
        var id = Guid.NewGuid().ToString("N");
        var response = new TaskCompletionSource<Envelope>(TaskCreationOptions.RunContinuationsAsynchronously);
        connection.Pending[id] = response;
        try
        {
            await SendAsync(connection, Envelope.Create(type, payload, id), cancellationToken).ConfigureAwait(false);
            var reply = await response.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            if (reply.Type == "error") throw new InvalidOperationException(reply.ReadPayload<ProtocolError>().Message);
            return reply;
        }
        finally { connection.Pending.TryRemove(id, out _); }
    }

    private async Task<Connection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.Token);
        await connectGate.WaitAsync(deadline.Token).ConfigureAwait(false);
        try
        {
            if (current is { Closed: false } connected) return connected;
            var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            try { await pipe.ConnectAsync(deadline.Token).ConfigureAwait(false); }
            catch { pipe.Dispose(); throw; }
            var connection = new Connection(pipe);
            current = connection;
            connection.Reader = ReadLoopAsync(connection);
            return connection;
        }
        finally { connectGate.Release(); }
    }

    private async Task ReadLoopAsync(Connection connection)
    {
        Exception failure = new EndOfStreamException("Runner disconnected.");
        try
        {
            while (await FrameCodec.ReadAsync(connection.Pipe, lifetime.Token).ConfigureAwait(false) is { } envelope)
            {
                if (envelope.ReplyTo is { } replyTo)
                {
                    if (connection.Pending.TryGetValue(replyTo, out var pending)) pending.TrySetResult(envelope);
                }
                else if (envelope is { Type: "ping", Id: not null })
                {
                    await SendAsync(connection, new(Envelope.ProtocolVersion, "pong", ReplyTo: envelope.Id),
                        lifetime.Token).ConfigureAwait(false);
                }
                else
                {
                    try { Notification?.Invoke(envelope); }
                    catch (Exception exception) { Trace.TraceError(exception.ToString()); }
                    try
                    {
                        switch (envelope.Type)
                        {
                            case "input.gesture.started":
                                GestureStarted?.Invoke(envelope.ReadPayload<GestureStarted>());
                                break;
                            case "input.gesture.ended":
                                GestureEnded?.Invoke(envelope.ReadPayload<GestureEnded>());
                                break;
                        }
                    }
                    catch (Exception exception) { Trace.TraceError(exception.ToString()); }
                }
            }
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException)
        {
            failure = exception;
        }
        finally
        {
            connection.Close();
            foreach (var pending in connection.Pending.Values) pending.TrySetException(failure);
            if (!lifetime.IsCancellationRequested)
            {
                try { Disconnected?.Invoke(); }
                catch (Exception exception) { Trace.TraceError(exception.ToString()); }
            }
        }
    }

    private static async ValueTask SendAsync(Connection connection, Envelope envelope, CancellationToken token)
    {
        await connection.Writer.WaitAsync(token).ConfigureAwait(false);
        try
        {
            token.ThrowIfCancellationRequested();
            if (connection.Closed) throw new EndOfStreamException("Runner disconnected.");
            try { await FrameCodec.WriteAsync(connection.Pipe, envelope, token).ConfigureAwait(false); }
            catch (Exception exception) when (exception is IOException or OperationCanceledException)
            {
                // A canceled/failed write can leave half a frame in the pipe.
                connection.Close();
                throw;
            }
        }
        finally { connection.Writer.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await lifetime.CancelAsync().ConfigureAwait(false);
        await connectGate.WaitAsync().ConfigureAwait(false);
        var connection = current;
        try { connection?.Close(); }
        finally { connectGate.Release(); }
        if (connection is not null) await connection.Reader.ConfigureAwait(false);
    }

    private sealed class Connection(NamedPipeClientStream pipe)
    {
        private int closed;
        public bool Closed => Volatile.Read(ref closed) != 0;
        public NamedPipeClientStream Pipe { get; } = pipe;
        public Task Reader { get; set; } = Task.CompletedTask;
        public SemaphoreSlim Writer { get; } = new(1);
        public ConcurrentDictionary<string, TaskCompletionSource<Envelope>> Pending { get; } = new();

        public void Close()
        {
            if (Interlocked.Exchange(ref closed, 1) == 0) Pipe.Dispose();
        }
    }
}
