using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Windows.System;
using Windows.UI;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;
using YequToolCollection.UI;
using DispatcherQueue = Microsoft.UI.Dispatching.DispatcherQueue;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;
using Path = System.IO.Path;

namespace YequToolCollection.UIHost;

internal sealed class ScreenshotRecordingWindow
{
    private const uint WdaExcludeFromCapture = 0x00000011;

    private readonly Presentation text;
    private readonly IScreenRecorderService recorder;
    private readonly PixelRect region;
    private readonly bool allowGifExport;
    private readonly ScreenshotRecordingOverlay? overlay;
    private readonly Func<bool, bool, CancellationToken, Task<IRecordingSession>>? startSession;
    private readonly Action<RecordingResult>? onCompleted;
    private readonly Action? onDiscarded;

    private readonly Window window;
    private readonly StackPanel layout = new() { Spacing = 8, Margin = new Thickness(12, 10, 12, 10) };
    private readonly StackPanel controlsRow = new() { Orientation = Orientation.Horizontal, Spacing = 8 };
    private readonly Ellipse statusDot = new() { Width = 10, Height = 10, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock headline = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock detail = new() { TextWrapping = TextWrapping.Wrap, Opacity = 0.85 };

    private readonly ToggleButton sysAudioBtn = new();
    private readonly ToggleButton micBtn = new();
    private readonly Button startNowBtn = new();
    private readonly Button pauseBtn = new();
    private readonly Button stopBtn = new();
    private readonly Button discardBtn = new();
    private readonly Button exportGifBtn = new();
    private readonly Button openFolderBtn = new();
    private readonly Button closeBtn = new();

    public event Action? Closed;
    private readonly CancellationTokenSource lifetime = new();
    private DispatcherQueueTimer? tickTimer;
    private IRecordingSession? session;
    private RecordingResult? finalResult;
    private string? explorerTargetPath;
    private long countdownStartedAt;
    private int countdownSeconds;
    private bool inCountdown;
    private bool transitioning;
    private bool finishedOrDiscarded;
    private bool hostNotified;
    private bool closed;
    private bool lifetimeDisposed;
    private Task? pendingStart;
    private Task<RecordingResult?>? pendingStop;
    private Task? pendingDiscard;
    private Task? pendingExportGif;

    private ScreenshotRecordingWindow(
        Presentation text,
        IScreenRecorderService recorder,
        PixelRect region,
        bool allowGifExport,
        bool showOverlay,
        bool initialSysAudio,
        bool initialMic,
        Func<bool, bool, CancellationToken, Task<IRecordingSession>>? startSession,
        Action<RecordingResult>? onCompleted,
        Action? onDiscarded)
    {
        this.text = text;
        this.recorder = recorder;
        this.region = region;
        this.allowGifExport = allowGifExport;
        this.startSession = startSession;
        this.onCompleted = onCompleted;
        this.onDiscarded = onDiscarded;
        overlay = showOverlay ? new ScreenshotRecordingOverlay() : null;

        window = new Window { Title = T("Recording") };
        var presenter = OverlappedPresenter.Create();
        presenter.IsAlwaysOnTop = true;
        presenter.IsResizable = false;
        presenter.IsMinimizable = false;
        presenter.IsMaximizable = false;
        window.AppWindow.SetPresenter(presenter);

        ConfigureControls(initialSysAudio, initialMic);
        layout.Children.Add(controlsRow);
        layout.Children.Add(detail);
        layout.PreviewKeyDown += OnKeyDown;
        text.ApplyTo(layout);
        window.Content = layout;

        nint hwnd = WinRT.Interop.WindowNative.GetWindowHandle(window);
        if (hwnd != 0) SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);

        window.Closed += OnWindowClosed;
    }

    public static ScreenshotRecordingWindow StartCountdown(
        Presentation text,
        IScreenRecorderService recorder,
        PixelRect region,
        int countdownSeconds,
        bool initialSysAudio,
        bool initialMic,
        Func<bool, bool, CancellationToken, Task<IRecordingSession>> startSession,
        Action<RecordingResult>? onCompleted = null,
        Action? onDiscarded = null)
    {
        var controller = new ScreenshotRecordingWindow(
            text, recorder, region, allowGifExport: true, showOverlay: true,
            initialSysAudio, initialMic, startSession, onCompleted, onDiscarded);
        controller.BeginCountdown(countdownSeconds);
        return controller;
    }

    private void NotifyHostEnded(RecordingResult? result)
    {
        if (hostNotified) return;
        hostNotified = true;
        if (result != null) onCompleted?.Invoke(result);
        else onDiscarded?.Invoke();
    }

    private string T(string key) => text.Text("Screenshot" + key);

    private void ConfigureControls(bool initialSysAudio, bool initialMic)
    {
        sysAudioBtn.Content = new FontIcon { Glyph = "\uE767", FontSize = 14 };
        sysAudioBtn.IsChecked = initialSysAudio;
        ToolTipService.SetToolTip(sysAudioBtn, T("RecordSystemAudio"));

        micBtn.Content = new FontIcon { Glyph = "\uE720", FontSize = 14 };
        micBtn.IsChecked = initialMic;
        ToolTipService.SetToolTip(micBtn, T("RecordMicrophone"));

        startNowBtn.Content = T("RecordStartNow");
        startNowBtn.Click += async (_, _) => await BeginRecordingFromCountdownAsync();

        pauseBtn.Content = T("RecordPause");
        pauseBtn.Click += (_, _) => TogglePause();

        stopBtn.Content = T("RecordStop");
        if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var accentStyle) && accentStyle is Style s)
            stopBtn.Style = s;
        stopBtn.Click += async (_, _) => await StopRecordingAsync(closeWindow: !allowGifExport);

        discardBtn.Content = T("RecordDiscard");
        discardBtn.Click += async (_, _) => await DiscardAsync();

        exportGifBtn.Content = T("ExportGif");
        exportGifBtn.Click += async (_, _) => await ExportGifAsync();

        openFolderBtn.Content = T("OpenFolder");
        openFolderBtn.Click += (_, _) => OpenExplorerToTarget();

        closeBtn.Content = T("Close");
        closeBtn.Click += (_, _) => CloseWindow();
    }

    private void BeginCountdown(int seconds)
    {
        inCountdown = true;
        countdownSeconds = Math.Max(1, seconds);
        countdownStartedAt = Stopwatch.GetTimestamp();

        PositionWindow(widthDip: 470, heightDip: 122, topCenterFallback: false);
        overlay?.Show(region, RecordingOverlayState.Countdown);
        ShowCountdownUi(countdownSeconds);
        window.Activate();
        discardBtn.Focus(FocusState.Programmatic);

        EnsureTimer();
        tickTimer!.Interval = TimeSpan.FromMilliseconds(100);
        tickTimer.Start();
    }

    private void EnsureTimer()
    {
        if (tickTimer != null) return;
        tickTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        tickTimer.IsRepeating = true;
        tickTimer.Tick += OnTick;
    }

    private async void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (closed)
        {
            sender.Stop();
            return;
        }

        if (inCountdown)
        {
            double elapsedSec = Stopwatch.GetElapsedTime(countdownStartedAt).TotalSeconds;
            int remaining = Math.Max(0, countdownSeconds - (int)Math.Floor(elapsedSec));
            if (remaining <= 0)
            {
                await BeginRecordingFromCountdownAsync();
                return;
            }
            headline.Text = string.Format(T("RecordCountdown"), remaining);
            return;
        }

        if (session != null && !transitioning)
        {
            var stats = session.GetStats();
            string timeText = stats.Elapsed.ToString(@"mm\:ss");
            headline.Text = timeText;
            if (stats.IsPaused)
            {
                statusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
            }
            else
            {
                byte alpha = ((int)(stats.Elapsed.TotalMilliseconds / 450) & 1) == 0 ? (byte)255 : (byte)110;
                statusDot.Fill = new SolidColorBrush(Color.FromArgb(alpha, 239, 68, 68));
            }
        }
    }

    private Task BeginRecordingFromCountdownAsync()
    {
        if (!inCountdown || transitioning || closed || startSession is null) return Task.CompletedTask;
        pendingStart = BeginRecordingFromCountdownCoreAsync();
        return pendingStart;
    }

    private async Task BeginRecordingFromCountdownCoreAsync()
    {
        transitioning = true;
        inCountdown = false;
        tickTimer?.Stop();

        startNowBtn.IsEnabled = sysAudioBtn.IsEnabled = micBtn.IsEnabled = discardBtn.IsEnabled = false;

        try
        {
            overlay?.Show(region, RecordingOverlayState.Recording);
            session = await startSession!(sysAudioBtn.IsChecked == true, micBtn.IsChecked == true, lifetime.Token);
            if (closed || lifetime.IsCancellationRequested)
            {
                await session.CancelAsync();
                session = null;
                finishedOrDiscarded = true;
                NotifyHostEnded(null);
                return;
            }

            ShowRecordingUi();
            EnsureTimer();
            tickTimer!.Interval = TimeSpan.FromMilliseconds(250);
            tickTimer.Start();
        }
        catch (OperationCanceledException)
        {
            finishedOrDiscarded = true;
            overlay?.Dispose();
            NotifyHostEnded(null);
            CloseWindow();
        }
        catch (Exception error)
        {
            finishedOrDiscarded = true;
            overlay?.Hide();
            detail.Text = error.Message;
            NotifyHostEnded(null);
            if (!closed) ShowErrorUi();
        }
        finally
        {
            transitioning = false;
        }
    }

    private void TogglePause()
    {
        if (session is null || transitioning || closed) return;
        if (session.IsPaused)
        {
            session.Resume();
            pauseBtn.Content = T("RecordPause");
            overlay?.Show(region, RecordingOverlayState.Recording);
        }
        else
        {
            session.Pause();
            pauseBtn.Content = T("RecordResume");
            overlay?.Show(region, RecordingOverlayState.Paused);
        }
    }

    public async Task<RecordingResult?> StopFromHostAsync(bool closeWindow = true)
    {
        if (pendingStart is { IsCompleted: false } starting)
        {
            if (!lifetimeDisposed) lifetime.Cancel();
            try { await starting; }
            catch (Exception) { }
        }

        if (pendingStop is { } stopping)
        {
            var result = await stopping;
            if (closeWindow)
            {
                await CancelExportIfRunningAsync();
                CloseWindow();
            }
            return result;
        }

        if (pendingDiscard is { } discarding)
        {
            await discarding;
            if (closeWindow) CloseWindow();
            return null;
        }

        if (finishedOrDiscarded || closed)
        {
            if (closeWindow)
            {
                await CancelExportIfRunningAsync();
                CloseWindow();
            }
            return finalResult;
        }

        if (inCountdown)
        {
            await DiscardAsync();
            return null;
        }

        return await StopRecordingAsync(closeWindow: closeWindow);
    }

    private async Task CancelExportIfRunningAsync()
    {
        if (pendingExportGif is { IsCompleted: false } exporting)
        {
            if (!lifetimeDisposed) lifetime.Cancel();
            try { await exporting; }
            catch (Exception) { }
        }
    }

    private Task<RecordingResult?> StopRecordingAsync(bool closeWindow)
    {
        if (pendingStop is { } existingStop) return existingStop;
        if (pendingDiscard is { } existingDiscard) return AwaitDiscardThenNullAsync(existingDiscard);
        if (transitioning || finishedOrDiscarded) return Task.FromResult(finalResult);
        pendingStop = StopRecordingCoreAsync(closeWindow);
        return pendingStop;
    }

    private static async Task<RecordingResult?> AwaitDiscardThenNullAsync(Task discardTask)
    {
        await discardTask;
        return null;
    }

    private async Task<RecordingResult?> StopRecordingCoreAsync(bool closeWindow)
    {
        transitioning = true;
        finishedOrDiscarded = true;
        tickTimer?.Stop();

        overlay?.Dispose();

        try
        {
            if (session is null)
            {
                NotifyHostEnded(null);
                if (closeWindow) CloseWindow();
                return null;
            }

            stopBtn.IsEnabled = pauseBtn.IsEnabled = discardBtn.IsEnabled = false;
            var current = session;
            session = null;
            finalResult = await current.StopAsync(CancellationToken.None);
            explorerTargetPath = finalResult.OutputPath;
            NotifyHostEnded(finalResult);

            if (closeWindow || closed)
            {
                CloseWindow();
            }
            else
            {
                ShowCompletedUi(finalResult);
            }
            return finalResult;
        }
        catch (Exception error)
        {
            detail.Text = error.Message;
            NotifyHostEnded(null);
            if (!closed) ShowErrorUi();
            return null;
        }
        finally
        {
            transitioning = false;
        }
    }

    private Task DiscardAsync()
    {
        if (pendingDiscard is { } existingDiscard) return existingDiscard;
        if (pendingStop is { } existingStop) return existingStop;
        if (transitioning || finishedOrDiscarded) return Task.CompletedTask;
        pendingDiscard = DiscardCoreAsync();
        return pendingDiscard;
    }

    private async Task DiscardCoreAsync()
    {
        transitioning = true;
        finishedOrDiscarded = true;
        inCountdown = false;
        tickTimer?.Stop();

        overlay?.Dispose();
        try
        {
            if (session != null)
            {
                var current = session;
                session = null;
                await current.CancelAsync();
            }
            NotifyHostEnded(null);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Could not discard recording cleanly: {0}", error.Message);
            NotifyHostEnded(null);
        }
        finally
        {
            transitioning = false;
            CloseWindow();
        }
    }

    private Task ExportGifAsync()
    {
        if (finalResult is null || closed || pendingExportGif is { IsCompleted: false })
            return Task.CompletedTask;
        pendingExportGif = ExportGifCoreAsync();
        return pendingExportGif;
    }

    private async Task ExportGifCoreAsync()
    {
        if (finalResult is null || closed) return;
        exportGifBtn.IsEnabled = false;
        openFolderBtn.IsEnabled = false;
        closeBtn.IsEnabled = false;
        detail.Text = T("ExportingGif");

        try
        {
            string mp4 = finalResult.OutputPath;
            string gifPath = Path.ChangeExtension(mp4, ".gif");
            string exported = await recorder.ExportGifAsync(mp4, gifPath, fps: 12, maxWidth: 960, lifetime.Token);
            explorerTargetPath = exported;
            if (!closed) detail.Text = string.Format(T("GifExported"), Path.GetFileName(exported));
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            if (!closed)
            {
                detail.Text = error.Message;
                exportGifBtn.IsEnabled = true;
            }
        }
        finally
        {
            if (!closed)
            {
                openFolderBtn.IsEnabled = true;
                closeBtn.IsEnabled = true;
            }
        }
    }

    private void OpenExplorerToTarget()
    {
        if (string.IsNullOrWhiteSpace(explorerTargetPath)) return;
        try
        {
            if (File.Exists(explorerTargetPath))
            {
                using var _ = Process.Start(new ProcessStartInfo("explorer.exe")
                {
                    Arguments = $"/select,\"{explorerTargetPath}\"",
                    UseShellExecute = true
                });
            }
            else if (Path.GetDirectoryName(explorerTargetPath) is { } dir && Directory.Exists(dir))
            {
                using var _ = Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
            }
        }
        catch (Exception error)
        {
            detail.Text = error.Message;
        }
    }

    private void ShowCountdownUi(int seconds)
    {
        controlsRow.Children.Clear();
        statusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 245, 158, 11));
        headline.Text = string.Format(T("RecordCountdown"), seconds);
        controlsRow.Children.Add(statusDot);
        controlsRow.Children.Add(headline);
        controlsRow.Children.Add(sysAudioBtn);
        controlsRow.Children.Add(micBtn);
        controlsRow.Children.Add(startNowBtn);
        controlsRow.Children.Add(discardBtn);
        detail.Text = $"{region.Width} × {region.Height}";
    }

    private void ShowRecordingUi()
    {
        controlsRow.Children.Clear();
        statusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 239, 68, 68));
        headline.Text = "00:00";
        pauseBtn.Content = T("RecordPause");
        pauseBtn.IsEnabled = stopBtn.IsEnabled = discardBtn.IsEnabled = true;
        controlsRow.Children.Add(statusDot);
        controlsRow.Children.Add(headline);
        controlsRow.Children.Add(pauseBtn);
        controlsRow.Children.Add(stopBtn);
        controlsRow.Children.Add(discardBtn);
        detail.Text = $"{region.Width} × {region.Height}";
    }

    private void ShowCompletedUi(RecordingResult result)
    {
        window.AppWindow.Resize(WindowChrome.ToPhysicalSize(window, 480, 128));
        controlsRow.Children.Clear();
        statusDot.Fill = new SolidColorBrush(Color.FromArgb(255, 34, 211, 102));
        headline.Text = T("RecordSaved");
        exportGifBtn.IsEnabled = openFolderBtn.IsEnabled = closeBtn.IsEnabled = true;
        controlsRow.Children.Add(statusDot);
        controlsRow.Children.Add(headline);
        if (allowGifExport) controlsRow.Children.Add(exportGifBtn);
        controlsRow.Children.Add(openFolderBtn);
        controlsRow.Children.Add(closeBtn);
        detail.Text = $"{result.Duration:mm\\:ss}  •  {Path.GetFileName(result.OutputPath)}";
    }

    private void ShowErrorUi()
    {
        controlsRow.Children.Clear();
        statusDot.Fill = new SolidColorBrush(Colors.IndianRed);
        headline.Text = T("Recording");
        closeBtn.IsEnabled = true;
        controlsRow.Children.Add(statusDot);
        controlsRow.Children.Add(headline);
        controlsRow.Children.Add(closeBtn);
    }

    private void PositionWindow(double widthDip, double heightDip, bool topCenterFallback)
    {
        window.AppWindow.Resize(WindowChrome.ToPhysicalSize(window, widthDip, heightDip));
        var work = DisplayArea.GetFromPoint(new(region.X + region.Width / 2, region.Y + region.Height / 2),
            DisplayAreaFallback.Nearest).WorkArea;
        var size = window.AppWindow.Size;
        int maxX = Math.Max(work.X, work.X + work.Width - size.Width);
        int maxY = Math.Max(work.Y, work.Y + work.Height - size.Height);

        int x = Math.Clamp(region.X + (region.Width - size.Width) / 2, work.X, maxX);
        int y;
        if (!topCenterFallback && region.Y - size.Height - 8 >= work.Y)
            y = region.Y - size.Height - 8;
        else if (!topCenterFallback && region.Y + region.Height + size.Height + 8 <= work.Y + work.Height)
            y = region.Y + region.Height + 8;
        else
            y = Math.Clamp(work.Y + 12, work.Y, maxY);

        window.AppWindow.Move(new(x, y));
    }

    private async void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape && inCountdown && !transitioning)
        {
            e.Handled = true;
            await DiscardAsync();
        }
    }

    private async Task<RecordingResult?> FinalizeOnCloseAsync(IRecordingSession pending)
    {
        try
        {
            finalResult = await pending.StopAsync(CancellationToken.None);
            NotifyHostEnded(finalResult);
            return finalResult;
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Error finalizing recording on window close: {0}", error.Message);
            NotifyHostEnded(null);
            return null;
        }
    }

    private async void OnWindowClosed(object sender, WindowEventArgs args)
    {
        closed = true;
        tickTimer?.Stop();
        layout.PreviewKeyDown -= OnKeyDown;
        overlay?.Dispose();
        if (!lifetimeDisposed) lifetime.Cancel();

        if (inCountdown && !finishedOrDiscarded)
        {
            finishedOrDiscarded = true;
            inCountdown = false;
            NotifyHostEnded(null);
        }
        else if (session != null && !finishedOrDiscarded && pendingStop is null && pendingDiscard is null)
        {
            finishedOrDiscarded = true;
            var pending = session;
            session = null;
            pendingStop = FinalizeOnCloseAsync(pending);
        }
        else if (!transitioning && pendingStart is null or { IsCompleted: true } && pendingStop is null && pendingDiscard is null)
        {
            NotifyHostEnded(null);
        }

        // Wait for any in-flight start, stop/finalize, discard, or native GIF export referencing
        // lifetime.Token before disposing the CancellationTokenSource (and its underlying WaitHandle).
        if (pendingStart is { } starting)
        {
            try { await starting; } catch (Exception) { }
        }
        if (pendingStop is { } stopping)
        {
            try { await stopping; } catch (Exception) { }
        }
        if (pendingDiscard is { } discarding)
        {
            try { await discarding; } catch (Exception) { }
        }
        if (pendingExportGif is { } exporting)
        {
            try { await exporting; } catch (Exception) { }
        }

        NotifyHostEnded(finalResult);
        if (!lifetimeDisposed)
        {
            lifetimeDisposed = true;
            lifetime.Dispose();
        }
        Closed?.Invoke();
    }

    public void Dismiss() => CloseWindow();

    private void CloseWindow()
    {
        if (!closed) window.Close();
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hwnd, uint affinity);
}
