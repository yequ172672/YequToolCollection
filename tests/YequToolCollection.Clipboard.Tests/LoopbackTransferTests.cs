using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class LoopbackTransferTests
{
    [Fact]
    public void MQTT_decoder_handles_plaintext_and_rejects_replayed_or_stale_encrypted_codes()
    {
        const long now = 1700000000000;
        var decoder = new MqttMessageDecoder();
        using var keys = TierE2eKeys.Parse(WebDavSyncTests.Key)!;
        byte[] code = Encrypted("fresh", now);
        Assert.Equal("987654", decoder.Decode("""{"content":987654}"""u8, null, now));
        Assert.Equal("plain code", decoder.Decode(" plain code "u8, null, now));
        Assert.Null(decoder.Decode("plain code"u8, keys, now));
        Assert.Null(decoder.Decode(code, null, now));
        Assert.Null(decoder.Decode(Encrypted("old", now - 600001), keys, now));
        Assert.Equal("987654", decoder.Decode(code, keys, now));
        Assert.Null(decoder.Decode(code, keys, now));

        byte[] Encrypted(string id, long stamp) => Encoding.UTF8.GetBytes("tze1:" + Convert.ToBase64String(
            keys.Seal(TierE2eKind.Mqtt, Encoding.UTF8.GetBytes($$"""{"id":"{{id}}","timestamp":{{stamp}},"msg":"987654"}"""))));
    }

    [Fact]
    public async Task MQTT_connects_subscribes_acknowledges_and_deduplicates_retained_delivery()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["mqtt_enabled"] = "true", ["mqtt_server"] = "127.0.0.1", ["mqtt_port"] = port.ToString(),
            ["mqtt_protocol"] = "mqtt://", ["mqtt_client_id"] = "fixture", ["mqtt_topic"] = "fixture/codes"
        });

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var delivered = new List<string>();
        var states = new List<MqttConnectionState>();
        var mqtt = new MqttCodeSync(storage.Settings, fixture.Clock);
        var observed = new List<MqttConnectionState>();
        mqtt.ConnectionStateChanged += state =>
        {
            Assert.Equal(state, mqtt.ConnectionState);
            observed.Add(state);
        };
        Task run = mqtt.RunAsync((message, _) => { delivered.Add(message); return Task.CompletedTask; }, states.Add, deadline.Token);
        try
        {
            using var peer = await listener.AcceptTcpClientAsync(deadline.Token);
            var wire = peer.GetStream();
            var connect = await ReadPacket(wire, deadline.Token);
            Assert.Equal(0x10, connect.Header);
            Assert.Equal("MQTT", Encoding.UTF8.GetString(connect.Body, 2, 4));
            Assert.Contains("fixture", Encoding.UTF8.GetString(connect.Body));
            await wire.WriteAsync(new byte[] { 0x20, 2, 0, 0 }, deadline.Token);

            var subscribe = await ReadPacket(wire, deadline.Token);
            Assert.Equal(0x82, subscribe.Header);
            Assert.Equal("fixture/codes", Encoding.UTF8.GetString(subscribe.Body, 4, subscribe.Body.Length - 5));
            await wire.WriteAsync(new byte[] { 0x90, 3, 0, 1, 1 }, deadline.Token);
            await Publish(1, "other/topic");
            await Publish(2, "fixture/codes");
            await Publish(3, "fixture/codes");

            async Task Publish(byte id, string topic)
            {
                var topicBytes = Encoding.UTF8.GetBytes(topic);
                byte[] payload = """{"msg":"012345"}"""u8.ToArray();
                byte[] packet = new byte[6 + topicBytes.Length + payload.Length];
                packet[0] = 0x33; // QoS 1, retained.
                packet[1] = (byte)(packet.Length - 2);
                BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(2), (ushort)topicBytes.Length);
                topicBytes.CopyTo(packet.AsSpan(4));
                packet[5 + topicBytes.Length] = id;
                payload.CopyTo(packet.AsSpan(6 + topicBytes.Length));
                await wire.WriteAsync(packet, deadline.Token);
                var ack = await ReadPacket(wire, deadline.Token);
                Assert.Equal(0x40, ack.Header);
                Assert.Equal(new byte[] { 0, id }, ack.Body);
            }
        }
        finally
        {
            await deadline.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal("012345", Assert.Single(delivered));
        Assert.Contains(MqttConnectionState.Connected, states);
        Assert.Equal(MqttConnectionState.Disabled, states[^1]);
        Assert.Equal(states, observed);
        Assert.Equal(64, (await storage.Settings.LoadAsync()).Get("mqtt_last_retained_sha256")!.Length);
    }

    [Fact]
    public async Task MQTT_reconnects_after_a_transport_drop_and_subscribes_again()
    {
        using var fixture = new TestProfile();
        await using var storage = await fixture.Open();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        await storage.Settings.SaveAsync(new Dictionary<string, string>
        {
            ["mqtt_enabled"] = "true", ["mqtt_server"] = "127.0.0.1",
            ["mqtt_port"] = ((IPEndPoint)listener.LocalEndpoint).Port.ToString(),
            ["mqtt_protocol"] = "mqtt://", ["mqtt_client_id"] = "reconnect", ["mqtt_topic"] = "fixture/reconnect"
        });
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var states = new List<MqttConnectionState>();
        var bothConnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int connected = 0;
        Task run = new MqttCodeSync(storage.Settings).RunAsync((_, _) => Task.CompletedTask, state =>
        {
            states.Add(state);
            if (state == MqttConnectionState.Connected && ++connected == 2)
                bothConnected.TrySetResult();
        }, deadline.Token);
        try
        {
            using (await HandshakeAsync()) { } // Close the socket after confirming subscription.
            using var reconnected = await HandshakeAsync();
            await bothConnected.Task.WaitAsync(deadline.Token);
        }
        finally
        {
            await deadline.CancelAsync();
            await run.WaitAsync(TimeSpan.FromSeconds(5));
        }
        Assert.Equal(new[] { MqttConnectionState.Connecting, MqttConnectionState.Connected, MqttConnectionState.Reconnecting,
            MqttConnectionState.Connecting, MqttConnectionState.Connected }, states.Take(5));
        Assert.Equal(MqttConnectionState.Disabled, states[^1]);

        async Task<TcpClient> HandshakeAsync()
        {
            var broker = await listener.AcceptTcpClientAsync(deadline.Token);
            try
            {
                var wire = broker.GetStream();
                Assert.Equal(0x10, (await ReadPacket(wire, deadline.Token)).Header);
                await wire.WriteAsync(new byte[] { 0x20, 2, 0, 0 }, deadline.Token);
                var subscription = await ReadPacket(wire, deadline.Token);
                Assert.Equal(0x82, subscription.Header);
                Assert.Equal("fixture/reconnect", Encoding.UTF8.GetString(subscription.Body, 4, subscription.Body.Length - 5));
                await wire.WriteAsync(new byte[] { 0x90, 3, 0, 1, 1 }, deadline.Token);
                return broker;
            }
            catch { broker.Dispose(); throw; }
        }
    }

    [Fact]
    public async Task LAN_pairing_authenticates_chat_websocket_and_file_batch_transfers()
    {
        using var fixture = new TestProfile();
        string received = Path.Combine(fixture.DirectoryPath, "received");
        await using var server = new LanTransferServer(IPAddress.Loopback, 0, received);
        var pairing = LanPairing.Parse(server.Pairing.QrPayload);
        Assert.Equal(server.Pairing, pairing);
        Assert.StartsWith("#k=", pairing.QrPayload.Fragment);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        using var client = new LanTransferClient(pairing, http);
        using var wrongKey = new LanTransferClient(pairing with { Key = TierE2eKeys.GenerateKey() }, http);
        using var wrongToken = new LanTransferClient(pairing with { Token = new string('0', 64) }, http);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Assert.ThrowsAsync<HttpRequestException>(
            () => wrongToken.PollAsync(cancellationToken: cancellation.Token))).StatusCode);
        await Assert.ThrowsAsync<InvalidDataException>(() => wrongKey.PollAsync(cancellationToken: cancellation.Token));

        var peers = new TaskCompletionSource<IReadOnlyList<LanPeer>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var messages = new TaskCompletionSource<LanMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task watch = client.WatchAsync("device-a", "Phone", list => peers.TrySetResult(list),
            item => messages.TrySetResult(item), cancellation.Token);
        try
        {
            Assert.Equal("Phone", Assert.Single(await peers.Task.WaitAsync(cancellation.Token)).Name);
            Assert.Equal("device-a", Assert.Single(server.Peers).Id);
            var sent = server.SendText("desktop chat");
            Assert.Equal(sent, await messages.Task.WaitAsync(cancellation.Token));
            await client.SendTextAsync("peer chat", "device-a", "Phone", cancellation.Token);
            var chat = Assert.Single(await client.PollAsync(sent.Id, cancellation.Token));
            Assert.Equal(("in", "peer chat", "Phone"), (chat.Direction, chat.Content, chat.SenderName));

            string one = Path.Combine(fixture.DirectoryPath, "large.bin");
            string two = Path.Combine(fixture.DirectoryPath, "small.txt");
            byte[] large = new byte[LanTransferProtocol.ChunkSize + 17];
            new Random(42).NextBytes(large);
            await File.WriteAllBytesAsync(one, large, cancellation.Token);
            await File.WriteAllTextAsync(two, "small contents", cancellation.Token);
            await client.UploadAsync([one, two], "device-a", "Phone", cancellationToken: cancellation.Token);
            Assert.Equal(large, await File.ReadAllBytesAsync(Path.Combine(received, "large.bin"), cancellation.Token));
            Assert.Equal("small contents", await File.ReadAllTextAsync(Path.Combine(received, "small.txt"), cancellation.Token));
            var uploaded = await client.PollAsync(chat.Id, cancellation.Token);
            Assert.Equal(2, uploaded.Count);
            Assert.All(uploaded, item => { Assert.Equal(uploaded[0].BatchId, item.BatchId); Assert.Null(item.FilePath); });

            string single = Path.Combine(fixture.DirectoryPath, "download.bin");
            await client.DownloadAsync(uploaded[0].Content, single, cancellation.Token);
            Assert.Equal(large, await File.ReadAllBytesAsync(single, cancellation.Token));
            var offer = server.ShareFiles([one, two], "Example batch");
            var package = await client.PrepareBatchAsync(offer[0].BatchId!, cancellation.Token);
            Assert.Equal("Example batch.zip", package.Name);
            string zip = Path.Combine(fixture.DirectoryPath, "package.zip");
            await client.DownloadAsync(package.Url, zip, cancellation.Token);
            using var archive = ZipFile.OpenRead(zip);
            Assert.Equal(new[] { "large.bin", "small.txt" }, archive.Entries.Select(entry => entry.FullName));
            await using var entry = archive.GetEntry("large.bin")!.Open();
            using var buffer = new MemoryStream();
            await entry.CopyToAsync(buffer, cancellation.Token);
            Assert.Equal(large, buffer.ToArray());
        }
        finally
        {
            await cancellation.CancelAsync();
            await watch.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public void LAN_frames_bind_kind_index_final_flag_and_authentication_tag()
    {
        byte[] key = LanTransferProtocol.DecodeKey(WebDavSyncTests.Key);
        string kind = LanTransferProtocol.DownloadKind(1, true);
        byte[] frame = LanTransferProtocol.Seal(key, kind, "fixture"u8);
        Assert.Equal("fixture"u8.ToArray(), LanTransferProtocol.Open(key, kind, frame));
        Assert.Throws<InvalidDataException>(() => LanTransferProtocol.Open(key, LanTransferProtocol.DownloadKind(0, true), frame));
        Assert.Throws<InvalidDataException>(() => LanTransferProtocol.Open(key, LanTransferProtocol.DownloadKind(1, false), frame));
        frame[^1] ^= 1;
        Assert.Throws<InvalidDataException>(() => LanTransferProtocol.Open(key, kind, frame));
    }

    [Fact]
    public async Task LAN_interrupted_download_does_not_publish_or_replace_a_file()
    {
        using var fixture = new TestProfile();
        const string share = "fixture";
        var pairing = new LanPairing(new Uri("http://127.0.0.1:12345"), "test-token", WebDavSyncTests.Key);
        byte[] key = LanTransferProtocol.DecodeKey(pairing.Key);
        byte[] nonfinal = LanTransferProtocol.Seal(key, LanTransferProtocol.DownloadKind(0, false),
            new byte[LanTransferProtocol.ChunkSize]);
        byte[] response = new byte[4 + nonfinal.Length];
        BinaryPrimitives.WriteInt32BigEndian(response, nonfinal.Length);
        nonfinal.CopyTo(response.AsSpan(4));
        using var http = new HttpClient(new FixtureHttp((request, _) =>
        {
            Assert.Equal($"/s/download/{share}", request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(response) });
        }));
        using var client = new LanTransferClient(pairing, http);
        string destination = Path.Combine(fixture.DirectoryPath, "existing.txt");
        await File.WriteAllTextAsync(destination, "preserve");
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(share, destination));
        Assert.Equal("preserve", await File.ReadAllTextAsync(destination));
        Assert.Equal(destination, Assert.Single(Directory.EnumerateFiles(fixture.DirectoryPath)));
    }

    private static async Task<(byte Header, byte[] Body)> ReadPacket(Stream wire, CancellationToken token)
    {
        byte[] header = new byte[2];
        await wire.ReadExactlyAsync(header, token);
        Assert.True(header[1] < 128);
        byte[] body = new byte[header[1]];
        await wire.ReadExactlyAsync(body, token);
        return (header[0], body);
    }
}
