using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace YequToolCollection.Windows;

public sealed class SingleInstance : IDisposable
{
    public string PipeName { get; }
    public bool IsPrimary { get; }
    private readonly Mutex mutex;

    public SingleInstance()
    {
        using var identity = WindowsIdentity.GetCurrent();
        using var process = Process.GetCurrentProcess();
        PipeName = $"YequToolCollection.{identity.User!.Value}.{process.SessionId}";
        mutex = new Mutex(false, @"Local\" + PipeName);
        try { IsPrimary = mutex.WaitOne(0); }
        catch (AbandonedMutexException) { IsPrimary = true; }
    }

    public void Dispose()
    {
        if (IsPrimary) mutex.ReleaseMutex();
        mutex.Dispose();
    }
}

public sealed record ActivationRequest(string Kind, string? ModuleId = null, string? Command = null)
{
    public bool IsValid => Kind is "OpenSettings" or "Shutdown" ||
        Kind == "ActivateModule" && !string.IsNullOrWhiteSpace(ModuleId) && !string.IsNullOrWhiteSpace(Command);
}

public sealed class ActivationServer : IAsyncDisposable
{
    private readonly CancellationTokenSource stopping = new();
    private readonly Task listener;
    private readonly string pipeName;
    private readonly Action<ActivationRequest> enqueue;
    private readonly Func<bool>? startMenuAvailable;
    private readonly uint sessionId;

    /// <param name="enqueue">Thread-safe dispatcher enqueue, called after request validation.</param>
    /// <param name="startMenuAvailable">Supply for the legacy TileStart.Host message endpoint only.</param>
    /// <param name="pipeName">Name without the pipe path prefix.</param>
    public ActivationServer(string pipeName, Action<ActivationRequest> enqueue, Func<bool>? startMenuAvailable = null)
    {
        this.pipeName = pipeName;
        this.enqueue = enqueue;
        this.startMenuAvailable = startMenuAvailable;
        using var process = Process.GetCurrentProcess();
        sessionId = (uint)process.SessionId;
        var first = CreatePipe();
        listener = ListenAsync(first, stopping.Token);
    }

    public static ActivationServer? TryStartLegacy(string pipeName, Action<ActivationRequest> enqueue, Func<bool> available)
    {
        try { return new(pipeName, enqueue, available); }
        catch (Exception ex) when (LegacyPipeUnavailable(ex)) { return null; }
    }

    // A standalone TileStart (possibly in another session) can own the compatibility name.
    private static bool LegacyPipeUnavailable(Exception ex) =>
        ex is UnauthorizedAccessException || ex is IOException { HResult: unchecked((int)0x800700E7) }; // ERROR_PIPE_BUSY

    private NamedPipeServerStream CreatePipe() => new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Message,
        PipeOptions.CurrentUserOnly | PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance);

    private async Task ListenAsync(NamedPipeServerStream first, CancellationToken stop)
    {
        var pipe = first;
        while (true)
        {
            using (pipe)
            {
                try
                {
                    await pipe.WaitForConnectionAsync(stop).ConfigureAwait(false);
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    timeout.CancelAfter(startMenuAvailable == null ? 2000 : 250);
                    if (GetNamedPipeClientSessionId(pipe.SafePipeHandle, out uint clientSession) && clientSession == sessionId)
                        await ReceiveAsync(pipe, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
                catch (OperationCanceledException) { }
                catch (IOException) { }
            }
            if (stop.IsCancellationRequested) return;
            try { pipe = CreatePipe(); }
            catch (Exception ex) when (startMenuAvailable != null && LegacyPipeUnavailable(ex)) { return; }
        }
    }

    private async Task ReceiveAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        var bytes = new byte[8192];
        int count = 0;
        do
        {
            int read = await pipe.ReadAsync(bytes.AsMemory(count), token).ConfigureAwait(false);
            if (read == 0) return;
            count += read;
            if (count == bytes.Length && !pipe.IsMessageComplete) return;
        } while (!pipe.IsMessageComplete);

        ActivationRequest? request = null;
        bool confirm = false;
        if (startMenuAvailable != null)
        {
            confirm = bytes.AsSpan(0, count).SequenceEqual("SHELL_OPEN"u8);
            if ((confirm || bytes.AsSpan(0, count).SequenceEqual("OPEN"u8)) && startMenuAvailable())
                request = new("ActivateModule", "startmenu", "open");
        }
        else
        {
            try { request = JsonSerializer.Deserialize<ActivationRequest>(bytes.AsSpan(0, count)); }
            catch (JsonException) { }
        }
        bool accepted = request?.IsValid == true;
        await pipe.WriteAsync(new byte[] { accepted ? (byte)1 : (byte)0 }, token).ConfigureAwait(false);
        if (!accepted) return;
        if (confirm && (await pipe.ReadAsync(bytes, token).ConfigureAwait(false) != 1 || bytes[0] != 1 || !pipe.IsMessageComplete))
            return;
        enqueue(request!);
    }

    public static async Task<bool> SendAsync(string pipeName, ActivationRequest request, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try
        {
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await client.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(request), deadline.Token).ConfigureAwait(false);
            byte[] reply = new byte[1];
            return await client.ReadAsync(reply, deadline.Token).ConfigureAwait(false) == 1 && reply[0] == 1;
        }
        catch (OperationCanceledException) { return false; }
        catch (IOException) { return false; }
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        try { await listener.ConfigureAwait(false); }
        finally { stopping.Dispose(); }
    }

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetNamedPipeClientSessionId(SafePipeHandle pipe, out uint sessionId);
}
