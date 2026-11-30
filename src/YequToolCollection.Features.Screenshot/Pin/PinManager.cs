using System.Text.Json;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Pin;

public sealed class PinManager : IPinManager
{
    private const uint ImageSignature = 0x31475042; // BPG1
    private const int HeaderSize = 32;
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string directory;
    private readonly string manifest;
    private readonly SemaphoreSlim writeGate = new(1, 1);
    private PinStore state;

    public PinManager(string profileDirectory)
    {
        directory = Path.Combine(Path.GetFullPath(profileDirectory), "screenshot");
        manifest = Path.Combine(directory, "pins.json");
        state = Load();
    }

    public IReadOnlyList<PinItemState> History => Array.AsReadOnly(Volatile.Read(ref state).History);

    public IReadOnlyList<PinItemState> ActivePins
    {
        get
        {
            var snapshot = Volatile.Read(ref state);
            return snapshot.History.Where(item => snapshot.Open.Contains(item.Id)).ToArray();
        }
    }

    public async Task<PinItemState> PinAsync(CaptureResult capture, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(capture);
        var id = Guid.NewGuid();
        var bounds = capture.DesktopBounds with { Width = capture.Image.Width, Height = capture.Image.Height };
        var item = new PinItemState(id, Path.Combine("pins", id.ToString("N") + ".bgra"), bounds,
            1, 1, false, false, true);
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string path = ResolveImagePath(item);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                await WriteImageAsync(path, capture.Image, cancellationToken).ConfigureAwait(false);
                Commit(new([item, ..state.History], [..state.Open, id]), cancellationToken);
                return item;
            }
            catch
            {
                File.Delete(path);
                throw;
            }
        }
        finally { writeGate.Release(); }
    }

    public async Task RestoreAsync(PinItemState item, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(item);
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = Find(item.Id);
            if (!File.Exists(ResolveImagePath(saved))) throw new FileNotFoundException("The saved pin image is missing.");
            if (!state.Open.Contains(saved.Id))
                Commit(state with { Open = [..state.Open, saved.Id] }, cancellationToken);
        }
        finally { writeGate.Release(); }
    }

    public async Task UpdateAsync(PinItemState item, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(item);
        Validate(item);
        await writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var saved = Find(item.Id);
            if (!string.Equals(saved.ImagePath, item.ImagePath, StringComparison.Ordinal))
                throw new ArgumentException("A pin's image path cannot be changed.", nameof(item));
            Commit(state with { History = state.History.Select(pin => pin.Id == item.Id ? item : pin).ToArray() },
                cancellationToken);
        }
        finally { writeGate.Release(); }
    }

    public void Close(Guid id)
    {
        writeGate.Wait();
        try
        {
            if (state.Open.Contains(id))
                Commit(state with { Open = state.Open.Where(open => open != id).ToArray() }, default);
        }
        finally { writeGate.Release(); }
    }

    public async Task<BgraImage> ReadImageAsync(Guid id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var item = Find(id);
        await using var stream = new FileStream(ResolveImagePath(item), FileMode.Open, FileAccess.Read, FileShare.Read,
            81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
        byte[] header = new byte[HeaderSize];
        await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
        using var reader = new BinaryReader(new MemoryStream(header));
        if (reader.ReadUInt32() != ImageSignature) throw new InvalidDataException("The pin image format is invalid.");
        int width = reader.ReadInt32(), height = reader.ReadInt32(), stride = reader.ReadInt32();
        double dpiX = reader.ReadDouble(), dpiY = reader.ReadDouble();
        long size = (long)stride * height;
        if (width <= 0 || height <= 0 || stride < (long)width * 4 || size > Array.MaxLength
            || size != stream.Length - HeaderSize)
            throw new InvalidDataException("The pin image size is invalid.");
        var pixels = new byte[(int)size];
        await stream.ReadExactlyAsync(pixels, cancellationToken).ConfigureAwait(false);
        return new(pixels, width, height, stride, dpiX, dpiY);
    }

    private static async Task WriteImageAsync(string path, BgraImage image, CancellationToken token)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            81920, FileOptions.Asynchronous);
        using var header = new MemoryStream(HeaderSize);
        using var writer = new BinaryWriter(header);
        writer.Write(ImageSignature);
        writer.Write(image.Width);
        writer.Write(image.Height);
        writer.Write(image.Stride);
        writer.Write(image.DpiX);
        writer.Write(image.DpiY);
        await stream.WriteAsync(header.GetBuffer().AsMemory(0, HeaderSize), token).ConfigureAwait(false);
        await stream.WriteAsync(image.Pixels.AsMemory(0, image.Stride * image.Height), token).ConfigureAwait(false);
        stream.Flush(flushToDisk: true);
    }

    private PinItemState Find(Guid id) => Volatile.Read(ref state).History.FirstOrDefault(item => item.Id == id)
        ?? throw new KeyNotFoundException($"Pin '{id}' is not in this profile.");

    private string ResolveImagePath(PinItemState item)
    {
        string name = item.Id.ToString("N") + ".bgra";
        if (item.ImagePath?.Replace('\\', '/') != "pins/" + name)
            throw new InvalidDataException("The pin image path is invalid.");
        return Path.Combine(directory, "pins", name);
    }

    private static void Validate(PinItemState item)
    {
        if (item.Id == Guid.Empty || item.Bounds.Width <= 0 || item.Bounds.Height <= 0
            || !double.IsFinite(item.Zoom) || item.Zoom <= 0
            || !double.IsFinite(item.Opacity) || item.Opacity < 0 || item.Opacity > 1)
            throw new ArgumentException("The pin state is invalid.", nameof(item));
    }

    private PinStore Load()
    {
        PinStore value;
        try
        {
            value = JsonSerializer.Deserialize<PinStore>(File.ReadAllText(manifest), Json)
                ?? throw new InvalidDataException("The pin manifest is empty.");
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return new([], []);
        }
        if (value.History is null || value.Open is null)
            throw new InvalidDataException("The pin manifest is incomplete.");
        var ids = new HashSet<Guid>();
        foreach (var item in value.History)
        {
            if (item is null) throw new InvalidDataException("The pin manifest has an empty entry.");
            Validate(item);
            ResolveImagePath(item);
            if (!ids.Add(item.Id)) throw new InvalidDataException("The pin manifest has duplicate IDs.");
        }
        if (value.Open.Distinct().Count() != value.Open.Length || value.Open.Any(id => !ids.Contains(id)))
            throw new InvalidDataException("The pin manifest has invalid open pin IDs.");
        return value;
    }

    private void Commit(PinStore next, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, $"pins-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next, Json);
                stream.Flush(flushToDisk: true);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, manifest, overwrite: true);
            Volatile.Write(ref state, next);
        }
        finally { File.Delete(temporary); }
    }

    private sealed record PinStore(PinItemState[] History, Guid[] Open);
}
