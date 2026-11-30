using System.Buffers.Binary;
using System.IO;
using System.IO.Pipes;
using System.Text.Json;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Windows.Ipc;
using Xunit;

namespace YequToolCollection.Tests;

public sealed class RunnerIpcTests
{
    [Theory]
    [InlineData("hello", "hello")]
    [InlineData("clipboard-changed", "clipboard.changed")]
    [InlineData("activation-utf8", "activate")]
    [InlineData("gesture-started", "input.gesture.started")]
    [InlineData("gesture-released", "input.gesture.ended")]
    [InlineData("input-replace", "input.replace")]
    [InlineData("input-snapshot", "ok")]
    public async Task SharedGoldenFramesSurviveOneByteReads(string file, string type)
    {
        var bytes = await GoldenBytes(file);
        using var input = new FragmentedStream(bytes);
        var frame = Assert.IsType<Envelope>(await FrameCodec.ReadAsync(input));
        Assert.Equal(type, frame.Type);
        Assert.Null(await FrameCodec.ReadAsync(input));

        using var output = new MemoryStream();
        await FrameCodec.WriteAsync(output, frame);
        if (type == "activate")
        {
            Assert.Equal("截屏", frame.ReadPayload<Activation>().Command);
            output.Position = 0;
            Assert.Equal("截屏", (await FrameCodec.ReadAsync(output))!.ReadPayload<Activation>().Command);
        }
        else Assert.Equal(bytes, output.ToArray());
    }

    [Fact]
    public async Task GestureFixturesMatchTypedContracts()
    {
        var started = await GoldenFrame("gesture-started");
        Assert.Null(started.Id);
        Assert.Equal(new GestureStarted(17, new(-1280, -32), new(65540, 4321)),
            started.ReadPayload<GestureStarted>());

        var released = await GoldenFrame("gesture-released");
        Assert.Null(released.ReplyTo);
        Assert.Equal(new GestureEnded(17, "released", new(-1200, 16)), released.ReadPayload<GestureEnded>());

        var replace = await GoldenFrame("input-replace");
        Assert.Equal("replace-1", replace.Id);
        var configuration = replace.ReadPayload<InputConfiguration>();
        Assert.Equal(new HotkeyRegistration("yanzi.search", HotkeyModifiers.Alt, 32), Assert.Single(configuration.Hotkeys));
        Assert.Empty(configuration.Gestures);
        Assert.False(configuration.Recording);
        Assert.Equal(8L, configuration.Revision);
        var mouseHold = Assert.IsType<MouseHoldConfiguration>(configuration.MouseHold);
        Assert.Equal(new MouseHoldConfiguration(), mouseHold with { ExcludedProcesses = null });
        Assert.Equal("game.exe", Assert.Single(mouseHold.ExcludedProcesses!));

        var snapshot = await GoldenFrame("input-snapshot");
        Assert.Equal("snapshot-1", snapshot.ReplyTo);
        Assert.Equal(new InputSnapshot(8, false, true, 17), snapshot.ReadPayload<InputSnapshot>());
    }

    [Fact]
    public void LegacyInputConfigurationRemainsValidWithoutMouseHoldOrRevision()
    {
        var original = Envelope.Create("input.replace", new InputConfiguration([], [], true));
        var payload = original.Payload!.Value;
        Assert.False(payload.TryGetProperty("mouseHold", out _));
        Assert.False(payload.TryGetProperty("revision", out _));
        var configuration = original.ReadPayload<InputConfiguration>();
        Assert.True(configuration.Recording);
        Assert.Null(configuration.MouseHold);
        Assert.Null(configuration.Revision);
        Assert.Equal(new InputSnapshot(null, true, false), Envelope.Create("ok", new { recording = true, mouseHoldEnabled = false })
            .ReadPayload<InputSnapshot>());
    }

    [Fact]
    public async Task ControlRoutesTypedInputRequestsAndGestureNotifications()
    {
        string name = "YequToolCollection.Tests." + Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        using var server = Server(name, PipeTransmissionMode.Byte);
        await using var client = new RunnerClient(name);
        var started = new TaskCompletionSource<GestureStarted>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ended = new TaskCompletionSource<GestureEnded>(TaskCreationOptions.RunContinuationsAsynchronously);
        client.GestureStarted += value => started.TrySetResult(value);
        client.GestureEnded += value => ended.TrySetResult(value);

        var configuration = (await GoldenFrame("input-replace")).ReadPayload<InputConfiguration>();
        var replacement = client.ReplaceInputAsync(configuration, token);
        await server.WaitForConnectionAsync(token);
        var request = Assert.IsType<Envelope>(await FrameCodec.ReadAsync(server, token));
        Assert.Equal("input.replace", request.Type);
        Assert.True(JsonElement.DeepEquals((await GoldenFrame("input-replace")).Payload!.Value, request.Payload!.Value));
        await FrameCodec.WriteAsync(server, Envelope.Create("ok", new InputSnapshot(8, false, true), replyTo: request.Id), token);
        Assert.Equal(new InputSnapshot(8, false, true), await replacement);

        var conflict = client.ReplaceInputAsync(configuration with { Revision = 9 }, token);
        request = Assert.IsType<Envelope>(await FrameCodec.ReadAsync(server, token));
        await FrameCodec.WriteAsync(server, Envelope.Create("error", new ProtocolError("Alt+Space is already registered."),
            replyTo: request.Id), token);
        Assert.Contains("Alt+Space", (await Assert.ThrowsAsync<InvalidOperationException>(() => conflict)).Message);

        await FrameCodec.WriteAsync(server, await GoldenFrame("gesture-started"), token);
        Assert.Equal(new GestureStarted(17, new(-1280, -32), new(65540, 4321)), await started.Task.WaitAsync(token));
        var shown = client.ShowGestureAsync(new(17), token);
        request = Assert.IsType<Envelope>(await FrameCodec.ReadAsync(server, token));
        Assert.Equal("input.gesture.shown", request.Type);
        Assert.Equal(new GestureShown(17), request.ReadPayload<GestureShown>());
        await FrameCodec.WriteAsync(server, new(1, "ok", ReplyTo: request.Id), token);
        await shown;

        var snapshot = client.GetInputSnapshotAsync(token);
        request = Assert.IsType<Envelope>(await FrameCodec.ReadAsync(server, token));
        Assert.Equal("input.snapshot", request.Type);
        await FrameCodec.WriteAsync(server, (await GoldenFrame("input-snapshot")) with { ReplyTo = request.Id }, token);
        Assert.Equal(new InputSnapshot(8, false, true, 17), await snapshot);

        await FrameCodec.WriteAsync(server, await GoldenFrame("gesture-released"), token);
        Assert.Equal(new GestureEnded(17, "released", new(-1200, 16)), await ended.Task.WaitAsync(token));
        var dismiss = client.DismissGestureAsync(new(17), token);
        request = Assert.IsType<Envelope>(await FrameCodec.ReadAsync(server, token));
        Assert.Equal("input.gesture.dismiss", request.Type);
        Assert.Equal(new GestureDismiss(17), request.ReadPayload<GestureDismiss>());
        await FrameCodec.WriteAsync(server, new(1, "ok", ReplyTo: request.Id), token);
        await dismiss;
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1_048_577u)]
    [InlineData(uint.MaxValue)]
    public async Task InvalidFrameLengthsFailBeforeReadingBody(uint length)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, length);
        using var input = new FragmentedStream(bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(input).AsTask());
    }

    [Fact]
    public async Task TruncatedFrameAndInvalidEnvelopeFail()
    {
        using var truncated = new FragmentedStream([4, 0, 0, 0, (byte)'{']);
        await Assert.ThrowsAsync<EndOfStreamException>(() => FrameCodec.ReadAsync(truncated).AsTask());
        using var invalid = new FragmentedStream([2, 0, 0, 0, (byte)'{', (byte)'}']);
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(invalid).AsTask());
    }

    [Fact]
    public async Task InvalidUtf8InOpaquePayloadFails()
    {
        byte[] message = """{"version":1,"type":"activate","payload":{"command":"x"}}"""u8.ToArray();
        message[Array.IndexOf(message, (byte)'x')] = 0xff;
        byte[] frame = new byte[4 + message.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)message.Length);
        message.CopyTo(frame.AsSpan(4));
        using var input = new FragmentedStream(frame);
        await Assert.ThrowsAsync<InvalidDataException>(() => FrameCodec.ReadAsync(input).AsTask());
    }

    [Fact]
    public async Task ControlCorrelatesOutOfOrderResponsesHandlesPingAndReconnects()
    {
        string name = "YequToolCollection.Tests." + Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        var first = Server(name, PipeTransmissionMode.Byte);
        await using var client = new RunnerClient(name);
        var disconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.Disconnected += () => disconnected.TrySetResult();
        try
        {
            var one = client.RequestAsync("echo", new { value = 1 }, token);
            var two = client.RequestAsync("echo", new { value = 2 }, token);
            await first.WaitForConnectionAsync(token);
            var x = (await FrameCodec.ReadAsync(first, token))!;
            var y = (await FrameCodec.ReadAsync(first, token))!;
            await FrameCodec.WriteAsync(first, new(1, "ping", Id: "heartbeat"), token);
            var pong = (await FrameCodec.ReadAsync(first, token))!;
            Assert.Equal(("pong", "heartbeat"), (pong.Type, pong.ReplyTo));

            await FrameCodec.WriteAsync(first, new(1, "ok", ReplyTo: y.Id, Payload: y.Payload), token);
            await FrameCodec.WriteAsync(first, new(1, "ok", ReplyTo: x.Id, Payload: x.Payload), token);
            Assert.Equal(1, (await one).ReadPayload<Echo>().Value);
            Assert.Equal(2, (await two).ReadPayload<Echo>().Value);
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var abandoned = client.RequestAsync("echo", new Echo(3), cancel.Token);
            var pending = (await FrameCodec.ReadAsync(first, token))!;
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => abandoned);
            await FrameCodec.WriteAsync(first, new(1, "ok", ReplyTo: pending.Id, Payload: pending.Payload), token);
        }
        finally { first.Dispose(); }

        await disconnected.Task.WaitAsync(token);
        using var second = Server(name, PipeTransmissionMode.Byte);
        var reconnected = client.RequestAsync("echo", new Echo(4), token);
        await second.WaitForConnectionAsync(token);
        var next = (await FrameCodec.ReadAsync(second, token))!;
        await FrameCodec.WriteAsync(second, new(1, "ok", ReplyTo: next.Id, Payload: next.Payload), token);
        Assert.Equal(4, (await reconnected).ReadPayload<Echo>().Value);
    }

    [Fact]
    public async Task LegacyActivationUsesOnePascalCaseMessageAndBoundsItsSize()
    {
        string name = "YequToolCollection.Tests." + Guid.NewGuid();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var server = Server(name, PipeTransmissionMode.Message);
        var send = LegacyActivationClient.SendAsync(name, new("ActivateModule", "screenshot", "region"),
            TimeSpan.FromSeconds(10), deadline.Token);
        await server.WaitForConnectionAsync(deadline.Token);
        var buffer = new byte[LegacyActivationClient.MaximumMessageSize];
        int count = await server.ReadAsync(buffer, deadline.Token);
        Assert.True(server.IsMessageComplete);
        using var message = JsonDocument.Parse(buffer.AsMemory(0, count));
        Assert.Equal("ActivateModule", message.RootElement.GetProperty("Kind").GetString());
        Assert.Equal("region", message.RootElement.GetProperty("Command").GetString());
        await server.WriteAsync(new byte[] { 1 }, deadline.Token);
        Assert.True(await send);
        Assert.False(await LegacyActivationClient.SendAsync(name, new("ActivateModule", "screenshot", new string('x', 8192)),
            TimeSpan.FromSeconds(10), deadline.Token));
    }

    private static async Task<byte[]> GoldenBytes(string name) =>
        Convert.FromHexString((await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "protocol", name + ".hex"))).Trim());

    private static async Task<Envelope> GoldenFrame(string name)
    {
        using var stream = new MemoryStream(await GoldenBytes(name));
        return Assert.IsType<Envelope>(await FrameCodec.ReadAsync(stream));
    }

    private static NamedPipeServerStream Server(string name, PipeTransmissionMode mode) =>
        new(name, PipeDirection.InOut, 1, mode, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    private sealed record Echo(int Value);

    private sealed class FragmentedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(buffer.Length, 1)], cancellationToken);
    }
}
