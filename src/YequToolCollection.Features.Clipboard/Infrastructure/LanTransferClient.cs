using System.Buffers.Binary;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text.Json;
using static YequToolCollection.Features.Clipboard.Infrastructure.LanTransferProtocol;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed record LanSharedBatch(string Url, string Name);

public sealed class LanTransferClient(LanPairing pairing, HttpClient? client = null) : IDisposable
{
    private static readonly HttpClient DefaultClient = new(new SocketsHttpHandler { AllowAutoRedirect = false })
    {
        Timeout = TimeSpan.FromMinutes(10)
    };
    private readonly byte[] key = DecodeKey(pairing.Key);
    private readonly HttpClient http = client ?? DefaultClient;
    private bool disposed;

    public async Task<IReadOnlyList<LanMessage>> PollAsync(long after = 0, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Get, FormattableString.Invariant($"/s/poll?last_id={after}"));
        return await ReadBoxAsync<LanMessage[]>(request, "poll", MaxBody, cancellationToken).ConfigureAwait(false);
    }

    public async Task SendTextAsync(string text, string senderId, string senderName, CancellationToken cancellationToken = default)
    {
        if (Utf8.GetByteCount(text) > 1024 * 1024)
            throw new ArgumentException("The LAN chat message exceeds 1 MiB.", nameof(text));
        var chat = new Chat(text, senderId, senderName);
        await PostBoxAsync("/s/send-text", "text", JsonSerializer.SerializeToUtf8Bytes(chat, Json), cancellationToken).ConfigureAwait(false);
    }

    public async Task UploadAsync(IReadOnlyList<string> paths, string senderId, string senderName,
        string batchName = "Files", CancellationToken cancellationToken = default)
    {
        if (paths.Count is < 1 or > 1000)
            throw new ArgumentException("Choose between 1 and 1,000 files.", nameof(paths));
        var files = paths.Select(path => new FileInfo(Path.GetFullPath(path))).ToArray();
        long total = files.Sum(file => file.Length);
        if (total > MaxFileSize || files.Any(file => (file.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("The LAN batch exceeds 2 GiB or contains a reparse point.");
        string? batch = files.Length > 1 ? Guid.NewGuid().ToString("N") : null;
        byte[] buffer = new byte[ChunkSize];
        for (int index = 0; index < files.Length; index++)
        {
            var item = files[index];
            await using var file = File.OpenRead(item.FullName);
            long remaining = file.Length;
            if (remaining != item.Length)
                throw new IOException("A file changed before the upload started.");
            int chunks = (int)Math.Max(1, (remaining + ChunkSize - 1) / ChunkSize);
            string upload = Guid.NewGuid().ToString("N");
            for (int part = 0; part < chunks; part++)
            {
                int count = (int)Math.Min(remaining, buffer.Length);
                await file.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                var metadata = new Chunk(upload, part, chunks, item.Name, senderId, senderName,
                    file.Length, batch, batch is null ? null : batchName, batch is null ? null : index,
                    batch is null ? null : files.Length, batch is null ? null : total);
                await PostBoxAsync("/s/upload-chunk", "upload", UploadBody(metadata, buffer.AsSpan(0, count)), cancellationToken)
                    .ConfigureAwait(false);
                remaining -= count;
            }
        }
    }

    public async Task<LanSharedBatch> PrepareBatchAsync(string batchId, CancellationToken cancellationToken = default)
    {
        using var request = Request(HttpMethod.Post, "/s/download-batch/" + Uri.EscapeDataString(batchId));
        return await ReadBoxAsync<LanSharedBatch>(request, "batch", 64 * 1024, cancellationToken).ConfigureAwait(false);
    }

    public async Task DownloadAsync(string link, string destination, CancellationToken cancellationToken = default)
    {
        string token = link.Split('?', 2)[0];
        if (token.StartsWith("/s/download/", StringComparison.Ordinal)) token = token["/s/download/".Length..];
        else if (token.StartsWith("/download/", StringComparison.Ordinal)) token = token["/download/".Length..];
        if (token.Length is < 1 or > 128 || token.Any(ch => !char.IsAsciiLetterOrDigit(ch) && ch is not ('-' or '_')))
            throw new ArgumentException("Invalid LAN download link.", nameof(link));
        using var request = Request(HttpMethod.Get, "/s/download/" + token);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        await using var network = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        string target = Path.GetFullPath(destination);
        string temporary = Path.Combine(Path.GetDirectoryName(target)!, ".clipboardplus-download-" + Guid.NewGuid().ToString("N"));
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                64 * 1024, FileOptions.Asynchronous))
            {
                byte[] length = new byte[4];
                bool finished = false;
                long index = 0;
                while (await network.ReadAsync(length.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) != 0)
                {
                    if (finished)
                        throw new InvalidDataException("The LAN download has extra frames.");
                    await network.ReadExactlyAsync(length.AsMemory(1), cancellationToken).ConfigureAwait(false);
                    int size = BinaryPrimitives.ReadInt32BigEndian(length);
                    if (size is < Overhead or > ChunkSize + Overhead || output.Length + size - Overhead > MaxFileSize)
                        throw new InvalidDataException("Invalid LAN download frame size.");
                    byte[] frame = new byte[size];
                    await network.ReadExactlyAsync(frame, cancellationToken).ConfigureAwait(false);
                    byte[] bytes;
                    try { bytes = Open(key, DownloadKind(index, true), frame); finished = true; }
                    catch (InvalidDataException) { bytes = Open(key, DownloadKind(index, false), frame); }
                    if (!finished && bytes.Length != ChunkSize)
                        throw new InvalidDataException("Invalid LAN download chunk.");
                    await output.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
                    index++;
                }
                if (!finished)
                    throw new InvalidDataException("The LAN download ended before its authenticated final frame.");
                output.Flush(flushToDisk: true);
            }
            File.Move(temporary, target);
        }
        finally { File.Delete(temporary); }
    }

    public async Task WatchAsync(string deviceId, string deviceName, Action<IReadOnlyList<LanPeer>> peers,
        Action<LanMessage> message, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        using var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", "Bearer " + pairing.Token);
        var socketUri = new UriBuilder(pairing.Endpoint)
        {
            Scheme = pairing.Endpoint.Scheme == "https" ? "wss" : "ws",
            Path = "/ws", Query = "s=1", Fragment = ""
        }.Uri;
        await socket.ConnectAsync(socketUri, cancellationToken).ConfigureAwait(false);
        await WriteAsync(new { type = "identity", device_id = deviceId, device_name = deviceName }, cancellationToken)
            .ConfigureAwait(false);
        using var life = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task heartbeat = HeartbeatAsync(life.Token);
        try
        {
            while (await LanTransferServer.ReadSocketAsync(socket, cancellationToken).ConfigureAwait(false) is { } frame)
            {
                byte[] json = Open(key, "ws", frame);
                using var document = JsonDocument.Parse(json);
                if (document.RootElement.TryGetProperty("type", out var type) && type.GetString() == "devices_update")
                    peers(document.RootElement.GetProperty("devices").Deserialize<LanPeer[]>(Json) ?? []);
                else if (document.RootElement.Deserialize<LanMessage>(Json) is { } item)
                    message(item);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            await life.CancelAsync().ConfigureAwait(false);
            try { await heartbeat.ConfigureAwait(false); }
            catch (OperationCanceledException) when (life.IsCancellationRequested) { }
        }

        async Task HeartbeatAsync(CancellationToken token)
        {
            using var interval = new PeriodicTimer(TimeSpan.FromSeconds(25));
            while (await interval.WaitForNextTickAsync(token).ConfigureAwait(false))
                await WriteAsync(new { type = "ping" }, token).ConfigureAwait(false);
        }

        ValueTask WriteAsync<T>(T data, CancellationToken token) => socket.SendAsync(
            (ReadOnlyMemory<byte>)Seal(key, "ws", JsonSerializer.SerializeToUtf8Bytes(data, Json)),
            WebSocketMessageType.Binary, true, token);
    }

    private async Task<T> ReadBoxAsync<T>(HttpRequestMessage request, string kind, int size, CancellationToken token)
    {
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        byte[] packed = await HttpPayload.ReadAsync(response.Content, size, token).ConfigureAwait(false);
        return JsonSerializer.Deserialize<T>(Open(key, kind, packed), Json) ??
            throw new InvalidDataException("Invalid LAN transfer response.");
    }

    private async Task PostBoxAsync(string path, string kind, byte[] plain, CancellationToken token)
    {
        using var request = Request(HttpMethod.Post, path);
        request.Content = new ByteArrayContent(Seal(key, kind, plain));
        request.Content.Headers.ContentType = new("application/octet-stream");
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }

    private HttpRequestMessage Request(HttpMethod method, string path)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        var request = new HttpRequestMessage(method, new Uri(pairing.Endpoint, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", pairing.Token);
        return request;
    }

    public void Dispose()
    {
        disposed = true;
        CryptographicOperations.ZeroMemory(key);
    }
}
