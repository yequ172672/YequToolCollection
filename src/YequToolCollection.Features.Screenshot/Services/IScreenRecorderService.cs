using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Services;

public interface IRecordingSession : IAsyncDisposable
{
    RecordingOptions Options { get; }
    bool IsPaused { get; }
    RecordingStats GetStats();
    void Pause();
    void Resume();
    Task<RecordingResult> StopAsync(CancellationToken cancellationToken);
    Task CancelAsync();
}

public interface IScreenRecorderService
{
    Task<IRecordingSession> StartAsync(RecordingOptions options, CancellationToken cancellationToken);
    Task<string> ExportGifAsync(string mp4Path, string gifPath, int fps = 12, int maxWidth = 960,
        CancellationToken cancellationToken = default);
}
