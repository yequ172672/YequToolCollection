using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using YequToolCollection.UI;
using YequToolCollection.Features.Screenshot;
using YequToolCollection.Features.Screenshot.Capture;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotSession(string profile, Presentation presentation)
{
    internal static readonly (string Command, string Label)[] CaptureCommands =
        [("capture-region", "ScreenshotRegion"), ("capture-fullscreen", "ScreenshotMonitor"),
         ("capture-window", "ScreenshotWindow"), ("capture-delayed", "ScreenshotDelayed"),
         ("capture-scroll", "ScreenshotScroll")];

    private CancellationTokenSource? capture;
    private readonly ScreenshotPins pins = new(profile, presentation);
    private readonly HashSet<ScreenshotEditorWindow> editors = [];
    private readonly ScreenshotSettingsStore editorStore = new(profile);
    private ScreenshotEditorPreferences? editorPreferences;
    private DispatcherQueueTimer? editorSaveTimer;
    private bool editorPreferencesDirty;
    private Task active = Task.CompletedTask;
    public ScreenshotModule Module { get; } = new(profile);
    public bool IsCapturing => capture != null;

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
        foreach (var editor in editors.ToArray()) editor.Dismiss();
        // The activation handler reports errors from the same task.
        try { await active; }
        catch (Exception) { }
    }

    private async Task RunAsync(CaptureRequest request, ScreenshotSettings settings, CancellationTokenSource operation)
    {
        try
        {
            var options = NativeWindowSnapService.SelectorSnapOptions(settings.SnapToElements) | SelectorOptions.ConfirmOnRelease;
            if (settings.ShowMagnifier) options |= SelectorOptions.Magnifier;
            var result = await new NativeScreenCaptureService(selectorOptions: options).CaptureAsync(request, operation.Token);
            if (request.Mode == CaptureMode.Scrolling)
                result = await ScreenshotScrollWindow.CaptureAsync(result, presentation, operation.Token);
            operation.Token.ThrowIfCancellationRequested();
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
            editorPreferences, UpdateEditorPreferences);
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
        SaveEditorPreferences();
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
