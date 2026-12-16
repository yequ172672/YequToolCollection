using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using YequToolCollection.UI;
using YequToolCollection.Features.Screenshot;
using YequToolCollection.Features.Screenshot.Capture;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Recording;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotSession(string profile, Presentation presentation)
{
    internal static readonly (string Command, string Label)[] CaptureCommands =
        [("capture-region", "ScreenshotRegion"), ("capture-fullscreen", "ScreenshotMonitor"),
         ("capture-silent-fullscreen", "ScreenshotSilentFullscreen"),
         ("capture-window", "ScreenshotWindow"), ("capture-delayed", "ScreenshotDelayed"),
         ("capture-scroll", "ScreenshotScroll")];

    private CancellationTokenSource? capture;
    private readonly ScreenshotPins pins = new(profile, presentation);
    private readonly ScreenshotSilentIndicator silentIndicator = new();
    private readonly NativeScreenRecorderService recorder = new();
    private readonly HashSet<ScreenshotEditorWindow> editors = [];
    private readonly HashSet<ScreenshotRecordingWindow> recordingWindows = [];
    private readonly ScreenshotSettingsStore editorStore = new(profile);
    private ScreenshotEditorPreferences? editorPreferences;
    private DispatcherQueueTimer? editorSaveTimer;
    private bool editorPreferencesDirty;
    private enum RecordingLifecycle { Idle, Starting, Active, Stopping }

    private Task active = Task.CompletedTask;
    private Task activeRecordingStart = Task.CompletedTask;
    private Task activeRecordingStop = Task.CompletedTask;
    private CancellationTokenSource? recordingStartCts;
    private IRecordingSession? activeRecording;
    private ScreenshotRecordingWindow? activeRecordingWindow;
    private PixelRect activeRecordingBounds;
    private double activeRecordingDpi = 96;
    private bool activeRecordingSilentIndicator;
    private RecordingLifecycle recordingState = RecordingLifecycle.Idle;

    public ScreenshotModule Module { get; } = new(profile);
    public bool IsCapturing => capture != null;
    public bool IsRecording => recordingState != RecordingLifecycle.Idle;
    public event Action? RecordingStateChanged;

    public Task CaptureAsync(CaptureMode mode, CaptureTarget? target, CancellationToken token)
    {
        if (IsCapturing) return Task.CompletedTask;
        capture = CancellationTokenSource.CreateLinkedTokenSource(token);
        active = RunAsync(Module.CreateRequest(mode, target), Module.Settings, capture);
        return active;
    }

    public async Task CancelAsync()
    {
        capture?.Cancel();
        recordingStartCts?.Cancel();
        foreach (var editor in editors.ToArray()) editor.Dismiss();
        try { await activeRecordingStart; }
        catch (Exception) { }
        await StopActiveRecordingAsync(closeRegionWindow: true);
        // The activation handler reports errors from the same task.
        try { await active; }
        catch (Exception) { }
    }

    public Task ToggleFullscreenRecordingAsync(CaptureTarget? target, CancellationToken token)
    {
        if (recordingState is RecordingLifecycle.Starting or RecordingLifecycle.Stopping)
            return Task.CompletedTask;

        if (recordingState == RecordingLifecycle.Active)
            return StopActiveRecordingAsync(closeRegionWindow: false);
        if (IsCapturing) return Task.CompletedTask;

        activeRecordingStart = StartFullscreenRecordingCoreAsync(target, token);
        return activeRecordingStart;
    }

    private async Task StartFullscreenRecordingCoreAsync(CaptureTarget? target, CancellationToken token)
    {
        var (fullscreenAppName, fullscreenMonitorBounds) = ForegroundFullscreenDetector.DetectFullscreenApp(target);
        PixelRect bounds = fullscreenMonitorBounds ?? NativeCaptureBridge.GetMonitorBounds(null);
        PixelRect aligned = RecordingRegion.AlignEven(bounds);
        uint dpi = NativeCaptureBridge.GetMonitorDpi(new(aligned.X + aligned.Width / 2, aligned.Y + aligned.Height / 2));

        var settings = Module.Settings;
        string folder = settings.ResolveSilentFullscreenSaveFolder(fullscreenAppName);
        string outputPath = Path.Combine(folder, $"Recording-{DateTime.Now:yyyyMMdd-HHmmss-fff}.mp4");

        recordingState = RecordingLifecycle.Starting;
        activeRecordingBounds = bounds;
        activeRecordingDpi = dpi;
        activeRecordingSilentIndicator = settings.RecordShowIndicator;
        var startCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        recordingStartCts = startCts;
        RecordingStateChanged?.Invoke();

        try
        {
            var options = new RecordingOptions(aligned, outputPath, settings.RecordFrameRate,
                settings.RecordCaptureCursor, settings.RecordSystemAudio, settings.RecordMicrophone,
                settings.RecordVideoCodec, settings.RecordQualityPreset, settings.RecordBitrateMbps);
            var session = await recorder.StartAsync(options, startCts.Token);
            if (startCts.IsCancellationRequested)
            {
                await session.CancelAsync();
                ClearRecordingState();
                return;
            }

            activeRecording = session;
            recordingState = RecordingLifecycle.Active;

            // Fullscreen recording never shows a control popup; only a capture-excluded top-right green dot.
            if (activeRecordingSilentIndicator)
                silentIndicator.ShowRecording(bounds, dpi);
        }
        catch (OperationCanceledException)
        {
            ClearRecordingState();
        }
        catch (Exception error)
        {
            Trace.TraceError("Failed to start fullscreen recording: {0}", error);
            ClearRecordingState();
            if (settings.RecordShowIndicator)
                silentIndicator.Show(bounds, dpi, success: false);
        }
        finally
        {
            if (ReferenceEquals(recordingStartCts, startCts))
                recordingStartCts = null;
            startCts.Dispose();
        }
    }

    private string? TryStartRegionRecording(PixelRect desktopRegion)
    {
        if (recordingState != RecordingLifecycle.Idle)
            return presentation.Text("ScreenshotRecordingBusy");

        PixelRect aligned;
        try { aligned = RecordingRegion.AlignEven(desktopRegion); }
        catch (ArgumentOutOfRangeException error) { return error.Message; }

        var settings = Module.Settings;
        uint dpi = NativeCaptureBridge.GetMonitorDpi(new(aligned.X + aligned.Width / 2, aligned.Y + aligned.Height / 2));

        recordingState = RecordingLifecycle.Active;
        activeRecordingBounds = aligned;
        activeRecordingDpi = dpi;
        activeRecordingSilentIndicator = false;
        RecordingStateChanged?.Invoke();

        var win = ScreenshotRecordingWindow.StartCountdown(
            presentation, recorder, aligned, countdownSeconds: 3,
            settings.RecordSystemAudio, settings.RecordMicrophone,
            startSession: async (sysAudio, mic, ct) =>
            {
                string? appName = ForegroundFullscreenDetector.DetectFullscreenAppName(null);
                string folder = settings.ResolveSilentFullscreenSaveFolder(appName);
                string outputPath = Path.Combine(folder, $"Recording-{DateTime.Now:yyyyMMdd-HHmmss-fff}.mp4");
                var options = new RecordingOptions(aligned, outputPath, settings.RecordFrameRate,
                    settings.RecordCaptureCursor, sysAudio, mic,
                    settings.RecordVideoCodec, settings.RecordQualityPreset, settings.RecordBitrateMbps);
                var session = await recorder.StartAsync(options, ct);
                activeRecording = session;
                return session;
            },
            onCompleted: _ => ClearRecordingState(),
            onDiscarded: ClearRecordingState);

        activeRecordingWindow = win;
        win.Closed += () => recordingWindows.Remove(win);
        recordingWindows.Add(win);
        return null;
    }

    private Task StopActiveRecordingAsync(bool closeRegionWindow)
    {
        if (recordingState == RecordingLifecycle.Stopping)
            return activeRecordingStop;
        if (recordingState == RecordingLifecycle.Idle && activeRecording is null && activeRecordingWindow is null)
            return Task.CompletedTask;

        activeRecordingStop = StopActiveRecordingCoreAsync(closeRegionWindow);
        return activeRecordingStop;
    }

    private async Task StopActiveRecordingCoreAsync(bool closeRegionWindow)
    {
        if (activeRecordingWindow is { } win)
        {
            recordingState = RecordingLifecycle.Stopping;
            activeRecordingWindow = null;
            try
            {
                await win.StopFromHostAsync(closeWindow: closeRegionWindow);
            }
            finally
            {
                ClearRecordingState();
            }
            return;
        }

        recordingState = RecordingLifecycle.Stopping;
        var current = activeRecording;
        activeRecording = null;
        bool showIndicator = activeRecordingSilentIndicator;
        PixelRect bounds = activeRecordingBounds;
        double dpi = activeRecordingDpi;

        try
        {
            if (current != null)
            {
                await current.StopAsync(CancellationToken.None);
            }
            silentIndicator.HideRecording();
        }
        catch (Exception error)
        {
            Trace.TraceError("Failed to finalize recording: {0}", error);
            silentIndicator.HideRecording();
            if (showIndicator)
                silentIndicator.Show(bounds, dpi, success: false);
        }
        finally
        {
            ClearRecordingState();
        }
    }

    private void ClearRecordingState()
    {
        silentIndicator.HideRecording();
        activeRecording = null;
        activeRecordingWindow = null;
        activeRecordingSilentIndicator = false;
        if (recordingState != RecordingLifecycle.Idle)
        {
            recordingState = RecordingLifecycle.Idle;
            RecordingStateChanged?.Invoke();
        }
    }

    private async Task RunAsync(CaptureRequest request, ScreenshotSettings settings, CancellationTokenSource operation)
    {
        try
        {
            string? fullscreenAppName = request.Mode == CaptureMode.SilentFullscreen
                ? ForegroundFullscreenDetector.DetectFullscreenAppName(request.Target)
                : null;
            var options = NativeWindowSnapService.SelectorSnapOptions(settings.SnapToElements) | SelectorOptions.ConfirmOnRelease;
            if (settings.ShowMagnifier) options |= SelectorOptions.Magnifier;
            var result = await new NativeScreenCaptureService(selectorOptions: options).CaptureAsync(request, operation.Token);
            if (request.Mode == CaptureMode.Scrolling)
                result = await ScreenshotScrollWindow.CaptureAsync(result, presentation, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
            if (request.Mode == CaptureMode.SilentFullscreen)
            {
                try
                {
                    await ExportSilentFullscreenAsync(result.Image, settings, fullscreenAppName, operation.Token);
                    if (settings.SilentFullscreenShowIndicator)
                        silentIndicator.Show(result.DesktopBounds, result.Image.DpiX, success: true);
                }
                catch (Exception error) when (!operation.IsCancellationRequested)
                {
                    Trace.TraceError("Silent fullscreen screenshot failed: {0}", error);
                    if (settings.SilentFullscreenShowIndicator)
                        silentIndicator.Show(result.DesktopBounds, result.Image.DpiX, success: false);
                }
                return;
            }
            // Finish the configured capture export before the editor can publish a
            // newer, annotated clipboard image.
            string? exportError = null;
            try { await ExportAsync(result.Image, settings, operation.Token); }
            catch (Exception error) when (!operation.IsCancellationRequested) { exportError = error.Message; }
            operation.Token.ThrowIfCancellationRequested();
            var editor = OpenEditor(result, settings);
            if (exportError != null) editor.Report(exportError);
        }
        catch (OperationCanceledException) { }
        finally
        {
            capture = null;
            operation.Dispose();
        }
    }

    private ScreenshotEditorWindow OpenEditor(CaptureResult result, ScreenshotSettings settings)
    {
        editorPreferences ??= LoadEditorPreferences();
        var editor = new ScreenshotEditorWindow(result, settings, presentation, pins,
            editorPreferences, UpdateEditorPreferences, TryStartRegionRecording);
        editors.Add(editor);
        editor.Closed += (_, _) =>
        {
            editors.Remove(editor);
            SaveEditorPreferences();
        };
        editor.Activate();
        return editor;
    }

    private ScreenshotEditorPreferences LoadEditorPreferences()
    {
        try { return editorStore.LoadEditorPreferences(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not load screenshot editor preferences: {0}", error.Message);
            return new();
        }
    }

    private void UpdateEditorPreferences(Func<ScreenshotEditorPreferences, ScreenshotEditorPreferences> update)
    {
        var next = update(editorPreferences!);
        if (next == editorPreferences) return;
        editorPreferences = next;
        editorPreferencesDirty = true;
        if (editorSaveTimer is null)
        {
            editorSaveTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            editorSaveTimer.Interval = TimeSpan.FromMilliseconds(300);
            editorSaveTimer.IsRepeating = false;
            editorSaveTimer.Tick += (_, _) => SaveEditorPreferences();
        }
        editorSaveTimer.Stop();
        editorSaveTimer.Start();
    }

    private void SaveEditorPreferences()
    {
        editorSaveTimer?.Stop();
        if (!editorPreferencesDirty) return;
        try
        {
            editorStore.SaveEditorPreferences(editorPreferences!);
            editorPreferencesDirty = false;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Trace.TraceWarning("Could not save screenshot editor preferences: {0}", error.Message);
        }
    }

    public Task RestorePinsAsync(CancellationToken token) => Module.Settings.RestorePins ? pins.RestoreAsync(token) : Task.CompletedTask;

    public async Task ShutdownAsync()
    {
        await CancelAsync();
        foreach (var win in recordingWindows.ToArray())
        {
            await win.StopFromHostAsync();
            win.Dismiss();
        }
        recordingWindows.Clear();
        SaveEditorPreferences();
        silentIndicator.Dispose();
        pins.Shutdown();
    }

    internal static WriteableBitmap Preview(BgraImage image)
    {
        // Long stitched captures can exceed the compositor's texture limit. Keep the document at source resolution.
        var scale = Math.Min(1d, 4096d / Math.Max(image.Width, image.Height));
        int width = Math.Max(1, (int)(image.Width * scale)), height = Math.Max(1, (int)(image.Height * scale));
        var bitmap = new WriteableBitmap(width, height);
        using var buffer = bitmap.PixelBuffer.AsStream();
        byte[] scanline = width == image.Width ? [] : new byte[width * 4];
        for (int y = 0; y < height; y++)
        {
            int row = (int)((long)y * image.Height / height) * image.Stride;
            if (scanline.Length == 0) buffer.Write(image.Pixels, row, width * 4);
            else
            {
                for (int x = 0; x < width; x++)
                {
                    int offset = row + (int)((long)x * image.Width / width) * 4;
                    image.Pixels.AsSpan(offset, 4).CopyTo(scanline.AsSpan(x * 4));
                }
                buffer.Write(scanline);
            }
        }
        bitmap.Invalidate();
        return bitmap;
    }
}
