using System.Buffers.Binary;
using System.IO;
using System.Text;
using System.Text.Json;
using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.Windows.Ipc;

public static class FrameCodec
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static async ValueTask<Envelope?> ReadAsync(Stream stream, CancellationToken cancellationToken = default)
    {
        var header = new byte[sizeof(uint)];
        if (await stream.ReadAsync(header.AsMemory(0, 1), cancellationToken).ConfigureAwait(false) == 0)
            return null;
        await stream.ReadExactlyAsync(header.AsMemory(1), cancellationToken).ConfigureAwait(false);
        uint length = BinaryPrimitives.ReadUInt32LittleEndian(header);
        if (length is 0 or > Envelope.MaximumFrameSize) throw new InvalidDataException("Invalid IPC frame length.");

        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        try
        {
            _ = StrictUtf8.GetCharCount(body);
            var envelope = JsonSerializer.Deserialize<Envelope>(body, Envelope.Json);
            if (envelope?.IsValid() != true) throw new InvalidDataException("Invalid IPC envelope.");
            return envelope;
        }
        catch (Exception exception) when (exception is JsonException or DecoderFallbackException)
        {
            throw new InvalidDataException("Invalid UTF-8 IPC JSON.", exception);
        }
    }

    public static ValueTask WriteAsync(Stream stream, Envelope envelope, CancellationToken cancellationToken = default)
    {
        if (!envelope.IsValid()) throw new InvalidDataException("Invalid IPC envelope.");
        byte[] body = JsonSerializer.SerializeToUtf8Bytes(envelope, Envelope.Json);
        if (body.Length > Envelope.MaximumFrameSize) throw new InvalidDataException("Invalid IPC frame length.");

        var frame = new byte[sizeof(uint) + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)body.Length);
        body.CopyTo(frame.AsSpan(sizeof(uint)));
        // Stream.WriteAsync writes the entire supplied buffer or fails. A pipe uses byte mode.
        return stream.WriteAsync(frame.AsMemory(), cancellationToken);
    }
}
