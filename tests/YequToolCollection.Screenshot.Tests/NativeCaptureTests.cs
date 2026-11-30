using System.Runtime.InteropServices;
using Xunit;
using YequToolCollection.Features.Screenshot.Capture;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Screenshot.Tests;

public sealed class NativeCaptureTests
{
    [Fact]
    public void OffDesktopCaptureHasOpaqueBgraAndPreservesRequestedSize()
    {
        // No screenshot of the user's desktop is needed to exercise the native buffer.
        var bounds = new PixelRect(-100_000, -100_000, 3, 2);
        var image = NativeCaptureBridge.Capture(bounds, CaptureBackend.GdiPlus, default);

        Assert.Equal(3, image.Width);
        Assert.Equal(2, image.Height);
        Assert.Equal(12, image.Stride);
        Assert.Equal(24, image.Pixels.Length);
        Assert.Equal(NativeCaptureBridge.GetMonitorDpi(new(bounds.X, bounds.Y)), image.DpiX);
        Assert.Equal(image.DpiX, image.DpiY);
        for (int pixel = 0; pixel < image.Pixels.Length; pixel += 4)
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, image.Pixels[pixel..(pixel + 4)]);
    }

    [Fact]
    public void MonitorLookupUsesPhysicalDesktopCoordinates()
    {
        var desktop = NativeCaptureBridge.GetDesktopBounds();
        var primary = NativeCaptureBridge.GetMonitorBounds(new(0, 0));
        Assert.InRange(0, primary.X, primary.X + primary.Width - 1);
        Assert.InRange(0, primary.Y, primary.Y + primary.Height - 1);
        foreach (var monitor in new[] { primary, NativeCaptureBridge.GetMonitorBounds() })
        {
            Assert.Equal(monitor, NativeCaptureBridge.GetMonitorBounds(new(
                monitor.X + monitor.Width / 2, monitor.Y + monitor.Height / 2)));
            Assert.InRange(monitor.X, desktop.X, desktop.X + desktop.Width - monitor.Width);
            Assert.InRange(monitor.Y, desktop.Y, desktop.Y + desktop.Height - monitor.Height);
        }
    }

    [Fact]
    public async Task DelayedCapturePreservesSignedRegionAndHonorsCancellation()
    {
        IScreenCaptureService capture = new NativeScreenCaptureService(CaptureBackend.GdiPlus);
        var bounds = new PixelRect(-100_000, -100_000, 2, 3);
        var request = new CaptureRequest(CaptureMode.Delayed, null, TimeSpan.FromMilliseconds(30), Region: bounds);
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var result = await capture.CaptureAsync(request, default);
        Assert.Equal(bounds, result.DesktopBounds);
        Assert.Equal(CaptureMode.Delayed, result.Mode);
        Assert.True(elapsed.Elapsed >= TimeSpan.FromMilliseconds(20));

        using var cancel = new CancellationTokenSource();
        var pending = capture.CaptureAsync(request with { Delay = TimeSpan.FromMinutes(1) }, cancel.Token);
        cancel.Cancel();
        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(cancel.Token, canceled.CancellationToken);
    }

    [Fact]
    public async Task FocusedCaptureRequiresAFrozenHandleAndRejectsAStaleHandle()
    {
        IScreenCaptureService capture = new NativeScreenCaptureService();
        var request = new CaptureRequest(CaptureMode.FocusedWindow, null, TimeSpan.Zero);
        await Assert.ThrowsAsync<ArgumentException>(() => capture.CaptureAsync(request, default));
        var error = await Assert.ThrowsAsync<COMException>(() => capture.CaptureAsync(
            request with { Target = new CaptureTarget(0, (uint)Environment.ProcessId) }, default));
        Assert.Equal(unchecked((int)0x80070578), error.HResult); // ERROR_INVALID_WINDOW_HANDLE
    }

    [Fact]
    public void SnapEnumerationCanExcludeTheTopWindowAndReturnNoHit()
    {
        IWindowSnapService snap = new NativeWindowSnapService();
        Assert.Null(snap.HitTest(new(-100_000, -100_000), true, 0));
        using var testWindow = new TestWindow();

        var top = Assert.IsType<SnapTarget>(snap.HitTest(testWindow.ChildPoint, false, 0));
        Assert.Equal(testWindow.Handle, top.Window);
        Assert.Equal(testWindow.Bounds, top.DesktopBounds);
        Assert.False(top.IsUiElement);

        var child = Assert.IsType<SnapTarget>(snap.HitTest(testWindow.ChildPoint, true, 0));
        Assert.Equal(testWindow.Handle, child.Window);
        Assert.Equal(testWindow.ChildBounds, child.DesktopBounds);
        Assert.True(child.IsUiElement);
        Assert.NotEqual(testWindow.Handle, snap.HitTest(testWindow.ChildPoint, true, testWindow.Handle)?.Window);
    }

    [Fact]
    public Task WindowCaptureUsesTopDownBgraAndRevalidatesProcessId() =>
        WithPrintingWindow(window =>
        {
            var target = new CaptureTarget(window.Handle, (uint)Environment.ProcessId);

            var error = Assert.Throws<COMException>(() => NativeCaptureBridge.CaptureWindow(target with { ProcessId = 0 }, default));
            Assert.Equal(unchecked((int)0x80070578), error.HResult);
            var (image, bounds) = NativeCaptureBridge.CaptureWindow(target, default);
            Assert.Equal(window.Bounds, bounds);
            AssertPixel(image, 2, 2, TestWindow.Top);
            AssertPixel(image, 2, bounds.Height - 3, TestWindow.Bottom);
            return Task.CompletedTask;
        });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnresponsiveCoveredWindowCanCancelOrTimeOutWithoutPublishingPixels(bool cancelPrint)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWindow = new ManualResetEventSlim();
        await WithPrintingWindow(async window =>
        {
            await WithPrintingWindow(async coveringWindow =>
            {
                Assert.Equal(window.Bounds, coveringWindow.Bounds);
                Assert.Equal(coveringWindow.Handle, NativeCaptureBridge.HitTest(window.ChildPoint, false, 0)?.Window);
                using var cancel = new CancellationTokenSource();
                var target = new CaptureTarget(window.Handle, (uint)Environment.ProcessId);
                var capture = Task.Run(() => NativeCaptureBridge.CaptureWindow(target, cancel.Token));
                try
                {
                    await (await Task.WhenAny(entered.Task, capture).WaitAsync(TimeSpan.FromSeconds(4)));
                    Assert.True(entered.Task.IsCompleted, "The fixture must become unresponsive before capture returns.");
                    if (cancelPrint)
                    {
                        cancel.Cancel();
                        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                            () => capture.WaitAsync(TimeSpan.FromSeconds(1)));
                        Assert.Equal(cancel.Token, error.CancellationToken);
                        var busy = Assert.Throws<COMException>(() => NativeCaptureBridge.CaptureWindow(target, default));
                        Assert.Equal(unchecked((int)0x800700AA), busy.HResult); // ERROR_BUSY
                    }
                    else
                    {
                        var error = await Assert.ThrowsAsync<COMException>(
                            () => capture.WaitAsync(TimeSpan.FromSeconds(4)));
                        Assert.Equal(unchecked((int)0x800705B4), error.HResult); // ERROR_TIMEOUT
                    }
                    Assert.False(releaseWindow.IsSet);
                }
                finally
                {
                    releaseWindow.Set();
                }
            });
        }, () =>
        {
            entered.TrySetResult();
            releaseWindow.Wait(TimeSpan.FromSeconds(10));
        });
    }

    [InteractiveDesktopFact]
    public void LiveDesktopCaptureUsesTopDownBgra()
    {
        using var window = new TestWindow();
        var bounds = window.Bounds;
        var strip = new PixelRect(bounds.X + 2, bounds.Y, 1, bounds.Height);
        var desktop = NativeCaptureBridge.Capture(strip, CaptureBackend.GdiPlus, default);
        AssertPixel(desktop, 0, 2, TestWindow.Top);
        AssertPixel(desktop, 0, bounds.Height - 3, TestWindow.Bottom);
    }

    [InteractiveDesktopFact]
    public void VirtualDesktopPlacesEachMonitorAtItsSignedOffset()
    {
        var desktop = NativeCaptureBridge.GetDesktopBounds();
        var area = new PixelRect(desktop.X - 2, desktop.Y - 2, desktop.Width + 4, desktop.Height + 4);
        var windows = new List<TestWindow>();
        try
        {
            foreach (var display in TestWindow.EnumerateDisplays())
                windows.Add(new TestWindow(display));
            Assert.NotEmpty(windows);

            var image = NativeCaptureBridge.Capture(area, CaptureBackend.GdiPlus, default);
            AssertPixel(image, 0, 0, new(0, 0, 0));
            AssertPixel(image, area.Width - 1, area.Height - 1, new(0, 0, 0));
            foreach (var window in windows)
            {
                int x = window.Bounds.X - area.X + 2, y = window.Bounds.Y - area.Y;
                AssertPixel(image, x, y + 2, TestWindow.Top);
                AssertPixel(image, x, y + window.Bounds.Height - 3, TestWindow.Bottom);
                Assert.Equal(window.Dpi, NativeCaptureBridge.GetMonitorDpi(new(window.Bounds.X, window.Bounds.Y)));
            }
        }
        finally
        {
            for (int index = windows.Count - 1; index >= 0; index--) windows[index].Dispose();
        }
    }

    [Fact]
    public void FrozenFrameMustMatchItsBounds()
    {
        var frame = new BgraImage(new byte[8], 2, 1, 8);
        Assert.Throws<ArgumentException>(() =>
            NativeCaptureBridge.Select(SelectorOptions.Magnifier, new(-15, 0, 1, 1), frame, default));
    }

    [InteractiveDesktopTheory]
    [InlineData(CaptureBackend.Dxgi)]
    [InlineData(CaptureBackend.Wgc)]
    [InlineData(CaptureBackend.Auto)]
    public void GpuBackendsCaptureTheSamePhysicalRegion(CaptureBackend backend)
    {
        using var window = new TestWindow();
        var area = new PixelRect(window.Bounds.X + 2, window.Bounds.Y + 2, 1, window.Bounds.Height - 4);
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var frame = NativeCaptureBridge.Capture(area, backend, cancel.Token);
        AssertPixel(frame, 0, 0, TestWindow.Top);
        AssertPixel(frame, 0, area.Height - 1, TestWindow.Bottom);
    }

    [InteractiveDesktopFact]
    public async Task SelectorHandlesDragResizeTabColorEscapeAndNativeCancellation()
    {
        var desktop = NativeCaptureBridge.GetDesktopBounds();
        var monitor = NativeCaptureBridge.GetMonitorBounds();
        var sampleBounds = new PixelRect(monitor.X + 15, monitor.Y + 15, 256, 192);
        var pixels = new byte[sampleBounds.Width * sampleBounds.Height * 4];
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            pixels[offset] = 0x23;
            pixels[offset + 1] = 0x45;
            pixels[offset + 2] = 0x67;
            pixels[offset + 3] = 0xFF;
        }
        var frame = new BgraImage(pixels, sampleBounds.Width, sampleBounds.Height, sampleBounds.Width * 4);
        Assert.True(sampleBounds.X >= desktop.X && sampleBounds.Y >= desktop.Y);

        var result = await DriveSelector(SelectorOptions.WindowSnap | SelectorOptions.ElementSnap | SelectorOptions.Magnifier,
            sampleBounds, frame, (hwnd, _) =>
            {
                Send(hwnd, 0x0100, 0x09); // Tab on initial element mode disables snap.
                SendMouse(hwnd, 0x0201, 30, 20);
                SendMouse(hwnd, 0x0200, 84, 64);
                SendMouse(hwnd, 0x0202, 84, 64);
                SendMouse(hwnd, 0x0201, 85, 65); // Bottom-right resize handle.
                SendMouse(hwnd, 0x0200, 104, 92);
                SendMouse(hwnd, 0x0202, 104, 92);
                SendMouse(hwnd, 0x0203, 70, 50); // Double-click confirms.
            });
        Assert.Equal(new SelectedRegion(new(sampleBounds.X + 30, sampleBounds.Y + 20, 74, 72)), result);

        var color = await DriveSelector(SelectorOptions.ColorPicker, sampleBounds, frame,
            (hwnd, _) => SendMouse(hwnd, 0x0202, 10, 11));
        Assert.Equal(new PickedColor(new(sampleBounds.X + 10, sampleBounds.Y + 11), new(0x23, 0x45, 0x67)), color);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DriveSelector(0, sampleBounds, frame,
            (hwnd, _) => Send(hwnd, 0x0100, 0x1B)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => DriveSelector(
            token => Task.Factory.StartNew(() => NativeCaptureBridge.Select(0, token),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default),
            (_, source) => source.Cancel()));
    }

    [InteractiveDesktopFact]
    public async Task SelectorPresentsFrozenPixelsAndDarkMaskOnTheDesktop()
    {
        var monitor = NativeCaptureBridge.GetMonitorBounds(new(0, 0));
        var bounds = new PixelRect(monitor.X + 20, monitor.Y + 20, 640, 480);
        var image = new BgraImage(Enumerable.Repeat((byte)255, bounds.Width * bounds.Height * 4).ToArray(),
            bounds.Width, bounds.Height, bounds.Width * 4);
        await DriveSelector(SelectorOptions.Magnifier, bounds, image, (hwnd, _) =>
        {
            // Use synchronous input and WM_PAINT before sampling the composed desktop.
            SendMessageW(hwnd, 0x0201, 1, (30 << 16) | 30);
            SendMessageW(hwnd, 0x0200, 1, (90 << 16) | 90);
            SendMessageW(hwnd, 0x0202, 0, (90 << 16) | 90);
            UpdateWindow(hwnd);
            DwmFlush();
            var pixels = NativeCaptureBridge.Capture(bounds, CaptureBackend.GdiPlus, default);
            AssertPixel(pixels, 50, 50, new(255, 255, 255));
            var masked = pixels.Pixels[10 * pixels.Stride + 40];
            Assert.InRange(masked, (byte)110, (byte)120);
            int cell = Math.Max(5, (int)Math.Round(8 * NativeCaptureBridge.GetMonitorDpi(new(bounds.X, bounds.Y)) / 96.0));
            int left = 90 + 4 * cell;
            int top = 90 + 4 * cell;
            AssertPixel(pixels, left + cell, top + cell, new(255, 255, 255));
            // Each text row must contain bright glyphs against the opaque loupe background.
            int textTop = top + 11 * cell + 3;
            int lineHeight = (int)Math.Round(18 * cell / 8.0);
            foreach (int row in new[] { textTop, textTop + lineHeight })
                Assert.Contains(Enumerable.Range(row, lineHeight), y =>
                    Enumerable.Range(left, 15 * cell).Any(x => pixels.Pixels[y * pixels.Stride + x * 4] > 180));
            Send(hwnd, 0x0100, 0x0D);
        });
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern nint SendMessageW(nint hwnd, uint message, nint key, nint data);
    [DllImport("user32.dll")] private static extern bool UpdateWindow(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    [InteractiveDesktopFact]
    public async Task RegionServiceCropsTheFullDesktopSelectorFrame()
    {
        var desktop = NativeCaptureBridge.GetDesktopBounds();
        var monitor = NativeCaptureBridge.GetMonitorBounds(new(0, 0));
        var capture = new NativeScreenCaptureService(CaptureBackend.GdiPlus, SelectorOptions.Magnifier | SelectorOptions.ConfirmOnRelease);
        var result = await DriveSelector(token => capture.CaptureAsync(
            new(CaptureMode.Region, null, TimeSpan.Zero), token), (hwnd, _) =>
            {
                int x = monitor.X - desktop.X + Math.Min(1000, monitor.Width / 2);
                int y = monitor.Y - desktop.Y + 30;
                SendMouse(hwnd, 0x0201, x, y);
                SendMouse(hwnd, 0x0200, x + 55, y + 20);
                SendMouse(hwnd, 0x0202, x + 55, y + 20);
            });
        Assert.Equal(new PixelRect(monitor.X + Math.Min(1000, monitor.Width / 2), monitor.Y + 30, 56, 21),
            result.DesktopBounds);
        Assert.Equal(56, result.Image.Width);
        Assert.Equal(21, result.Image.Height);
        Assert.Equal(224, result.Image.Stride);
        Assert.Equal(NativeCaptureBridge.GetMonitorDpi(new(result.DesktopBounds.X, result.DesktopBounds.Y)), result.Image.DpiX);
    }

    private static void AssertPixel(BgraImage image, int x, int y, PixelColor expected)
    {
        int index = y * image.Stride + x * 4;
        Assert.Equal(new byte[] { expected.B, expected.G, expected.R, expected.A }, image.Pixels[index..(index + 4)]);
    }

    private const string SelectorClass = "YequToolCollection.Screenshot.RegionSelector.V1";

    private static Task<SelectorResult> DriveSelector(SelectorOptions options, PixelRect bounds,
        BgraImage frame, Action<nint, CancellationTokenSource> interact)
        => DriveSelector(token => Task.Factory.StartNew(() => NativeCaptureBridge.Select(options, bounds, frame, token),
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default), interact);

    private static async Task<T> DriveSelector<T>(Func<CancellationToken, Task<T>> start,
        Action<nint, CancellationTokenSource> interact)
    {
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        var task = start(cancel.Token);
        try
        {
            while (!task.IsCompleted && !cancel.IsCancellationRequested)
            {
                nint hwnd = FindWindowW(SelectorClass, null);
                if (hwnd != 0 && IsWindowVisible(hwnd))
                {
                    interact(hwnd, cancel);
                    break;
                }
                await Task.Delay(10);
            }
            return await task;
        }
        finally
        {
            await cancel.CancelAsync();
        }
    }

    private static void SendMouse(nint window, uint message, int x, int y) =>
        Send(window, message, 0, (y << 16) | x);

    private static void Send(nint window, uint message, nint key, nint lParam = 0) =>
        Assert.True(PostMessageW(window, message, key, lParam));

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint FindWindowW(string windowClass, string? title);
    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool PostMessageW(nint window, uint message, nint wParam, nint lParam);

    private static string? InteractiveDesktopSkip =>
        Environment.GetEnvironmentVariable("YEQU_TEST_INTERACTIVE_CAPTURE") == "1"
            ? null
            : "Set YEQU_TEST_INTERACTIVE_CAPTURE=1 on an interactive Windows desktop.";

    public sealed class InteractiveDesktopFactAttribute : FactAttribute
    {
        public InteractiveDesktopFactAttribute() => Skip = InteractiveDesktopSkip;
    }

    public sealed class InteractiveDesktopTheoryAttribute : TheoryAttribute
    {
        public InteractiveDesktopTheoryAttribute() => Skip = InteractiveDesktopSkip;
    }

    private static async Task WithPrintingWindow(Func<TestWindow, Task> test, Action? onPing = null)
    {
        var ready = new TaskCompletionSource<TestWindow>(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                using (var window = new TestWindow(onPing: onPing))
                {
                    ready.SetResult(window);
                    TestWindow.PumpMessages();
                }
                stopped.SetResult();
            }
            catch (Exception error)
            {
                if (ready.TrySetException(error)) stopped.TrySetResult();
                else stopped.TrySetException(error);
            }
        }) { IsBackground = true }.Start();

        var fixture = await ready.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try { await test(fixture); }
        finally
        {
            Send(fixture.Handle, TestWindow.StopPumpingMessage, 0);
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(12));
        }
    }

    // A non-activating Win32 fixture with fixed colors and a real child HWND.
    private sealed class TestWindow : IDisposable
    {
        public static readonly PixelColor Top = new(0x22, 0x33, 0x44);
        public static readonly PixelColor Bottom = new(0xAA, 0xBB, 0xCC);
        private const int Width = 96, Height = 64, ChildX = 16, ChildY = 8, ChildWidth = 28, ChildHeight = 20;
        public const uint StopPumpingMessage = 0x8000; // WM_APP
        private readonly WindowProc procedure;
        private readonly string windowClassName = $"YequToolCollection.Screenshot.Test.{Guid.NewGuid():N}";
        private readonly nint previousDpi = SetThreadDpiAwarenessContext(new nint(-4)); // PER_MONITOR_AWARE_V2
        private readonly nint module = GetModuleHandleW(null);
        private readonly ushort windowClass;
        public nint Handle { get; }
        public PixelRect Bounds { get; }
        public PixelRect ChildBounds => new(Bounds.X + ChildX, Bounds.Y + ChildY, ChildWidth, ChildHeight);
        public PixelPoint ChildPoint => new(ChildBounds.X + 2, ChildBounds.Y + 2);
        public uint Dpi => GetDpiForWindow(Handle);

        public TestWindow(PixelRect? display = null, Action? onPing = null)
        {
            procedure = (window, message, wParam, lParam) => OnMessage(window, message, wParam, lParam, onPing);
            try
            {
                var monitor = display ?? NativeCaptureBridge.GetMonitorBounds(new(0, 0));
                Bounds = new(monitor.X + 40, monitor.Y + 40, Width, Height);
                windowClass = RegisterClassW(new WindowType { Proc = procedure, Instance = module, Name = windowClassName });
                Assert.NotEqual((ushort)0, windowClass);
                Handle = CreateWindowExW(0x08000088, windowClassName, "", 0x80000000,
                    Bounds.X, Bounds.Y, Width, Height, 0, 0, module, 0);
                Assert.NotEqual(0, Handle);
                nint child = CreateWindowExW(0, windowClassName, "", 0x50000000,
                    ChildX, ChildY, ChildWidth, ChildHeight, Handle, 0, module, 0);
                Assert.NotEqual(0, child);
                // SWP_NOACTIVATE | SWP_SHOWWINDOW
                Assert.True(SetWindowPos(Handle, new nint(-1), Bounds.X, Bounds.Y, Width, Height, 0x0050));
                UpdateWindow(Handle);
                UpdateWindow(child);
                Assert.Equal(0, DwmFlush());
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            if (Handle != 0) DestroyWindow(Handle);
            if (windowClass != 0) UnregisterClassW(windowClassName, module);
            if (previousDpi != 0) SetThreadDpiAwarenessContext(previousDpi);
        }

        public static IReadOnlyList<PixelRect> EnumerateDisplays()
        {
            var previous = SetThreadDpiAwarenessContext(new nint(-4));
            try
            {
                var displays = new List<PixelRect>();
                Assert.True(EnumDisplayMonitors(0, 0, (nint monitor, nint dc, in Rect rect, nint data) =>
                {
                    displays.Add(new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top));
                    return true;
                }, 0));
                return displays;
            }
            finally
            {
                if (previous != 0) SetThreadDpiAwarenessContext(previous);
            }
        }

        public static void PumpMessages()
        {
            int result;
            while ((result = GetMessageW(out var message, 0, 0, 0)) > 0)
                DispatchMessageW(in message);
            Assert.Equal(0, result);
        }

        private static nint OnMessage(nint window, uint message, nint wParam, nint lParam, Action? onPing)
        {
            if (message == 0 && onPing is not null) // WM_NULL
            {
                onPing();
                return 0;
            }
            if (message == StopPumpingMessage)
            {
                PostQuitMessage(0);
                return 0;
            }
            if (message == 0x000F) // WM_PAINT
            {
                var paint = new Paint();
                nint dc = BeginPaint(window, ref paint);
                Draw(window, dc);
                EndPaint(window, ref paint);
                return 0;
            }
            if (message is 0x0317 or 0x0318) // WM_PRINT and WM_PRINTCLIENT
            {
                Draw(window, wParam);
                return 0;
            }
            return DefWindowProcW(window, message, wParam, lParam);
        }

        private static void Draw(nint window, nint dc)
        {
            GetClientRect(window, out Rect bounds);
            var top = bounds with { Bottom = bounds.Bottom / 2 };
            var bottom = bounds with { Top = top.Bottom };
            Fill(dc, top, Top);
            Fill(dc, bottom, Bottom);
        }

        private static void Fill(nint dc, Rect rect, PixelColor color)
        {
            nint brush = CreateSolidBrush((uint)(color.R | (color.G << 8) | (color.B << 16)));
            FillRect(dc, in rect, brush);
            DeleteObject(brush);
        }

        [StructLayout(LayoutKind.Sequential)]
        private record struct Rect(int Left, int Top, int Right, int Bottom);

        [StructLayout(LayoutKind.Sequential)]
        private struct Message
        {
            public nint Window;
            public uint Id;
            public nuint WParam;
            public nint LParam;
            public uint Time;
            public int X, Y;
            public uint Private;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Paint
        {
            public nint Dc;
            public int Erase;
            public Rect Area;
            public int Restore, Update;
            public long Reserved1, Reserved2, Reserved3, Reserved4;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WindowType
        {
            public uint Style;
            public WindowProc Proc;
            public int ClassBytes, WindowBytes;
            public nint Instance, Icon, Cursor, Brush;
            public string? Menu;
            public string Name;
        }

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate nint WindowProc(nint window, uint message, nint wParam, nint lParam);

        [UnmanagedFunctionPointer(CallingConvention.Winapi)]
        private delegate bool DisplayProc(nint monitor, nint dc, in Rect bounds, nint data);

        [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint dpi);
        [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint dc, nint clip, DisplayProc proc, nint data);
        [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint window);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern ushort RegisterClassW(in WindowType info);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern bool UnregisterClassW(string windowClass, nint module);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern nint CreateWindowExW(uint exStyle, string className, string title, uint style,
            int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern nint DefWindowProcW(nint window, uint message, nint wParam, nint lParam);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(nint window);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(nint window, nint insertAfter,
            int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool UpdateWindow(nint window);
        [DllImport("user32.dll", ExactSpelling = true)]
        private static extern int GetMessageW(out Message message, nint window, uint min, uint max);
        [DllImport("user32.dll", ExactSpelling = true)] private static extern nint DispatchMessageW(in Message message);
        [DllImport("user32.dll")] private static extern void PostQuitMessage(int exitCode);
        [DllImport("user32.dll")] private static extern bool GetClientRect(nint window, out Rect rect);
        [DllImport("user32.dll")] private static extern nint BeginPaint(nint window, ref Paint paint);
        [DllImport("user32.dll")] private static extern bool EndPaint(nint window, ref Paint paint);
        [DllImport("user32.dll")] private static extern int FillRect(nint dc, in Rect area, nint brush);
        [DllImport("gdi32.dll")] private static extern nint CreateSolidBrush(uint color);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
        [DllImport("dwmapi.dll")] private static extern int DwmFlush();
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern nint GetModuleHandleW(string? module);
    }
}
