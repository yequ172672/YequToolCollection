using System.Buffers.Binary;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

public sealed class Win32UiSound : IUiSound, IAsyncDisposable
{
    private static readonly Lazy<byte[]> Copy = new(() => Asset("copy"));
    private static readonly Lazy<byte[]> Paste = new(() => Asset("paste"));
    private readonly Channel<(UiSoundKind Kind, double Volume)> pending = Channel.CreateBounded<(UiSoundKind, double)>(
        new BoundedChannelOptions(4) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly Task worker;

    public Win32UiSound() : this(wave => _ = PlaySound(wave, 0, 0x0004 | 0x0002)) { }

    internal Win32UiSound(Action<byte[]> play) => worker = Task.Run(async () =>
    {
        await foreach (var sound in pending.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                if (sound.Kind == UiSoundKind.Paste)
                    await Task.Delay(60).ConfigureAwait(false);
                byte[] wave = sound.Kind == UiSoundKind.Paste ? Paste.Value : Copy.Value;
                if (sound.Volume < 1)
                    wave = Scale(wave, sound.Volume);
                play(wave);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or ExternalException)
            {
                System.Diagnostics.Trace.TraceWarning("Clipboard audio playback failed: {0}", error.GetType().Name);
            }
        }
    });

    public void Play(UiSoundKind kind, AppSettings settings)
    {
        if (!settings.Enabled("app.sound_enabled") || kind == UiSoundKind.Paste && !settings.Enabled("app.sound_paste_enabled"))
            return;
        double volume = double.TryParse(settings.Get("app.sound_volume"), NumberStyles.Float, CultureInfo.InvariantCulture, out double value)
            && double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 1;
        Play(kind, volume);
    }

    public void Play(UiSoundKind kind, double volume)
    {
        if (double.IsFinite(volume) && volume > 0)
            pending.Writer.TryWrite((kind, Math.Min(1, volume)));
    }

    internal static byte[] Scale(byte[] original, double volume)
    {
        var bytes = (byte[])original.Clone();
        if (bytes.Length < 12 || !bytes.AsSpan(0, 4).SequenceEqual("RIFF"u8) || !bytes.AsSpan(8, 4).SequenceEqual("WAVE"u8))
            throw new InvalidDataException("Invalid sound resource.");
        for (int offset = 12; offset <= bytes.Length - 8;)
        {
            int length = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(offset + 4));
            if (length < 0 || length > bytes.Length - offset - 8)
                break;
            if (bytes.AsSpan(offset, 4).SequenceEqual("data"u8))
            {
                for (int index = offset + 8; index < offset + 8 + length - 1; index += 2)
                {
                    var sample = bytes.AsSpan(index, 2);
                    BinaryPrimitives.WriteInt16LittleEndian(sample, (short)(BinaryPrimitives.ReadInt16LittleEndian(sample) * volume));
                }
                return bytes;
            }
            offset += 8 + length + (length & 1);
        }
        throw new InvalidDataException("The sound resource has no PCM samples.");
    }

    internal static byte[] Asset(string name)
    {
        using var source = typeof(Win32UiSound).Assembly.GetManifestResourceStream(
            $"YequToolCollection.Features.Clipboard.Infrastructure.Sounds.{name}.wav") ?? throw new FileNotFoundException("Clipboard sound resource.");
        using var bytes = new MemoryStream();
        source.CopyTo(bytes);
        return bytes.ToArray();
    }

    public async ValueTask DisposeAsync()
    {
        pending.Writer.TryComplete();
        await worker.ConfigureAwait(false);
    }

    [DllImport("winmm.dll", EntryPoint = "PlaySoundW", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PlaySound(byte[] sound, nint module, uint flags);
}
