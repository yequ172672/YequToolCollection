using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public enum MqttConnectionState { Disabled, Connecting, Connected, Reconnecting }

public sealed class MqttCodeSync(ISettingsStore settings, IClock? clock = null)
{
    private const int MaxPacket = 1024 * 1024;
    private const string RetainedKey = "mqtt_last_retained_sha256";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly IClock time = clock ?? new SystemClock();
    private readonly MqttMessageDecoder decoder = new();
    private int running, connectionState;

    public MqttConnectionState ConnectionState => (MqttConnectionState)Volatile.Read(ref connectionState);
    public event Action<MqttConnectionState>? ConnectionStateChanged;

    public async Task RunAsync(Func<string, CancellationToken, Task> received,
        Action<MqttConnectionState>? status = null, CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref running, 1) != 0)
            throw new InvalidOperationException("MQTT is already running for this profile.");
        try
        {
            int attempts = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                var config = await settings.LoadAsync(cancellationToken).ConfigureAwait(false);
                if (!config.Enabled("mqtt_enabled") || string.IsNullOrWhiteSpace(config.Get("mqtt_server")))
                {
                    return;
                }
                Publish(MqttConnectionState.Connecting);
                using var keys = TierE2eKeys.FromSettings(config);
                var endpoint = await ReadEndpointAsync(config, cancellationToken).ConfigureAwait(false);
                string retained = config.Get(RetainedKey) ?? "";
                long started = Environment.TickCount64;
                try
                {
                    await ReceiveAsync(endpoint, message: async (payload, isRetained, token) =>
                    {
                        string fingerprint = isRetained ? Convert.ToHexStringLower(SHA256.HashData(payload)) : "";
                        if (isRetained && fingerprint == retained)
                            return;
                        string? text = decoder.Decode(payload, keys, time.UnixTimeMilliseconds);
                        if (text is null)
                            return;
                        await received(text, token).ConfigureAwait(false);
                        if (isRetained)
                        {
                            await settings.SaveAsync(new Dictionary<string, string> { [RetainedKey] = fingerprint }, token).ConfigureAwait(false);
                            retained = fingerprint;
                        }
                    }, connected: () => Publish(MqttConnectionState.Connected), cancellationToken).ConfigureAwait(false);
                }
                catch (Exception error) when (error is IOException or SocketException or System.Security.Authentication.AuthenticationException
                    or WebSocketException or TimeoutException || error is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;
                    Publish(MqttConnectionState.Reconnecting);
                    attempts = Environment.TickCount64 - started >= 60_000 ? 0 : Math.Min(attempts + 1, 5);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(60, 5 << Math.Max(0, attempts - 1))),
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            Publish(MqttConnectionState.Disabled);
            Interlocked.Exchange(ref running, 0);
        }

        void Publish(MqttConnectionState state)
        {
            Volatile.Write(ref connectionState, (int)state);
            Notify(status);
            if (ConnectionStateChanged is { } handlers)
                foreach (Action<MqttConnectionState> handler in handlers.GetInvocationList())
                    Notify(handler);

            void Notify(Action<MqttConnectionState>? handler)
            {
                try { handler?.Invoke(state); }
                catch (Exception error) { System.Diagnostics.Trace.TraceWarning("MQTT status callback failed: {0}", error.GetType().Name); }
            }
        }
    }

    private async Task<Endpoint> ReadEndpointAsync(AppSettings config, CancellationToken token)
    {
        if (config.UnavailableKeys.Contains("mqtt_username") || config.UnavailableKeys.Contains("mqtt_password"))
            throw new InvalidDataException("Stored MQTT credentials are unavailable.");
        string server = config.Get("mqtt_server")!.Trim();
        string scheme = (config.Get("mqtt_protocol") ?? "wss://").Trim().TrimEnd(':', '/').ToLowerInvariant();
        if (scheme is not ("mqtt" or "mqtts" or "ws" or "wss"))
            throw new InvalidDataException("Invalid MQTT protocol.");
        if (!Uri.TryCreate(server.Contains("://", StringComparison.Ordinal) ? server : "mqtt://" + server, UriKind.Absolute,
                out var authority) || authority.Host.Length == 0 || authority.UserInfo.Length > 0)
            throw new InvalidDataException("Invalid MQTT broker address.");
        int port = Math.Clamp(config.Integer("mqtt_port", scheme is "mqtts" or "wss" ? 443 : 1883), 1, 65535);
        string path = config.Get("mqtt_ws_path")?.Trim() ?? "/mqtt";
        if (!path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("Invalid MQTT WebSocket path.");
        string topic = config.Get("mqtt_topic")?.Trim() ?? "";
        string id = config.Get("mqtt_client_id")?.Trim() ?? "";
        var changes = new Dictionary<string, string>();
        if (topic.Length == 0)
            changes["mqtt_topic"] = topic = "tiez/tiez_" + Guid.NewGuid().ToString("N");
        if (id.Length == 0)
        {
            const string deviceId = "clipboardplus.mqtt_client_id";
            id = config.Get(deviceId) ?? "";
            if (id.Length == 0)
                changes[deviceId] = id = "tiez_" + Guid.NewGuid().ToString("N")[..16];
        }
        if (changes.Count != 0)
            await settings.SaveAsync(changes, token).ConfigureAwait(false);
        if (topic.IndexOfAny(['+', '#', '\0']) >= 0)
            throw new InvalidDataException("The verification-code topic must name a single MQTT channel.");
        return new(new UriBuilder(scheme, authority.IdnHost, port, path).Uri, id, topic,
            config.Get("mqtt_username") ?? "", config.Get("mqtt_password") ?? "");
    }

    private static async Task ReceiveAsync(Endpoint endpoint,
        Func<byte[], bool, CancellationToken, Task> message, Action connected, CancellationToken cancellationToken)
    {
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        await using var connection = await OpenAsync(endpoint.Uri, handshake.Token).ConfigureAwait(false);
        using (var body = new MemoryStream())
        {
            WriteString(body, "MQTT");
            body.WriteByte(4);
            byte flags = 2; // Clean Session
            if (endpoint.Username.Length != 0 || endpoint.Password.Length != 0) flags |= 0x80;
            if (endpoint.Password.Length != 0) flags |= 0x40;
            body.WriteByte(flags);
            body.WriteByte(0);
            body.WriteByte(30);
            WriteString(body, endpoint.ClientId);
            if ((flags & 0x80) != 0) WriteString(body, endpoint.Username);
            if ((flags & 0x40) != 0) WriteString(body, endpoint.Password);
            await SendAsync(connection, 0x10, body.ToArray(), handshake.Token).ConfigureAwait(false);
        }
        var reply = await ReadAsync(connection, handshake.Token).ConfigureAwait(false);
        if (reply.Header != 0x20 || reply.Body is not [0, 0])
            throw new IOException("The MQTT broker refused the connection.");
        using (var body = new MemoryStream())
        {
            body.Write([0, 1]);
            WriteString(body, endpoint.Topic);
            body.WriteByte(1);
            await SendAsync(connection, 0x82, body.ToArray(), handshake.Token).ConfigureAwait(false);
        }
        reply = await ReadAsync(connection, handshake.Token).ConfigureAwait(false);
        if (reply.Header != 0x90 || reply.Body is not [0, 1, 0 or 1])
            throw new IOException("The MQTT broker refused the verification-code subscription.");
        connected();
        bool waitingForPing = false;
        Task<(byte Header, byte[] Body)> read = ReadAsync(connection, cancellationToken);
        try
        {
            while (true)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                Task timer = Task.Delay(TimeSpan.FromSeconds(15), idle.Token);
                if (await Task.WhenAny(read, timer).ConfigureAwait(false) == timer)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (waitingForPing)
                        throw new TimeoutException("The MQTT broker did not answer a keepalive.");
                    await SendAsync(connection, 0xc0, [], cancellationToken).ConfigureAwait(false);
                    waitingForPing = true;
                    continue;
                }
                idle.Cancel();
                reply = await read.ConfigureAwait(false);
                if (reply.Header == 0xd0)
                    waitingForPing = false;
                if ((reply.Header >> 4) == 3)
                {
                    var (topic, id, payload) = UnpackPublish(reply);
                    if (string.Equals(topic, endpoint.Topic, StringComparison.Ordinal))
                        await message(payload, (reply.Header & 1) != 0, cancellationToken).ConfigureAwait(false);
                    if (id.Length != 0)
                        await SendAsync(connection, 0x40, id, cancellationToken).ConfigureAwait(false);
                }
                read = ReadAsync(connection, cancellationToken);
            }
        }
        finally
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            try { _ = await read.ConfigureAwait(false); }
            catch (Exception error) when (error is IOException or OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        }
    }

    private static (string Topic, byte[] Id, byte[] Payload) UnpackPublish((byte Header, byte[] Body) packet)
    {
        byte[] body = packet.Body;
        int qos = packet.Header >> 1 & 3;
        if (body.Length < 2 || qos > 1)
            throw new InvalidDataException("Invalid MQTT publish packet.");
        int size = BinaryPrimitives.ReadUInt16BigEndian(body);
        int offset = size + 2, idSize = qos == 0 ? 0 : 2;
        if (size == 0 || offset + idSize > body.Length)
            throw new InvalidDataException("Invalid MQTT publish packet.");
        try { return (Utf8.GetString(body, 2, size), body[offset..(offset + idSize)], body[(offset + idSize)..]); }
        catch (DecoderFallbackException error) { throw new InvalidDataException("Invalid MQTT topic encoding.", error); }
    }

    private static async Task<(byte Header, byte[] Body)> ReadAsync(Stream stream, CancellationToken token)
    {
        byte[] next = new byte[1];
        await stream.ReadExactlyAsync(next, token).ConfigureAwait(false);
        byte header = next[0];
        int length = 0;
        for (int index = 0; index < 4; index++)
        {
            await stream.ReadExactlyAsync(next, token).ConfigureAwait(false);
            length += (next[0] & 127) << (7 * index);
            if (length > MaxPacket)
                throw new InvalidDataException("MQTT packet exceeds the size limit.");
            if ((next[0] & 128) == 0)
            {
                byte[] body = new byte[length];
                await stream.ReadExactlyAsync(body, token).ConfigureAwait(false);
                return (header, body);
            }
        }
        throw new InvalidDataException("Invalid MQTT packet length.");
    }

    private static Task SendAsync(Stream stream, byte header, byte[] body, CancellationToken token)
    {
        using var packet = new MemoryStream(body.Length + 5);
        packet.WriteByte(header);
        int remainder = body.Length;
        do
        {
            int digit = remainder & 127;
            remainder >>= 7;
            packet.WriteByte((byte)(digit | (remainder > 0 ? 128 : 0)));
        } while (remainder > 0);
        packet.Write(body);
        return stream.WriteAsync(packet.ToArray(), token).AsTask();
    }

    private static void WriteString(Stream stream, string value)
    {
        byte[] bytes = Utf8.GetBytes(value);
        if (bytes.Length > ushort.MaxValue || value.Contains('\0'))
            throw new ArgumentException("Invalid MQTT string.");
        Span<byte> length = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)bytes.Length);
        stream.Write(length);
        stream.Write(bytes);
    }

    private static async Task<Stream> OpenAsync(Uri uri, CancellationToken token)
    {
        if (uri.Scheme is "ws" or "wss")
        {
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.AddSubProtocol("mqtt");
                await socket.ConnectAsync(uri, token).ConfigureAwait(false);
                return new WebSocketStream(socket);
            }
            catch { socket.Dispose(); throw; }
        }
        var tcp = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try { await tcp.ConnectAsync(uri.IdnHost, uri.Port, token).ConfigureAwait(false); }
        catch { tcp.Dispose(); throw; }
        var network = new NetworkStream(tcp, ownsSocket: true);
        if (uri.Scheme == "mqtt")
            return network;
        var tls = new SslStream(network);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = uri.IdnHost }, token).ConfigureAwait(false);
            return tls;
        }
        catch { await tls.DisposeAsync().ConfigureAwait(false); throw; }
    }

    private sealed record Endpoint(Uri Uri, string ClientId, string Topic, string Username, string Password);

    private sealed class WebSocketStream(ClientWebSocket socket) : Stream
    {
        public override bool CanRead => true;
        public override bool CanWrite => true;
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            while (true)
            {
                var message = await socket.ReceiveAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (message.MessageType == WebSocketMessageType.Close)
                    return 0;
                if (message.MessageType != WebSocketMessageType.Binary)
                    throw new InvalidDataException("MQTT WebSocket messages must be binary.");
                if (message.Count != 0)
                    return message.Count;
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            socket.SendAsync(buffer, WebSocketMessageType.Binary, endOfMessage: true, cancellationToken);
        protected override void Dispose(bool disposing)
        {
            if (disposing) socket.Dispose();
            base.Dispose(disposing);
        }
    }
}

internal sealed class MqttMessageDecoder
{
    private const string Prefix = "tze1:";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly Queue<string> replayOrder = new();
    private readonly HashSet<string> replayed = new(StringComparer.Ordinal);

    public string? Decode(ReadOnlySpan<byte> payload, TierE2eKeys? keys, long now)
    {
        string text;
        try
        {
            text = Utf8.GetString(payload).Trim();
            if (keys is null)
            {
                if (text.StartsWith(Prefix, StringComparison.Ordinal))
                    return null;
            }
            else
            {
                if (!text.StartsWith(Prefix, StringComparison.Ordinal))
                    return null;
                byte[]? clear = keys.Open(TierE2eKind.Mqtt, Convert.FromBase64String(text[Prefix.Length..]));
                if (clear is null)
                    return null;
                try { text = Utf8.GetString(clear).Trim(); }
                finally { CryptographicOperations.ZeroMemory(clear); }
            }
            if (text.Length == 0)
                return null;
            using var doc = JsonDocument.Parse(text);
            var json = doc.RootElement;
            if (keys is not null)
            {
                if (json.ValueKind != JsonValueKind.Object || !json.TryGetProperty("timestamp", out var stamp) ||
                    stamp.ValueKind != JsonValueKind.Number || !stamp.TryGetInt64(out long timestamp) ||
                    Math.Abs((decimal)now - timestamp) > 600_000 || !json.TryGetProperty("id", out var id) ||
                    id.ValueKind != JsonValueKind.String || id.GetString() is not { Length: > 0 and <= 256 } idText ||
                    !Remember(idText))
                    return null;
            }
            if (json.ValueKind == JsonValueKind.Object)
                foreach (string name in new[] { "msg", "content", "body", "text", "message" })
                    if (json.TryGetProperty(name, out var value))
                    {
                        if (value.ValueKind == JsonValueKind.String) return value.GetString();
                        if (value.ValueKind is JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False) return value.GetRawText();
                    }
            return text;
        }
        catch (JsonException) when (keys is null)
        {
            try { return Utf8.GetString(payload).Trim(); }
            catch (DecoderFallbackException) { return null; }
        }
        catch (Exception error) when (error is JsonException or DecoderFallbackException or FormatException) { return null; }
    }

    private bool Remember(string id)
    {
        if (!replayed.Add(id))
            return false;
        replayOrder.Enqueue(id);
        if (replayOrder.Count > 512)
            replayed.Remove(replayOrder.Dequeue());
        return true;
    }
}
