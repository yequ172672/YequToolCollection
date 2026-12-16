using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using Windows.Graphics.Imaging;
using Windows.Media.Editing;
using Windows.Storage;
using Windows.Storage.Streams;
using Xunit;
using YequToolCollection.Features.Screenshot.Annotation;
using YequToolCollection.Features.Screenshot.Capture;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Recording;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Screenshot.Tests;

public sealed class RecordingTests
{
    [Fact]
    public void AlignEvenTruncatesOddDimensionsAndPreservesOrigin()
    {
        var aligned = RecordingRegion.AlignEven(new PixelRect(-1920, -45, 321, 241));
        Assert.Equal(new PixelRect(-1920, -45, 320, 240), aligned);

        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingRegion.AlignEven(new PixelRect(0, 0, 15, 32)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingRegion.AlignEven(new PixelRect(0, 0, 32, 14)));
        Assert.Throws<ArgumentOutOfRangeException>(() => RecordingRegion.AlignEven(new PixelRect(0, 0, -10, 40)));
    }

    [Fact]
    public void ResolveDesktopRegionTracksCropsResizesAndUndoHistory()
    {
        var initialBounds = new PixelRect(-100, 50, 800, 600);
        Assert.Equal(initialBounds, RecordingRegion.ResolveDesktopRegion(initialBounds, []));

        var source = TestImages.Solid(800, 600, new PixelColor(10, 20, 30));
        var doc = new AnnotationDocument(source);

        // Single crop inside initial image
        doc.Apply(new CropEdit(new PixelRect(100, 50, 400, 300)));
        Assert.Equal(new PixelRect(0, 100, 400, 300),
            RecordingRegion.ResolveDesktopRegion(initialBounds, doc.Edits));

        // Resize to 200x150 (0.5x scale), then crop bottom-right quadrant (100, 75, 100, 75)
        doc.Apply(new ResizeEdit(200, 150));
        doc.Apply(new CropEdit(new PixelRect(100, 75, 100, 75)));
        Assert.Equal(new PixelRect(200, 250, 200, 150),
            RecordingRegion.ResolveDesktopRegion(initialBounds, doc.Edits));

        // Undo reverts back cleanly
        Assert.True(doc.Undo());
        Assert.Equal(new PixelRect(0, 100, 400, 300),
            RecordingRegion.ResolveDesktopRegion(initialBounds, doc.Edits));
    }

    [Fact]
    public async Task GifEncoderProducesValidDecodableAnimatedGif89a()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            string gifPath = Path.Combine(profile.FullName, "sample.gif");
            using (var fs = new FileStream(gifPath, FileMode.CreateNew, FileAccess.Write))
            using (var encoder = new GifEncoder(fs, 32, 24))
            {
                encoder.AddFrame(TestImages.Solid(32, 24, new PixelColor(255, 0, 0)), 8);
                encoder.AddFrame(TestImages.Solid(32, 24, new PixelColor(0, 255, 0)), 10);
                encoder.AddFrame(TestImages.Make(32, 24, (x, y) => new PixelColor((byte)(x * 7), (byte)(y * 10), (byte)((x + y) * 4))), 12);
                encoder.Finish();
            }

            byte[] bytes = await File.ReadAllBytesAsync(gifPath);
            Assert.Equal("GIF89a", Encoding.ASCII.GetString(bytes, 0, 6));
            Assert.Contains("NETSCAPE2.0", Encoding.ASCII.GetString(bytes));
            Assert.Equal(0x3B, bytes[^1]);

            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream);
            Assert.Equal(3u, decoder.FrameCount);
            Assert.Equal(32u, decoder.PixelWidth);
            Assert.Equal(24u, decoder.PixelHeight);

            var resized = GifEncoder.ResizeForGif(
                TestImages.Make(1920, 1080, (x, y) => new PixelColor((byte)(x & 255), (byte)(y & 255), 128)), 480);
            Assert.Equal(480, resized.Width);
            Assert.Equal(270, resized.Height);
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task RecordingSettingsDefaultsClampAndRoundTrip()
    {
        var defaults = new ScreenshotSettings();
        Assert.Equal(3u, defaults.RecordFullscreenHotkeyModifiers);
        Assert.Equal((uint)'R', defaults.RecordFullscreenHotkeyKey);
        Assert.Equal(30, defaults.RecordFrameRate);
        Assert.True(defaults.RecordCaptureCursor);
        Assert.True(defaults.RecordSystemAudio);
        Assert.False(defaults.RecordMicrophone);
        Assert.True(defaults.RecordShowIndicator);
        Assert.Equal(RecordingVideoCodec.H264, defaults.RecordVideoCodec);
        Assert.Equal(RecordingQualityPreset.High, defaults.RecordQualityPreset);
        Assert.Equal(RecordingEncoding.DefaultCustomBitrateMbps, defaults.RecordBitrateMbps);

        var profile = Directory.CreateTempSubdirectory();
        try
        {
            Directory.CreateDirectory(Path.Combine(profile.FullName, "screenshot"));
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "screenshot", "settings.json"),
                """{"RecordFrameRate": 200, "RecordBitrateMbps": 999}""");
            var store = new ScreenshotSettingsStore(profile.FullName);
            var loadedHigh = store.Load();
            Assert.Equal(60, loadedHigh.RecordFrameRate);
            Assert.Equal(RecordingEncoding.MaxBitrateMbps, loadedHigh.RecordBitrateMbps);

            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "screenshot", "settings.json"),
                """{"RecordBitrateMbps": 0}""");
            Assert.Equal(RecordingEncoding.MinBitrateMbps, store.Load().RecordBitrateMbps);

            // Legacy settings.json without encoding fields preserves new defaults cleanly.
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "screenshot", "settings.json"),
                """{"DelaySeconds": 5}""");
            var legacy = store.Load();
            Assert.Equal(RecordingVideoCodec.H264, legacy.RecordVideoCodec);
            Assert.Equal(RecordingQualityPreset.High, legacy.RecordQualityPreset);
            Assert.Equal(RecordingEncoding.DefaultCustomBitrateMbps, legacy.RecordBitrateMbps);

            var customized = defaults with
            {
                RecordFullscreenHotkeyModifiers = 6,
                RecordFullscreenHotkeyKey = 0x7A, // F11
                RecordFrameRate = 60,
                RecordCaptureCursor = false,
                RecordSystemAudio = false,
                RecordMicrophone = true,
                RecordShowIndicator = false,
                RecordVideoCodec = RecordingVideoCodec.Hevc,
                RecordQualityPreset = RecordingQualityPreset.Custom,
                RecordBitrateMbps = 45
            };
            await store.SaveAsync(customized, default);
            Assert.Equal(customized, store.Load());
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public void RecordingEncodingResolvesPresetsCustomBitrateAndCodecScaling()
    {
        foreach (var (region, fps) in new[]
        {
            (new PixelRect(0, 0, 1920, 1080), 30),
            (new PixelRect(0, 0, 2560, 1440), 60),
            (new PixelRect(0, 0, 3840, 2160), 60)
        })
        {
            var std = RecordingEncoding.Resolve(region, fps, RecordingVideoCodec.H264, RecordingQualityPreset.Standard, 25);
            var high = RecordingEncoding.Resolve(region, fps, RecordingVideoCodec.H264, RecordingQualityPreset.High, 25);
            var ultra = RecordingEncoding.Resolve(region, fps, RecordingVideoCodec.H264, RecordingQualityPreset.Ultra, 25);

            Assert.True(std.BitrateBps < high.BitrateBps, $"Expected Standard < High for {region}@{fps}.");
            Assert.True(high.BitrateBps < ultra.BitrateBps, $"Expected High < Ultra for {region}@{fps}.");
            Assert.True(std.Quality < high.Quality && high.Quality < ultra.Quality);

            var hevcHigh = RecordingEncoding.Resolve(region, fps, RecordingVideoCodec.Hevc, RecordingQualityPreset.High, 25);
            Assert.Equal(RecordingVideoCodec.Hevc, hevcHigh.Codec);
            Assert.True(hevcHigh.BitrateBps < high.BitrateBps);
        }

        var custom = RecordingEncoding.Resolve(new PixelRect(0, 0, 2560, 1440), 60,
            RecordingVideoCodec.H264, RecordingQualityPreset.Custom, 45);
        Assert.Equal(45_000_000u, custom.BitrateBps);
        Assert.Equal(67_500_000u, custom.MaxBitrateBps);

        Assert.Equal((uint)RecordingEncoding.MinBitrateMbps * 1_000_000u,
            RecordingEncoding.Resolve(new PixelRect(0, 0, 64, 48), 30, RecordingVideoCodec.H264, RecordingQualityPreset.Custom, 0).BitrateBps);
        Assert.Equal((uint)RecordingEncoding.MaxBitrateMbps * 1_000_000u,
            RecordingEncoding.Resolve(new PixelRect(0, 0, 64, 48), 30, RecordingVideoCodec.H264, RecordingQualityPreset.Custom, 999).BitrateBps);
    }

    [Fact]
    public void NativeRecorderRejectsInvalidParameters()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeRecorderBridge.Start(
            new RecordingOptions(new PixelRect(0, 0, 15, 100), "C:\\nonexistent\\out.mp4", FrameRate: 30)));
        Assert.Throws<ArgumentOutOfRangeException>(() => NativeRecorderBridge.Start(
            new RecordingOptions(new PixelRect(0, 0, 100, 100), "C:\\nonexistent\\out.mp4", FrameRate: 5)));
        Assert.Throws<ArgumentException>(() => NativeRecorderBridge.GetStats(0));
        Assert.Throws<ArgumentException>(() => NativeRecorderBridge.Stop(0, discardOutput: true));
    }

    [Fact]
    public async Task OffDesktopNativeRecordingCreatesPlayableMp4AndExportsGif()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            string mp4Path = Path.Combine(profile.FullName, "offdesktop.mp4");
            string gifPath = Path.Combine(profile.FullName, "offdesktop.gif");
            var service = new NativeScreenRecorderService();

            var options = new RecordingOptions(
                new PixelRect(-100_000, -100_000, 65, 49), // intentionally odd -> aligned to 64x48
                mp4Path,
                FrameRate: 30,
                CaptureCursor: false,
                CaptureSystemAudio: false,
                CaptureMicrophone: false);

            await using var session = await service.StartAsync(options, default);
            Assert.Equal(new PixelRect(-100_000, -100_000, 64, 48), session.Options.Region);

            await Task.Delay(320);
            session.Pause();
            Assert.True(session.IsPaused);
            await Task.Delay(120);
            session.Resume();
            Assert.False(session.IsPaused);
            await Task.Delay(200);

            var result = await session.StopAsync(default);
            Assert.Equal(mp4Path, result.OutputPath);
            Assert.True(File.Exists(mp4Path));
            Assert.True(new FileInfo(mp4Path).Length > 0);
            Assert.True(result.VideoFrames >= 2);

            string exportedGif = await service.ExportGifAsync(mp4Path, gifPath, fps: 10, maxWidth: 48);
            Assert.Equal(gifPath, exportedGif);
            Assert.True(File.Exists(gifPath));

            byte[] gifBytes = await File.ReadAllBytesAsync(gifPath);
            Assert.Equal("GIF89a", Encoding.ASCII.GetString(gifBytes, 0, 6));
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(gifBytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.GifDecoderId, stream);
            Assert.True(decoder.FrameCount >= 1);
            Assert.Equal(48u, decoder.PixelWidth);
            Assert.Equal(36u, decoder.PixelHeight);
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task RealDesktopRecordingWithAudioProducesFinalizedMp4WithMoovAtom()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            PixelRect monitor = NativeCaptureBridge.GetMonitorBounds(null);
            var region = new PixelRect(monitor.X, monitor.Y, Math.Min(320, monitor.Width), Math.Min(240, monitor.Height));
            string mp4Path = Path.Combine(profile.FullName, "desktop-audio.mp4");
            var service = new NativeScreenRecorderService();

            var options = new RecordingOptions(
                region,
                mp4Path,
                FrameRate: 30,
                CaptureCursor: true,
                CaptureSystemAudio: true,
                CaptureMicrophone: false);

            await using var session = await service.StartAsync(options, default);
            await Task.Delay(500);
            session.Pause();
            await Task.Delay(120);
            session.Resume();
            await Task.Delay(300);

            var result = await session.StopAsync(default);
            // Calling StopAsync a second time must be idempotent and never corrupt output.
            await session.StopAsync(default);

            Assert.True(File.Exists(mp4Path));
            Assert.True(result.VideoFrames >= 2);
            var mp4 = AssertValidFinalizedMp4(mp4Path);
            Assert.True(mp4.VideoSamples >= 2);
            if (mp4.HasAudioTrack)
            {
                Assert.True(mp4.AudioDuration > 0, "Audio track duration must be non-zero.");
                Assert.True(mp4.AudioMinDelta > 0, "Audio stts sample delta must be non-zero.");
            }

            var file = await StorageFile.GetFileFromPathAsync(mp4Path);
            var clip = await MediaClip.CreateFromFileAsync(file);
            Assert.True(clip.OriginalDuration > TimeSpan.Zero);

            int decodedFrames = 0;
            NativeRecorderBridge.ExtractVideoFrames(mp4Path, targetFps: 10, maxWidth: 160, (frame, _) =>
            {
                Assert.True(frame.Width > 0 && frame.Height > 0);
                decodedFrames++;
            }, default);
            Assert.True(decodedFrames >= 2, $"Expected at least 2 decoded frames, got {decodedFrames}.");
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task PauseResumeAndStopWhilePausedProduceSmoothValidMp4()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            PixelRect monitor = NativeCaptureBridge.GetMonitorBounds(null);
            var region = new PixelRect(monitor.X, monitor.Y, Math.Min(320, monitor.Width), Math.Min(240, monitor.Height));
            string mp4Path = Path.Combine(profile.FullName, "pause-resume-stop-paused.mp4");
            var service = new NativeScreenRecorderService();

            var options = new RecordingOptions(
                region,
                mp4Path,
                FrameRate: 30,
                CaptureCursor: false,
                CaptureSystemAudio: true,
                CaptureMicrophone: false);

            await using var session = await service.StartAsync(options, default);
            await Task.Delay(350);
            session.Pause();
            await Task.Delay(400);
            session.Resume();
            await Task.Delay(350);
            session.Pause();
            await Task.Delay(150);

            // Stop while paused must finalize cleanly without injecting pause-sleep gaps.
            var result = await session.StopAsync(default);
            Assert.True(File.Exists(mp4Path));
            Assert.True(result.VideoFrames >= 4);

            var mp4 = AssertValidFinalizedMp4(mp4Path);
            Assert.True(mp4.VideoSamples >= 4);
            Assert.True(mp4.VideoMaxDelta <= mp4.VideoMinDelta * 4,
                $"Unexpected video frame gap across pause/resume: minDelta={mp4.VideoMinDelta}, maxDelta={mp4.VideoMaxDelta}.");
            if (mp4.HasAudioTrack)
            {
                Assert.True(mp4.AudioDuration > 0, "Audio track duration must be non-zero.");
                Assert.True(mp4.AudioMinDelta > 0, "Audio stts sample delta must be non-zero.");
            }

            var file = await StorageFile.GetFileFromPathAsync(mp4Path);
            var clip = await MediaClip.CreateFromFileAsync(file);
            Assert.True(clip.OriginalDuration >= TimeSpan.FromMilliseconds(400));
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task HighProfileAndCustomBitrateAndHevcProduceValidPlayableMp4()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var service = new NativeScreenRecorderService();
            var region = new PixelRect(-100_000, -100_000, 64, 48);

            // 1. H.264 High preset (targets High Profile = 100, or Main = 77 on software fallback)
            string highPath = Path.Combine(profile.FullName, "h264-high.mp4");
            await using (var s = await service.StartAsync(new RecordingOptions(
                region, highPath, FrameRate: 30, CaptureCursor: false, CaptureSystemAudio: false, CaptureMicrophone: false,
                Codec: RecordingVideoCodec.H264, QualityPreset: RecordingQualityPreset.High), default))
            {
                await Task.Delay(250);
                var res = await s.StopAsync(default);
                Assert.True(res.VideoFrames >= 2);
            }
            var highMp4 = AssertValidFinalizedMp4(highPath);
            Assert.True(highMp4.AvcProfile is 100 or 77, $"Unexpected AVC profile: {highMp4.AvcProfile}");
            var highClip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(highPath));
            Assert.True(highClip.OriginalDuration > TimeSpan.Zero);

            // 2. H.264 Custom 40 Mbps
            string customPath = Path.Combine(profile.FullName, "h264-custom.mp4");
            await using (var s = await service.StartAsync(new RecordingOptions(
                region, customPath, FrameRate: 30, CaptureCursor: false, CaptureSystemAudio: false, CaptureMicrophone: false,
                Codec: RecordingVideoCodec.H264, QualityPreset: RecordingQualityPreset.Custom, CustomBitrateMbps: 40), default))
            {
                await Task.Delay(250);
                var res = await s.StopAsync(default);
                Assert.True(res.VideoFrames >= 2);
            }
            AssertValidFinalizedMp4(customPath);
            var customClip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(customPath));
            Assert.True(customClip.OriginalDuration > TimeSpan.Zero);

            // 3. HEVC Ultra preset (uses native HEVC if available, or auto-falls back to H.264)
            string hevcPath = Path.Combine(profile.FullName, "hevc-ultra.mp4");
            await using (var s = await service.StartAsync(new RecordingOptions(
                region, hevcPath, FrameRate: 30, CaptureCursor: false, CaptureSystemAudio: false, CaptureMicrophone: false,
                Codec: RecordingVideoCodec.Hevc, QualityPreset: RecordingQualityPreset.Ultra), default))
            {
                await Task.Delay(250);
                var res = await s.StopAsync(default);
                Assert.True(res.VideoFrames >= 2);
            }
            AssertValidFinalizedMp4(hevcPath);
            var hevcClip = await MediaClip.CreateFromFileAsync(await StorageFile.GetFileFromPathAsync(hevcPath));
            Assert.True(hevcClip.OriginalDuration > TimeSpan.Zero);
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task CancelRecordingDeletesOutputAndConcurrentStatsDuringStopDoNotCrash()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            PixelRect monitor = NativeCaptureBridge.GetMonitorBounds(null);
            var region = new PixelRect(monitor.X, monitor.Y, Math.Min(160, monitor.Width), Math.Min(120, monitor.Height));
            string mp4Path = Path.Combine(profile.FullName, "discarded.mp4");
            var service = new NativeScreenRecorderService();

            var options = new RecordingOptions(region, mp4Path, FrameRate: 30, CaptureCursor: false,
                CaptureSystemAudio: false, CaptureMicrophone: false);

            await using var session = await service.StartAsync(options, default);
            using var pollCts = new CancellationTokenSource();
            var poller = Task.Run(() =>
            {
                while (!pollCts.IsCancellationRequested)
                {
                    _ = session.GetStats();
                }
            });

            await Task.Delay(250);
            await session.CancelAsync();
            pollCts.Cancel();
            await poller;

            Assert.False(File.Exists(mp4Path), "Cancelled recording should delete its output file.");
            var afterStats = session.GetStats();
            Assert.Equal(0UL, afterStats.VideoFrames);
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task InstantStopEitherProducesValidMp4OrCleansUpCorruptFile()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            PixelRect monitor = NativeCaptureBridge.GetMonitorBounds(null);
            var region = new PixelRect(monitor.X, monitor.Y, Math.Min(160, monitor.Width), Math.Min(120, monitor.Height));
            string mp4Path = Path.Combine(profile.FullName, "instant.mp4");
            var service = new NativeScreenRecorderService();

            var options = new RecordingOptions(region, mp4Path, FrameRate: 30, CaptureCursor: false,
                CaptureSystemAudio: true, CaptureMicrophone: false);

            await using var session = await service.StartAsync(options, default);
            try
            {
                await session.StopAsync(default);
                Assert.True(File.Exists(mp4Path));
                var mp4 = AssertValidFinalizedMp4(mp4Path);
                if (mp4.HasAudioTrack)
                {
                    Assert.True(mp4.AudioDuration > 0, "Instant stop must not produce a 0-duration AAC audio track.");
                    Assert.True(mp4.AudioMinDelta > 0, "Instant stop must not produce a 0-delta AAC sample.");
                }
            }
            catch (COMException)
            {
                Assert.False(File.Exists(mp4Path), "Failed 0-frame stop must not leave an unplayable MP4 on disk.");
            }
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public void LayeredIndicatorWindowAcceptsCaptureExclusionAffinity()
    {
        PixelRect monitor = NativeCaptureBridge.GetMonitorBounds(null);
        const int size = 32;
        int x = monitor.X + Math.Max(0, monitor.Width - size - 20);
        int y = monitor.Y + 20;

        using var probe = new LayeredIndicatorProbeWindow(x, y, size, b: 102, g: 211, r: 34);
        Assert.NotEqual(0, probe.Hwnd);
        Assert.True(probe.UpdateSucceeded, "UpdateLayeredWindow failed for indicator window.");
        Assert.True(probe.Visible, "Indicator window did not become visible.");
        Assert.True(probe.SetExcludedFromCapture(true), "SetWindowDisplayAffinity(WDA_EXCLUDEFROMCAPTURE) failed.");
        Assert.Equal(0x00000011u, probe.GetDisplayAffinity());
    }

    [NativeCaptureTests.InteractiveDesktopFact]
    public async Task CaptureExcludedLayeredIndicatorWindowIsHiddenFromScreenRecording()
    {
        var profile = Directory.CreateTempSubdirectory();
        const int size = 48;
        PixelRect monitor = NativeCaptureBridge.GetMonitorBounds(null);
        int x = monitor.X + Math.Max(0, monitor.Width - size - 24);
        int y = monitor.Y + 24;
        var captureRect = new PixelRect(x & ~1, y & ~1, size, size);

        // Pick a vivid magenta BGRA color unlikely to exist at the top-right desktop corner.
        const byte targetB = 255, targetG = 0, targetR = 255;
        static int CountMagenta(BgraImage img)
        {
            int hits = 0;
            for (int py = 0; py < img.Height; py++)
            {
                int row = py * img.Stride;
                for (int px = 0; px < img.Width; px++)
                {
                    int o = row + px * 4;
                    // Allow YUV/H.264 chroma subsampling tolerance.
                    if (img.Pixels[o] > 200 && img.Pixels[o + 1] < 55 && img.Pixels[o + 2] > 200)
                        hits++;
                }
            }
            return hits;
        }

        BgraImage baseline = NativeCaptureBridge.Capture(captureRect, CaptureBackend.Wgc, default);
        int baselineMagenta = CountMagenta(baseline);

        using var probe = new LayeredIndicatorProbeWindow(captureRect.X, captureRect.Y, size, targetB, targetG, targetR);
        try
        {
            Assert.NotEqual(0, probe.Hwnd);
            await Task.Delay(150);

            // Control check: WITHOUT WDA_EXCLUDEFROMCAPTURE, the probe window is genuinely captured on screen.
            BgraImage visibleFrame = NativeCaptureBridge.Capture(captureRect, CaptureBackend.Wgc, default);
            int visibleMagenta = CountMagenta(visibleFrame);
            Assert.True(visibleMagenta > baselineMagenta + (size * size / 2),
                $"Control check failed: probe window was not visible in WGC capture ({visibleMagenta} vs baseline {baselineMagenta}).");

            // Now apply WDA_EXCLUDEFROMCAPTURE (0x11), identical to ScreenshotSilentIndicator.
            Assert.True(probe.SetExcludedFromCapture(true));
            await Task.Delay(150);

            // Verify static WGC capture excludes the window.
            BgraImage excludedWgc = NativeCaptureBridge.Capture(captureRect, CaptureBackend.Wgc, default);
            Assert.True(CountMagenta(excludedWgc) <= baselineMagenta + 16,
                $"WGC capture leaked excluded indicator pixels ({CountMagenta(excludedWgc)} vs baseline {baselineMagenta}).");

            // Verify actual MP4 screen recording excludes the window in every decoded frame.
            string mp4Path = Path.Combine(profile.FullName, "excluded-indicator.mp4");
            var service = new NativeScreenRecorderService();
            var options = new RecordingOptions(captureRect, mp4Path, FrameRate: 30, CaptureCursor: false,
                CaptureSystemAudio: false, CaptureMicrophone: false);
            await using var session = await service.StartAsync(options, default);
            await Task.Delay(400);
            await session.StopAsync(default);

            AssertValidFinalizedMp4(mp4Path);
            int decoded = 0;
            int maxMagentaInVideo = 0;
            NativeRecorderBridge.ExtractVideoFrames(mp4Path, targetFps: 10, maxWidth: size, (frame, _) =>
            {
                decoded++;
                maxMagentaInVideo = Math.Max(maxMagentaInVideo, CountMagenta(frame));
            }, default);

            Assert.True(decoded >= 2, $"Expected at least 2 recorded frames, got {decoded}.");
            Assert.True(maxMagentaInVideo <= baselineMagenta + 16,
                $"Recorded MP4 leaked capture-excluded indicator pixels ({maxMagentaInVideo} vs baseline {baselineMagenta}).");
        }
        finally
        {
            profile.Delete(true);
        }
    }

    private sealed record Mp4Inspection(
        ulong VideoDuration,
        long VideoSamples,
        uint VideoMinDelta,
        uint VideoMaxDelta,
        bool HasAudioTrack,
        ulong AudioDuration,
        long AudioSamples,
        uint AudioMinDelta,
        byte? AvcProfile);

    private static Mp4Inspection AssertValidFinalizedMp4(string mp4Path)
    {
        byte[] data = File.ReadAllBytes(mp4Path);
        int pos = 0;
        var boxes = new List<(string Type, long Size, int ContentStart, int ContentEnd)>();

        while (pos < data.Length)
        {
            Assert.True(data.Length - pos >= 8, $"Truncated MP4 box header at offset {pos}.");
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(data, pos + 4, 4);
            int headerLen = 8;
            if (size == 1)
            {
                Assert.True(data.Length - pos >= 16);
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8, 8));
                headerLen = 16;
                Assert.True(size >= 16);
            }
            else
            {
                Assert.True(size >= 8, $"Unfinalized MP4 box '{type}' with size {size} at offset {pos}.");
            }

            Assert.True(pos + size <= data.Length, $"MP4 box '{type}' extends past EOF.");
            boxes.Add((type, size, pos + headerLen, (int)(pos + size)));
            pos += (int)size;
        }

        Assert.Equal(data.Length, pos);
        Assert.Contains(boxes, b => b.Type == "ftyp");
        Assert.Contains(boxes, b => b.Type == "mdat" && b.Size > 16);
        var moov = Assert.Single(boxes, b => b.Type == "moov" && b.Size > 16);

        bool hasVideo = false;
        ulong videoDur = 0;
        long videoSamples = 0;
        uint videoMinDelta = 0, videoMaxDelta = 0;
        bool hasAudio = false;
        ulong audioDur = 0;
        long audioSamples = 0;
        uint audioMinDelta = 0;
        byte? avcProfile = null;

        foreach (var trak in EnumerateChildBoxes(data, moov.ContentStart, moov.ContentEnd, "trak"))
        {
            string? handler = null;
            ulong mdhdDur = 0;
            long sttsSamples = 0;
            uint minDelta = uint.MaxValue, maxDelta = 0;
            byte? trackAvcProfile = null;

            void WalkTrack(int start, int end)
            {
                foreach (var child in EnumerateChildBoxes(data, start, end, null))
                {
                    if (child.Type is "mdia" or "minf" or "stbl")
                    {
                        WalkTrack(child.ContentStart, child.ContentEnd);
                    }
                    else if (child.Type == "stsd" && child.ContentEnd - child.ContentStart >= 8)
                    {
                        foreach (var entry in EnumerateChildBoxes(data, child.ContentStart + 8, child.ContentEnd, null))
                        {
                            if (entry.Type == "avc1" && entry.ContentStart + 78 < entry.ContentEnd)
                            {
                                foreach (var cfg in EnumerateChildBoxes(data, entry.ContentStart + 78, entry.ContentEnd, "avcC"))
                                {
                                    if (cfg.ContentStart + 2 <= cfg.ContentEnd)
                                        trackAvcProfile = data[cfg.ContentStart + 1];
                                }
                            }
                        }
                    }
                    else if (child.Type == "hdlr" && child.ContentEnd - child.ContentStart >= 12)
                    {
                        handler = Encoding.ASCII.GetString(data, child.ContentStart + 8, 4);
                    }
                    else if (child.Type == "mdhd" && child.ContentEnd - child.ContentStart >= 20)
                    {
                        byte ver = data[child.ContentStart];
                        mdhdDur = ver == 0
                            ? BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(child.ContentStart + 16, 4))
                            : BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(child.ContentStart + 24, 8));
                    }
                    else if (child.Type == "stts" && child.ContentEnd - child.ContentStart >= 8)
                    {
                        uint count = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(child.ContentStart + 4, 4));
                        int p = child.ContentStart + 8;
                        for (uint i = 0; i < count && p + 8 <= child.ContentEnd; i++, p += 8)
                        {
                            uint sc = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p, 4));
                            uint sd = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(p + 4, 4));
                            sttsSamples += sc;
                            if (sd < minDelta) minDelta = sd;
                            if (sd > maxDelta) maxDelta = sd;
                        }
                    }
                }
            }

            WalkTrack(trak.ContentStart, trak.ContentEnd);
            if (handler == "vide")
            {
                hasVideo = true;
                videoDur = mdhdDur;
                videoSamples = sttsSamples;
                videoMinDelta = minDelta == uint.MaxValue ? 0 : minDelta;
                videoMaxDelta = maxDelta;
                avcProfile = trackAvcProfile;
            }
            else if (handler == "soun")
            {
                hasAudio = true;
                audioDur = mdhdDur;
                audioSamples = sttsSamples;
                audioMinDelta = minDelta == uint.MaxValue ? 0 : minDelta;
            }
        }

        Assert.True(hasVideo, "MP4 moov atom does not contain a video ('vide') track.");
        Assert.True(videoDur > 0, "Video track duration must be positive.");
        Assert.True(videoSamples >= 1, "Video track must contain at least 1 sample.");
        Assert.True(videoMinDelta > 0, "Video track sample delta must be positive.");
        return new(videoDur, videoSamples, videoMinDelta, videoMaxDelta, hasAudio, audioDur, audioSamples, audioMinDelta, avcProfile);
    }

    private static List<(string Type, int ContentStart, int ContentEnd)> EnumerateChildBoxes(
        byte[] data, int start, int end, string? filterType)
    {
        var result = new List<(string, int, int)>();
        int pos = start;
        while (pos + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos, 4));
            string type = Encoding.ASCII.GetString(data, pos + 4, 4);
            int hdr = 8;
            if (size == 1 && pos + 16 <= end)
            {
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8, 8));
                hdr = 16;
            }
            else if (size == 0)
            {
                size = end - pos;
            }
            if (size < hdr || pos + size > end) break;
            if (filterType is null || type == filterType)
                result.Add((type, pos + hdr, (int)(pos + size)));
            pos += (int)size;
        }
        return result;
    }

    private sealed class LayeredIndicatorProbeWindow : IDisposable
    {
        private const uint WmClose = 0x0010;
        private const uint WmAppSetAffinity = 0x8001;
        private readonly ManualResetEventSlim ready = new();
        private readonly Thread thread;
        private uint threadId;
        public nint Hwnd { get; private set; }
        public bool UpdateSucceeded { get; private set; }
        public bool Visible { get; private set; }

        public LayeredIndicatorProbeWindow(int x, int y, int size, byte b, byte g, byte r)
        {
            thread = new Thread(() => Run(x, y, size, b, g, r)) { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            ready.Wait();
        }

        public bool SetExcludedFromCapture(bool excluded)
        {
            if (Hwnd == 0) return false;
            return SetWindowDisplayAffinity(Hwnd, excluded ? 0x00000011u : 0u);
        }

        public uint GetDisplayAffinity()
        {
            if (Hwnd == 0 || !GetWindowDisplayAffinity(Hwnd, out uint affinity))
                return uint.MaxValue;
            return affinity;
        }

        private void Run(int x, int y, int size, byte b, byte g, byte r)
        {
            SetThreadDpiAwarenessContext(new nint(-4)); // DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2
            threadId = GetCurrentThreadId();
            const uint wsPopup = 0x80000000;
            const uint wsEx = 0x00080000 | 0x00000020 | 0x00000008 | 0x00000080 | 0x08000000;
            Hwnd = CreateWindowExW(wsEx, "STATIC", "", wsPopup, 0, 0, 1, 1, 0, 0, GetModuleHandleW(null), 0);
            if (Hwnd != 0)
            {
                nint screenDc = GetDC(0);
                nint memDc = CreateCompatibleDC(screenDc);
                var bmi = new BitmapInfo
                {
                    bmiHeader = new BitmapInfoHeader
                    {
                        biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                        biWidth = size,
                        biHeight = -size,
                        biPlanes = 1,
                        biBitCount = 32
                    }
                };
                nint dib = CreateDIBSection(screenDc, ref bmi, 0, out nint bits, 0, 0);
                nint oldBmp = SelectObject(memDc, dib);
                byte[] pixels = new byte[size * size * 4];
                for (int i = 0; i < pixels.Length; i += 4)
                {
                    pixels[i] = b;
                    pixels[i + 1] = g;
                    pixels[i + 2] = r;
                    pixels[i + 3] = 255;
                }
                Marshal.Copy(pixels, 0, bits, pixels.Length);

                var dst = new NativePoint(x, y);
                var sz = new NativeSize(size, size);
                var src = new NativePoint(0, 0);
                var blend = new BlendFunction { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
                UpdateSucceeded = UpdateLayeredWindow(Hwnd, 0, ref dst, ref sz, memDc, ref src, 0, ref blend, 2);
                SetWindowPos(Hwnd, new nint(-1), x, y, size, size, 0x0010 | 0x0040 | 0x0400);
                Visible = IsWindowVisible(Hwnd);

                SelectObject(memDc, oldBmp);
                DeleteObject(dib);
                DeleteDC(memDc);
                ReleaseDC(0, screenDc);
            }
            ready.Set();

            while (GetMessageW(out var msg, 0, 0, 0) > 0)
            {
                if (msg.message == WmAppSetAffinity) break;
                TranslateMessage(ref msg);
                DispatchMessageW(ref msg);
            }
            if (Hwnd != 0)
            {
                DestroyWindow(Hwnd);
                Hwnd = 0;
            }
        }

        public void Dispose()
        {
            if (threadId != 0)
            {
                if (Hwnd != 0) PostMessageW(Hwnd, WmClose, 0, 0);
                PostThreadMessageW(threadId, 0x0012 /* WM_QUIT */, 0, 0);
            }
            thread.Join(2000);
            ready.Dispose();
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct NativePoint(int x, int y) { public int X = x, Y = y; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeSize(int cx, int cy) { public int Width = cx, Height = cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct NativeMsg { public nint hwnd; public uint message; public nuint wParam; public nint lParam; public uint time; public NativePoint pt; }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfoHeader
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo { public BitmapInfoHeader bmiHeader; public uint bmiColors; }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandleW(string? moduleName);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hWnd, uint affinity);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hWnd, out uint affinity);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(nint hWnd, nint hdcDst, ref NativePoint pptDst, ref NativeSize psize,
        nint hdcSrc, ref NativePoint pptSrc, uint crKey, ref BlendFunction pblend, uint dwFlags);
    [DllImport("user32.dll")] private static extern int GetMessageW(out NativeMsg msg, nint hWnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool TranslateMessage(ref NativeMsg msg);
    [DllImport("user32.dll")] private static extern nint DispatchMessageW(ref NativeMsg msg);
    [DllImport("user32.dll")] private static extern bool PostMessageW(nint hWnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hDC);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hDC);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hDC, ref BitmapInfo pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hDC, nint hGdiObj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint hObject);
}
