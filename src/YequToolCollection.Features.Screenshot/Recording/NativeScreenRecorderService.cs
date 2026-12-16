using System.IO;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot.Recording;

public sealed class NativeScreenRecorderService : IScreenRecorderService
{
    public async Task<IRecordingSession> StartAsync(RecordingOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        var aligned = RecordingRegion.AlignEven(options.Region);
        string fullOutput = Path.GetFullPath(options.OutputPath);
        string? directory = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        var normalized = options with { Region = aligned, OutputPath = fullOutput };

        return await Task.Run<IRecordingSession>(() =>
        {
            nint handle = NativeRecorderBridge.Start(normalized);
            if (cancellationToken.IsCancellationRequested)
            {
                try { NativeRecorderBridge.Stop(handle, discardOutput: true); }
                catch { /* Best-effort cleanup on cancellation race */ }
                throw new OperationCanceledException(cancellationToken);
            }
            return new NativeRecordingSession(handle, normalized);
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> ExportGifAsync(string mp4Path, string gifPath, int fps = 12, int maxWidth = 960,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mp4Path))
            throw new ArgumentException("MP4 path is required.", nameof(mp4Path));
        if (string.IsNullOrWhiteSpace(gifPath))
            throw new ArgumentException("GIF path is required.", nameof(gifPath));
        if (fps is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(fps));
        if (maxWidth <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxWidth));

        cancellationToken.ThrowIfCancellationRequested();

        string fullMp4 = Path.GetFullPath(mp4Path);
        string fullGif = Path.GetFullPath(gifPath);
        string? directory = Path.GetDirectoryName(fullGif);
        if (!string.IsNullOrWhiteSpace(directory))
            Directory.CreateDirectory(directory);

        string tempPath = $"{fullGif}.{Guid.NewGuid():N}.tmp";

        await Task.Run(() =>
        {
            try
            {
                GifEncoder? encoder = null;
                int frameCount = 0;

                using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    try
                    {
                        NativeRecorderBridge.ExtractVideoFrames(fullMp4, (uint)fps, (uint)maxWidth, (frame, delayCs) =>
                        {
                            encoder ??= new GifEncoder(stream, frame.Width, frame.Height);
                            encoder.AddFrame(frame, delayCs);
                            frameCount++;
                        }, cancellationToken);

                        if (encoder is null || frameCount == 0)
                            throw new InvalidDataException("The recording did not contain any video frames.");

                        encoder.Finish();
                    }
                    finally
                    {
                        encoder?.Dispose();
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                File.Move(tempPath, fullGif, overwrite: true);
            }
            catch
            {
                try { File.Delete(tempPath); } catch { }
                throw;
            }
        }, cancellationToken).ConfigureAwait(false);

        return fullGif;
    }

    private sealed class NativeRecordingSession(nint handle, RecordingOptions options) : IRecordingSession
    {
        private readonly Lock handleLock = new();
        private nint sessionHandle = handle;
        private int state; // 0 = active, 1 = finished
        private volatile bool paused;

        public RecordingOptions Options => options;
        public bool IsPaused => paused;

        public RecordingStats GetStats()
        {
            lock (handleLock)
            {
                if (sessionHandle == 0)
                    return new RecordingStats(TimeSpan.Zero, 0, paused, false, false);
                return NativeRecorderBridge.GetStats(sessionHandle);
            }
        }

        public void Pause()
        {
            lock (handleLock)
            {
                if (sessionHandle == 0 || state != 0) return;
                NativeRecorderBridge.SetPaused(sessionHandle, true);
                paused = true;
            }
        }

        public void Resume()
        {
            lock (handleLock)
            {
                if (sessionHandle == 0 || state != 0) return;
                NativeRecorderBridge.SetPaused(sessionHandle, false);
                paused = false;
            }
        }

        public async Task<RecordingResult> StopAsync(CancellationToken cancellationToken)
        {
            nint current;
            lock (handleLock)
            {
                if (state != 0)
                    return new RecordingResult(options.OutputPath, options.Region, TimeSpan.Zero, 0);
                state = 1;
                current = sessionHandle;
                sessionHandle = 0;
            }

            if (current == 0)
                return new RecordingResult(options.OutputPath, options.Region, TimeSpan.Zero, 0);

            // Always finalize and free the native session once ownership is transferred.
            return await Task.Run(() =>
            {
                var stats = NativeRecorderBridge.GetStats(current);
                NativeRecorderBridge.Stop(current, discardOutput: false);
                return new RecordingResult(options.OutputPath, options.Region, stats.Elapsed, stats.VideoFrames);
            }).ConfigureAwait(false);
        }

        public async Task CancelAsync()
        {
            nint current;
            lock (handleLock)
            {
                if (state != 0) return;
                state = 1;
                current = sessionHandle;
                sessionHandle = 0;
            }

            if (current == 0) return;

            await Task.Run(() =>
            {
                NativeRecorderBridge.Stop(current, discardOutput: true);
            }).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            try { await CancelAsync().ConfigureAwait(false); }
            catch { /* Best-effort cleanup */ }
        }
    }
}
