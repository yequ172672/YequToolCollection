using System.Net;
using System.Threading.Channels;

namespace YequToolCollection.Features.Clipboard.Core;

public enum CaptureChangeKind { Saved, CountRetention, ImageRetention, Failed }
public sealed record CaptureSaveResult(long Id, int Removed);
public sealed record CapturePipelineChange(CaptureChangeKind Kind, uint Sequence = 0, long Id = 0, int Removed = 0,
    Exception? Error = null);

public sealed class CapturePipelineService : IAsyncDisposable
{
    private readonly IClipboardPort clipboard;
    private readonly IHistoryStore history;
    private readonly ISettingsStore settings;
    private readonly IClock clock;
    private readonly ClipboardEchoGuard? echoes;
    private readonly IUiSound? sound;
    private readonly Channel<(ClipboardChange Change, int Generation)> changes = Channel.CreateBounded<(ClipboardChange, int)>(
        new BoundedChannelOptions(32) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly CancellationTokenSource shutdown = new();
    private readonly Task worker;
    private readonly Task imageSweep;
    private uint? lastSequence;
    private int pauseGeneration;

    public CapturePipelineService(IClipboardPort clipboard, IHistoryStore history, ISettingsStore settings,
        IClock clock, IClipboardPipelineHistory? sessionHistory = null, TimeSpan? sweepInterval = null,
        ClipboardEchoGuard? echoes = null, IUiSound? sound = null)
    {
        this.clipboard = clipboard;
        this.history = history;
        this.settings = settings;
        this.clock = clock;
        this.echoes = echoes;
        this.sound = sound;
        SessionHistory = sessionHistory ?? new SessionClipboardHistory(settings, clock);
        worker = Task.Run(ProcessAsync);
        imageSweep = Task.Run(() => SweepAsync(sweepInterval ?? TimeSpan.FromMinutes(1)));
    }

    public event Action<CapturePipelineChange>? Changed;
    public IClipboardPipelineHistory SessionHistory { get; }

    public bool IsPaused
    {
        get => (Volatile.Read(ref pauseGeneration) & 1) != 0;
        set
        {
            int current;
            do
            {
                current = Volatile.Read(ref pauseGeneration);
                if (((current & 1) != 0) == value)
                    return;
            }
            while (Interlocked.CompareExchange(ref pauseGeneration, unchecked(current + 1), current) != current);
        }
    }

    public bool Enqueue(ClipboardChange change)
    {
        int generation = Volatile.Read(ref pauseGeneration);
        return (generation & 1) == 0 && !change.IsSelfWrite && echoes?.IsSelfWrite(change.Sequence) != true &&
            changes.Writer.TryWrite((change, generation));
    }

    private async Task ProcessAsync()
    {
        var token = shutdown.Token;
        await foreach (var (change, generation) in changes.Reader.ReadAllAsync())
        {
            if (token.IsCancellationRequested || Volatile.Read(ref pauseGeneration) != generation ||
                change.Sequence == lastSequence || echoes?.IsSelfWrite(change.Sequence) == true)
                continue;

            // Remember the OS sequence even if policy ignores this copy. Independent user recopies
            // have new sequences and still follow the store's normal deduplication rules.
            lastSequence = change.Sequence;
            try
            {
                var snapshot = await clipboard.ReadAsync(change, token).ConfigureAwait(false);
                if (snapshot is null || snapshot.Sequence != change.Sequence)
                    continue;
                var configuration = await settings.LoadAsync(token).ConfigureAwait(false);
                if (configuration.Enabled("app.sequential_mode") && echoes?.ConsumeEcho(snapshot, change) == true)
                    continue;
                var entry = BuildEntry(snapshot, change, configuration);
                if (entry is null || Volatile.Read(ref pauseGeneration) != generation)
                    continue;

                IClipboardPipelineHistory store = configuration.Enabled("app.persistent") ? history : SessionHistory;
                var result = await store.SaveCaptureAsync(entry, configuration.Enabled("app.deduplicate"),
                    configuration.Enabled("app.persistent_limit_enabled") || store == SessionHistory, token).ConfigureAwait(false);
                sound?.Play(UiSoundKind.Copy, configuration);
                Publish(new(CaptureChangeKind.Saved, change.Sequence, result.Id));
                if (result.Removed != 0)
                    Publish(new(CaptureChangeKind.CountRetention, change.Sequence, Removed: result.Removed));
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (Exception error) { Publish(new(CaptureChangeKind.Failed, change.Sequence, Error: error)); }
        }
    }

    private ClipboardEntry? BuildEntry(ClipboardSnapshot snapshot, ClipboardChange change, AppSettings configuration)
    {
        var type = ContentPolicy.Classify(snapshot, configuration.Enabled("app.capture_files"),
            configuration.Enabled("app.capture_rich_text"));
        if (type is null)
            return null;

        string content = snapshot.Text;
        string? html = null;
        bool external = false;
        switch (type)
        {
            case ClipboardContentType.File:
            case ClipboardContentType.Video:
                content = string.Join('\n', snapshot.Files!);
                external = true;
                break;
            case ClipboardContentType.Image:
                bool singleImageFile = !ContentPolicy.UsesSnowShotRaster(snapshot) && snapshot.Files is { Count: 1 } files &&
                    ContentPolicy.Classify(new(snapshot.Sequence, Files: files), false, false) == ClipboardContentType.Image;
                content = singleImageFile ? snapshot.Files![0] : snapshot.Image.IsEmpty
                    ? (snapshot.Text.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) ? snapshot.Text : "")
                    : ClipboardImages.ToDataUrl(snapshot.Image.Span) ?? "";
                if (!singleImageFile && snapshot.Html is { } imageHtml)
                {
                    // Prefer captured pixels to HTML paths, which may be temporary or inaccessible.
                    // An embedded animated GIF can retain frames absent from the native bitmap.
                    if (snapshot.Image.IsEmpty)
                        content = EmbeddedImage(imageHtml) ?? content;
                    else if (ClipboardImages.Extension(snapshot.Image.Span) != "gif" &&
                        EmbeddedImage(imageHtml, animatedOnly: true) is { } animated)
                        content = animated;
                }
                if (content.Length == 0)
                    return null;
                external = singleImageFile || !content.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
                break;
            case ClipboardContentType.RichText:
                html = snapshot.Html ?? $"<html><body><pre>{WebUtility.HtmlEncode(content)}</pre></body></html>";
                if (content.Length == 0)
                    content = ContentPolicy.HtmlText(html);
                if (!snapshot.Image.IsEmpty && !html.Contains(RichClipboardFormats.ImageMarker, StringComparison.Ordinal) &&
                    ClipboardImages.ToDataUrl(snapshot.Image.Span) is { } fallback)
                    html += $"\n{RichClipboardFormats.ImageMarker}{fallback}-->";
                if (snapshot.Formats is { Count: > 0 } formats)
                {
                    var (body, existing) = RichClipboardFormats.Unpack(html);
                    // An existing Tier payload is authoritative for a name it already carries.
                    html = RichClipboardFormats.Pack(body, existing.Concat(formats).DistinctBy(format => format.Name, StringComparer.OrdinalIgnoreCase));
                }
                break;
        }

        long now = clock.UnixTimeMilliseconds;
        return CapturePolicy.Apply(new()
        {
            ContentType = type.Value, Content = content, HtmlContent = html, IsExternal = external,
            SourceApp = change.SourceApp.Length == 0 ? snapshot.SourceApp : change.SourceApp,
            SourceAppPath = change.SourceAppPath ?? snapshot.SourceAppPath,
            Preview = ContentPolicy.Preview(type.Value, content, html), Timestamp = now, CreatedAt = now, SortAt = now
        }, configuration);
    }

    private static string? EmbeddedImage(string html, bool animatedOnly = false)
    {
        foreach (string attribute in RichClipboardFormats.ImageSources(RichClipboardFormats.SelectedHtml(html))
            .Concat(RichClipboardFormats.ImageFallbacks(html)))
        {
            if (attribute.StartsWith(animatedOnly ? "data:image/gif;" : "data:image/", StringComparison.OrdinalIgnoreCase) &&
                ClipboardImages.FromDataUrl(attribute) is { } bytes && (!animatedOnly || ClipboardImages.Extension(bytes) == "gif"))
                return attribute;
            if (animatedOnly)
                continue;
            if (Path.IsPathFullyQualified(attribute))
                return attribute;
            if (Uri.TryCreate(attribute, UriKind.Absolute, out var uri) && uri.IsFile)
                return uri.LocalPath;
        }
        return null;
    }

    private async Task SweepAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(shutdown.Token).ConfigureAwait(false))
            {
                try
                {
                    int removed = await history.ExpireImagesAsync(shutdown.Token).ConfigureAwait(false);
                    removed += await SessionHistory.ExpireImagesAsync(shutdown.Token).ConfigureAwait(false);
                    if (removed != 0)
                        Publish(new(CaptureChangeKind.ImageRetention, Removed: removed));
                }
                catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { break; }
                catch (Exception error) { Publish(new(CaptureChangeKind.Failed, Error: error)); }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    private void Publish(CapturePipelineChange change)
    {
        if (Changed is not { } handlers)
            return;
        foreach (Action<CapturePipelineChange> handler in handlers.GetInvocationList())
        {
            try { handler(change); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("Capture event subscriber failed: {0}", error.GetType().Name); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (changes.Writer.TryComplete())
            shutdown.Cancel();
        await Task.WhenAll(worker, imageSweep).ConfigureAwait(false);
        shutdown.Dispose();
    }
}
