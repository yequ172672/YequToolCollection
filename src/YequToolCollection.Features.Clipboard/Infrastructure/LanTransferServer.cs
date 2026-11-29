using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using static YequToolCollection.Features.Clipboard.Infrastructure.LanTransferProtocol;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class LanTransferServer : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly byte[] key;
    private readonly string receiveDirectory, stagingDirectory;
    private readonly CancellationTokenSource shutdown = new();
    private readonly SemaphoreSlim connectionSlots = new(32);
    private readonly ConcurrentDictionary<int, Task> active = new();
    private readonly object gate = new();
    private readonly List<LanMessage> history = [];
    private readonly Dictionary<int, LanPeer> peers = [];
    private readonly Dictionary<int, Channel<byte[]>> subscribers = [];
    private readonly Dictionary<string, Share> shares = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Upload> uploads = new(StringComparer.Ordinal);
    private readonly HashSet<string> completed = new(StringComparer.Ordinal);
    private readonly Task acceptLoop;
    private int nextConnection, disposed;
    private long nextMessage;
    public LanPairing Pairing { get; }
    public event Action<LanMessage>? MessageReceived;

    public LanTransferServer(IPAddress address, int port, string receiveDirectory)
    {
        if (!IsLanAddress(address))
            throw new ArgumentException("Choose a local LAN interface.", nameof(address));
        this.receiveDirectory = ProfileSnapshot.Normalize(receiveDirectory);
        ProfileSnapshot.EnsureRealPath(this.receiveDirectory);
        Directory.CreateDirectory(this.receiveDirectory);
        stagingDirectory = Path.Combine(this.receiveDirectory, ".clipboardplus-lan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDirectory);
        try { listener = Listen(address, port); }
        catch { Directory.Delete(stagingDirectory); throw; }
        string secret = TierE2eKeys.GenerateKey();
        key = DecodeKey(secret);
        string token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var local = (IPEndPoint)listener.LocalEndpoint;
        Pairing = new(new UriBuilder("http", local.Address.ToString(), local.Port).Uri, token, secret);
        acceptLoop = AcceptAsync();
    }

    private static TcpListener Listen(IPAddress address, int port)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(port);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(port, IPEndPoint.MaxPort);
        for (int offset = 0; ; offset++)
        {
            // After nearby ports are exhausted, let Windows assign an available port.
            int candidate = port == 0 || offset == 10 || port + offset > IPEndPoint.MaxPort ? 0 : port + offset;
            var socket = new TcpListener(address, candidate) { ExclusiveAddressUse = true };
            try
            {
                socket.Start(backlog: 32);
                return socket;
            }
            catch (SocketException error) when (candidate != 0 &&
                error.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                socket.Stop();
            }
            catch
            {
                socket.Stop();
                throw;
            }
        }
    }

    public static IReadOnlyList<IPAddress> Interfaces() =>
        NetworkInterface.GetAllNetworkInterfaces().Where(nic => nic.OperationalStatus == OperationalStatus.Up)
            .SelectMany(nic => nic.GetIPProperties().UnicastAddresses)
            .Select(address => address.Address).Where(IsLanAddress).Distinct().ToArray();

    public IReadOnlyList<LanPeer> Peers
    {
        get { lock (gate) return peers.Values.DistinctBy(peer => peer.Id).ToArray(); }
    }

    public IReadOnlyList<LanMessage> History
    {
        get { lock (gate) return history.ToArray(); }
    }

    public LanMessage SendText(string content, string senderName = "ClipboardPlus") =>
        Append("out", "text", ValidText(content), "pc", Identity(senderName, "ClipboardPlus"));

    public IReadOnlyList<LanMessage> ShareFiles(IReadOnlyList<string> paths, string batchName = "ClipboardPlus files")
    {
        ObjectDisposedException.ThrowIf(disposed != 0, this);
        if (paths.Count is < 1 or > 1000)
            throw new ArgumentException("Choose between 1 and 1,000 files.", nameof(paths));
        var files = paths.Select(path => new FileInfo(Path.GetFullPath(path))).ToArray();
        if (files.Any(file => !file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0 || file.Length > MaxFileSize))
            throw new IOException("A LAN share contains an unavailable or oversized file.");
        long bytes = files.Sum(file => file.Length);
        if (bytes > MaxFileSize)
            throw new IOException("The LAN batch exceeds 2 GiB.");
        string? batch = files.Length > 1 ? Guid.NewGuid().ToString("N") : null;
        string name = FileName(batchName);
        var messages = new List<LanMessage>(files.Length);
        lock (gate)
        {
            foreach (var file in files)
            {
                string token = RegisterShare(file.FullName);
                messages.Add(Append("out", "file", $"/download/{token}?name={Uri.EscapeDataString(file.Name)}", "pc", "ClipboardPlus",
                    file.FullName, batch, batch is null ? null : name, batch is null ? null : messages.Count,
                    batch is null ? null : files.Length, batch is null ? null : bytes, file.Length));
            }
        }
        return messages;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!shutdown.IsCancellationRequested)
            {
                var socket = await listener.AcceptTcpClientAsync(shutdown.Token).ConfigureAwait(false);
                if (socket.Client.RemoteEndPoint is not IPEndPoint remote || !IsLanAddress(remote.Address) || !connectionSlots.Wait(0))
                {
                    socket.Dispose();
                    continue;
                }
                int id = ++nextConnection;
                Task task = ServeAsync(socket, id);
                active[id] = task;
                _ = task.ContinueWith(_ =>
                {
                    active.TryRemove(id, out Task? ignored);
                    connectionSlots.Release();
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (Exception error) when (shutdown.IsCancellationRequested && error is OperationCanceledException or SocketException or ObjectDisposedException) { }
    }

    private async Task ServeAsync(TcpClient socket, int id)
    {
        using (socket)
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(20));
            CancellationToken token = deadline.Token;
            NetworkStream stream = socket.GetStream();
            try
            {
                var request = await LanHttpRequest.ReadAsync(stream, token).ConfigureAwait(false);
                if (!Authorized(request))
                {
                    await LanHttpResponse.WriteAsync(stream, "401 Unauthorized", [], token).ConfigureAwait(false);
                    return;
                }
                if (request.Header("Origin") is { } origin && !string.Equals(origin,
                        Pairing.Endpoint.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                {
                    await LanHttpResponse.WriteAsync(stream, "403 Forbidden", [], token).ConfigureAwait(false);
                    return;
                }
                if (request.Method == "GET" && request.Path == "/ws")
                {
                    await ServeWebSocketAsync(stream, request, id, token).ConfigureAwait(false);
                    return;
                }
                if (request.Method == "GET" && request.Path.StartsWith("/s/download/", StringComparison.Ordinal))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(10));
                    await DownloadAsync(stream, request.Path["/s/download/".Length..], token).ConfigureAwait(false);
                    return;
                }
                if (request.Method == "POST" && request.Path.StartsWith("/s/download-batch/", StringComparison.Ordinal))
                {
                    deadline.CancelAfter(TimeSpan.FromMinutes(10));
                    string? file = PrepareBatch(request.Path["/s/download-batch/".Length..], token);
                    if (file is null)
                        await LanHttpResponse.WriteAsync(stream, "404 Not Found", [], token).ConfigureAwait(false);
                    else
                    {
                        string code;
                        lock (gate) code = RegisterShare(file);
                        await WriteBoxAsync(stream, "batch", new { url = "/download/" + code, name = Path.GetFileName(file)[33..] },
                            token).ConfigureAwait(false);
                    }
                    return;
                }
                if (request.Method == "GET" && request.Path == "/s/poll")
                {
                    _ = long.TryParse(Query(request.Query, "last_id"), out long last);
                    LanMessage[] available;
                    lock (gate) available = history.Where(item => item.Id > last).Take(100).Select(WireMessage).ToArray();
                    await LanHttpResponse.WriteAsync(stream, "200 OK", Seal(key, "poll", EncodePollPage(available)), token)
                        .ConfigureAwait(false);
                    return;
                }
                if (request.Method == "GET" && LanWebPage.Assets.TryGetValue(request.Path, out var asset))
                {
                    string? cookie = request.Path == "/" ? $"tiez_ft_session={Pairing.Token}; Path=/; HttpOnly; SameSite=Strict" : null;
                    await LanHttpResponse.WriteAsync(stream, "200 OK", asset.Content, token, asset.Media, cookie).ConfigureAwait(false);
                    return;
                }
                if (request.Method != "POST" || request.Path is not ("/s/send-text" or "/s/upload-chunk"))
                {
                    await LanHttpResponse.WriteAsync(stream, "404 Not Found", [], token).ConfigureAwait(false);
                    return;
                }
                byte[] body = new byte[request.ContentLength];
                await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
                if (request.Path == "/s/send-text")
                {
                    var message = JsonSerializer.Deserialize<Chat>(Open(key, "text", body), Json) ??
                        throw new InvalidDataException("Invalid LAN chat payload.");
                    Append("in", "text", ValidText(message.Content), Identity(message.SenderId, "mobile"), Identity(message.SenderName, "Mobile"));
                }
                else
                {
                    var (metadata, bytes) = ParseUpload<Chunk>(Open(key, "upload", body));
                    StoreChunk(metadata, bytes, token);
                }
                await LanHttpResponse.WriteAsync(stream, "200 OK", [], token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is InvalidDataException or JsonException or ArgumentException)
            {
                try { await LanHttpResponse.WriteAsync(stream, "400 Bad Request", [], token).ConfigureAwait(false); }
                catch (Exception network) when (network is IOException or OperationCanceledException or SocketException) { }
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or SocketException or WebSocketException) { }
        }
    }

    private bool Authorized(LanHttpRequest request)
    {
        string? supplied = Query(request.Query, "auth");
        if (supplied is null && request.Header("Authorization") is { } header &&
            header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            supplied = header["Bearer ".Length..];
        if (supplied is null && request.Header("Cookie") is { } cookies)
            supplied = cookies.Split(';', StringSplitOptions.TrimEntries).FirstOrDefault(part =>
                part.StartsWith("tiez_ft_session=", StringComparison.Ordinal))?["tiez_ft_session=".Length..];
        return supplied is { Length: 64 } &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), Encoding.ASCII.GetBytes(Pairing.Token));
    }

    private async Task ServeWebSocketAsync(NetworkStream stream, LanHttpRequest request, int connection, CancellationToken token)
    {
        string? handshake = request.Header("Sec-WebSocket-Key");
        if (request.Header("Upgrade")?.Equals("websocket", StringComparison.OrdinalIgnoreCase) != true ||
            request.Header("Connection")?.Split(',').Any(part => part.Trim().Equals("Upgrade", StringComparison.OrdinalIgnoreCase)) != true ||
            request.Header("Sec-WebSocket-Version") != "13" || handshake is not { Length: 24 } ||
            !Convert.TryFromBase64String(handshake, new byte[16], out int written) || written != 16 || Query(request.Query, "s") != "1")
            throw new InvalidDataException("Invalid encrypted LAN WebSocket handshake.");
        string accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(handshake + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"HTTP/1.1 101 Switching Protocols\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"),
            token).ConfigureAwait(false);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
        using WebSocket ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(20));
        var queue = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(32) { FullMode = BoundedChannelFullMode.DropOldest });
        lock (gate) subscribers.Add(connection, queue);
        var sending = SendAsync();
        var reading = ReadAsync();
        try
        {
            await Task.WhenAny(sending, reading).ConfigureAwait(false);
            await cancellation.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(sending, reading).ConfigureAwait(false);
        }
        finally
        {
            lock (gate)
            {
                subscribers.Remove(connection);
                if (peers.Remove(connection))
                    BroadcastPeers();
            }
        }

        async Task SendAsync()
        {
            await foreach (byte[] evt in queue.Reader.ReadAllAsync(cancellation.Token).ConfigureAwait(false))
                await ws.SendAsync((ReadOnlyMemory<byte>)Seal(key, "ws", evt), WebSocketMessageType.Binary, true,
                    cancellation.Token).ConfigureAwait(false);
        }

        async Task ReadAsync()
        {
            while (!cancellation.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                idle.CancelAfter(TimeSpan.FromMinutes(2));
                byte[]? frame = await ReadSocketAsync(ws, idle.Token).ConfigureAwait(false);
                if (frame is null)
                    return;
                using var json = JsonDocument.Parse(Open(key, "ws", frame));
                string type = Property(json.RootElement, "type");
                lock (gate)
                {
                    if (type == "identity")
                    {
                        peers[connection] = new(Identity(Property(json.RootElement, "device_id"), "mobile"),
                            Identity(Property(json.RootElement, "device_name"), "Mobile"), Now());
                        BroadcastPeers();
                    }
                    else if (type == "ping" && peers.TryGetValue(connection, out var peer))
                        peers[connection] = peer with { LastSeen = Now() };
                }
            }
        }
    }

    internal static async Task<byte[]?> ReadSocketAsync(WebSocket socket, CancellationToken token)
    {
        byte[] buffer = new byte[16 * 1024];
        using var joined = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync((Memory<byte>)buffer, token).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
                return null;
            if (result.MessageType != WebSocketMessageType.Binary || joined.Length + result.Count > MaxBody)
                throw new InvalidDataException("Invalid LAN WebSocket frame.");
            joined.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return joined.ToArray();
    }

    private void StoreChunk(Chunk metadata, ReadOnlyMemory<byte> bytes, CancellationToken token)
    {
        if (!ValidId(metadata.UploadId) || metadata.TotalChunks is < 1 or > 8192 ||
            metadata.ChunkIndex < 0 || metadata.ChunkIndex >= metadata.TotalChunks ||
            metadata.TotalSize is < 0 or > MaxFileSize || bytes.Length > metadata.TotalSize)
            throw new InvalidDataException("Invalid LAN upload metadata.");
        LanMessage? message = null;
        lock (gate)
        {
            if (completed.Contains(metadata.UploadId))
                return;
            if (!uploads.TryGetValue(metadata.UploadId, out var upload))
            {
                if (uploads.Count >= 32)
                    throw new InvalidDataException("Too many simultaneous LAN uploads.");
                string directory = Path.Combine(stagingDirectory, "upload-" + metadata.UploadId);
                ProfileSnapshot.EnsureRealPath(directory);
                Directory.CreateDirectory(directory);
                upload = new(metadata, directory);
                uploads.Add(metadata.UploadId, upload);
            }
            if (metadata with { ChunkIndex = 0 } != upload.Metadata with { ChunkIndex = 0 })
                throw new InvalidDataException("Inconsistent LAN upload metadata.");
            if (upload.Parts.Add(metadata.ChunkIndex))
            {
                if (upload.Bytes + bytes.Length > metadata.TotalSize)
                {
                    upload.Parts.Remove(metadata.ChunkIndex);
                    throw new InvalidDataException("The LAN file exceeds its declared size.");
                }
                using var chunk = new FileStream(Part(upload.Directory, metadata.ChunkIndex), FileMode.CreateNew, FileAccess.Write);
                chunk.Write(bytes.Span);
                upload.Bytes += bytes.Length;
            }
            if (upload.Parts.Count == metadata.TotalChunks)
            {
                if (upload.Bytes != metadata.TotalSize)
                    throw new InvalidDataException("The LAN file does not match its declared size.");
                string assembled = Path.Combine(upload.Directory, "assembled.tmp");
                try
                {
                    using (var output = new FileStream(assembled, FileMode.CreateNew, FileAccess.Write))
                        for (int index = 0; index < metadata.TotalChunks; index++)
                        {
                            token.ThrowIfCancellationRequested();
                            using var part = File.OpenRead(Part(upload.Directory, index));
                            part.CopyTo(output);
                        }
                    string final = PublishFile(assembled, FileName(metadata.FileName));
                    uploads.Remove(metadata.UploadId);
                    if (completed.Count >= 4096) completed.Clear();
                    completed.Add(metadata.UploadId);
                    string share = RegisterShare(final);
                    string? batch = ValidId(metadata.BatchId) && metadata.BatchTotal is >= 2 and <= 1000 &&
                        metadata.BatchIndex is >= 0 && metadata.BatchIndex < metadata.BatchTotal ? metadata.BatchId : null;
                    message = Append("in", "file", $"/download/{share}?name={Uri.EscapeDataString(Path.GetFileName(final))}",
                        Identity(metadata.SenderId, "mobile"), Identity(metadata.SenderName, "Mobile"), final,
                        batch, batch is null ? null : Identity(metadata.BatchName, "Files"), batch is null ? null : metadata.BatchIndex,
                        batch is null ? null : metadata.BatchTotal, batch is null ? null : metadata.BatchSize, upload.Bytes, raise: false);
                }
                finally { File.Delete(assembled); }
                Directory.Delete(upload.Directory, recursive: true);
            }
        }
        if (message is not null)
            Notify(message);
    }

    private async Task DownloadAsync(NetworkStream stream, string shareId, CancellationToken token)
    {
        Share? share;
        lock (gate) share = shares.GetValueOrDefault(shareId);
        if (share is null || share.ExpiresAt <= Now() || !File.Exists(share.Path) ||
            (File.GetAttributes(share.Path) & FileAttributes.ReparsePoint) != 0)
        {
            await LanHttpResponse.WriteAsync(stream, "404 Not Found", [], token).ConfigureAwait(false);
            return;
        }
        using var file = File.OpenRead(share.Path);
        long length = file.Length;
        if (length > MaxFileSize)
            throw new InvalidDataException("The shared file exceeds the download limit.");
        long count = Math.Max(1, (length + ChunkSize - 1) / ChunkSize);
        await LanHttpResponse.HeaderAsync(stream, "200 OK", "application/octet-stream", length + count * (Overhead + 4), token)
            .ConfigureAwait(false);
        byte[] bytes = new byte[ChunkSize];
        byte[] prefix = new byte[4];
        for (long index = 0, remaining = length; index < count; index++)
        {
            int read = (int)Math.Min(remaining, bytes.Length);
            await file.ReadExactlyAsync(bytes.AsMemory(0, read), token).ConfigureAwait(false);
            remaining -= read;
            byte[] frame = Seal(key, DownloadKind(index, index + 1 == count), bytes.AsSpan(0, read));
            BinaryPrimitives.WriteInt32BigEndian(prefix, frame.Length);
            await stream.WriteAsync(prefix, token).ConfigureAwait(false);
            await stream.WriteAsync(frame, token).ConfigureAwait(false);
        }
    }

    private string? PrepareBatch(string id, CancellationToken token)
    {
        LanMessage[] group;
        lock (gate) group = history.Where(message => message.BatchId == id).OrderBy(message => message.BatchIndex).ToArray();
        if (!ValidId(id) || group.Length < 2 || group.Length != group[0].BatchTotal ||
            group.Select(file => file.BatchIndex).Distinct().Count() != group.Length)
            return null;
        string zip = Path.Combine(stagingDirectory, Guid.NewGuid().ToString("N") + "-" + FileName(group[0].BatchName) + ".zip");
        try
        {
            using var output = new FileStream(zip, FileMode.CreateNew, FileAccess.Write);
            using var archive = new ZipArchive(output, ZipArchiveMode.Create);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            long total = 0;
            foreach (var item in group)
            {
                token.ThrowIfCancellationRequested();
                if (item.FilePath is null || !File.Exists(item.FilePath) ||
                    (File.GetAttributes(item.FilePath) & FileAttributes.ReparsePoint) != 0)
                    throw new FileNotFoundException("A file in the LAN batch is unavailable.");
                using var source = File.OpenRead(item.FilePath);
                total += source.Length;
                if (total > MaxFileSize)
                    throw new InvalidDataException("The LAN batch exceeds 2 GiB.");
                string name = FileName(Path.GetFileName(item.FilePath));
                string entry = name;
                for (int suffix = 2; !names.Add(entry); suffix++)
                    entry = $"{Path.GetFileNameWithoutExtension(name)} ({suffix}){Path.GetExtension(name)}";
                using var sink = archive.CreateEntry(entry, CompressionLevel.Fastest).Open();
                source.CopyTo(sink);
            }
            return zip;
        }
        catch { File.Delete(zip); throw; }
    }

    private string PublishFile(string source, string name)
    {
        ProfileSnapshot.EnsureRealPath(receiveDirectory);
        for (int suffix = 1; suffix < 10000; suffix++)
        {
            string candidate = Path.Combine(receiveDirectory,
                suffix == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({suffix}){Path.GetExtension(name)}");
            try { File.Move(source, candidate); return candidate; }
            catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate)) { }
        }
        throw new IOException("A unique name could not be reserved for a LAN file.");
    }

    private Task WriteBoxAsync<T>(NetworkStream stream, string kind, T body, CancellationToken token) =>
        LanHttpResponse.WriteAsync(stream, "200 OK", Seal(key, kind, JsonSerializer.SerializeToUtf8Bytes(body, Json)), token);

    private static byte[] EncodePollPage(IEnumerable<LanMessage> messages)
    {
        using var page = new MemoryStream();
        page.WriteByte((byte)'[');
        foreach (var message in messages)
        {
            byte[] item = JsonSerializer.SerializeToUtf8Bytes(message, Json);
            bool hasItems = page.Length > 1;
            if (page.Length + item.Length + (hasItems ? 1 : 0) + 1 + Overhead > MaxBody)
                break;
            if (hasItems)
                page.WriteByte((byte)',');
            page.Write(item);
        }
        page.WriteByte((byte)']');
        return page.ToArray();
    }

    private void BroadcastPeers() => Broadcast(JsonSerializer.SerializeToUtf8Bytes(
        new { type = "devices_update", devices = peers.Values.DistinctBy(peer => peer.Id).ToArray() }, Json));

    private LanMessage Append(string direction, string type, string content, string sender, string name, string? path = null,
        string? batch = null, string? batchName = null, int? index = null, int? count = null, long? size = null,
        long? fileSize = null, bool raise = true)
    {
        LanMessage message;
        lock (gate)
        {
            message = new(nextMessage + 1, direction, type, content, Now(), sender, name, path, batch, batchName, index, count, size, fileSize);
            byte[] wire = JsonSerializer.SerializeToUtf8Bytes(WireMessage(message), Json);
            if (wire.Length + Overhead + 2 > MaxBody)
                throw new InvalidDataException("The encoded LAN message exceeds the transfer limit.");
            nextMessage = message.Id;
            if (history.Count == 2048) history.RemoveAt(0);
            history.Add(message);
            Broadcast(wire);
        }
        if (raise && direction == "in")
            Notify(message);
        return message;
    }

    private void Notify(LanMessage message)
    {
        if (MessageReceived is not { } handlers)
            return;
        foreach (Action<LanMessage> handler in handlers.GetInvocationList())
            try { handler(message); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("LAN receiver failed: {0}", error.GetType().Name); }
    }

    private void Broadcast(byte[] bytes)
    {
        foreach (var subscriber in subscribers.Values)
            subscriber.Writer.TryWrite(bytes);
    }

    private string RegisterShare(string path)
    {
        long now = Now();
        foreach (var expired in shares.Where(pair => pair.Value.ExpiresAt <= now).Select(pair => pair.Key).ToArray())
            shares.Remove(expired);
        string code = Guid.NewGuid().ToString("N");
        shares[code] = new(path, now + 8 * 60 * 60_000);
        return code;
    }

    private static string ValidText(string? content) => content is not null && Utf8.GetByteCount(content) <= 1024 * 1024 ?
        content : throw new InvalidDataException("The LAN chat message exceeds 1 MiB.");
    private static string Identity(string? value, string fallback)
    {
        string clean = value is null ? "" : string.Concat(value.Trim().Take(120).Where(ch => !char.IsControl(ch)));
        return clean.Length == 0 ? fallback : clean;
    }

    private static string FileName(string? value)
    {
        string name = (value ?? "").Replace('\\', '/').Split('/')[^1].Trim();
        name = string.Concat(name.Take(120).Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch)).TrimEnd('.', ' ');
        string stem = name.Split('.')[0].ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsDigit(stem[3]))
            name = "_" + name;
        return name.Length == 0 ? "file" : name;
    }

    private static LanMessage WireMessage(LanMessage message) => message with { FilePath = null };
    private static bool ValidId(string? id) => id is { Length: > 0 and <= 96 } &&
        id.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    private static string Part(string directory, int index) => Path.Combine(directory, FormattableString.Invariant($"{index:D6}.part"));
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static string Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var item) &&
        item.ValueKind == JsonValueKind.String ? item.GetString()! : "";

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0)
            return;
        await shutdown.CancelAsync().ConfigureAwait(false);
        listener.Stop();
        await acceptLoop.ConfigureAwait(false);
        await Task.WhenAll(active.Values.ToArray()).ConfigureAwait(false);
        CryptographicOperations.ZeroMemory(key);
        shutdown.Dispose();
        ProfileSnapshot.EnsureRealPath(stagingDirectory);
        Directory.Delete(stagingDirectory, recursive: true);
    }

    private sealed record Share(string Path, long ExpiresAt);
    private sealed class Upload(Chunk metadata, string directory)
    {
        public Chunk Metadata { get; } = metadata;
        public string Directory { get; } = directory;
        public HashSet<int> Parts { get; } = [];
        public long Bytes { get; set; }
    }
}
