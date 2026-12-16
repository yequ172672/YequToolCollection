using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Features.Screenshot;

public delegate Task ScreenshotWorkflow(CaptureRequest request, ScreenshotSettings settings, CancellationToken token);

public sealed class ScreenshotModule
{
    private readonly ScreenshotSettingsStore store;

    public ScreenshotModule(string profileDirectory)
    {
        store = new(profileDirectory);
        Settings = store.Load();
    }

    public ScreenshotSettings Settings { get; private set; }

    public static CaptureMode? GetMode(string command) => command.ToLowerInvariant() switch
    {
        "open" or "capture-region" => CaptureMode.Region,
        "capture-fullscreen" => CaptureMode.CurrentMonitor,
        "capture-silent-fullscreen" => CaptureMode.SilentFullscreen,
        "capture-window" => CaptureMode.FocusedWindow,
        "capture-delayed" => CaptureMode.Delayed,
        "capture-scroll" => CaptureMode.Scrolling,
        _ => null
    };

    public CaptureRequest CreateRequest(CaptureMode mode, CaptureTarget? target) =>
        new(mode, target, mode == CaptureMode.Delayed ? TimeSpan.FromSeconds(Settings.DelaySeconds) : TimeSpan.Zero);

    public async Task UpdateSettingsAsync(ScreenshotSettings settings, CancellationToken token)
    {
        await store.SaveAsync(settings, token);
        Settings = settings;
    }
}
