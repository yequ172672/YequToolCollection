using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Recording;

public static class NativeRecorderBridge
{
    private const string Library = @"Screenshot\native\Screenshot.Native.dll";
    private const DllImportSearchPath SearchPaths = DllImportSearchPath.AssemblyDirectory | DllImportSearchPath.System32;

    public static nint Start(RecordingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.OutputPath))
            throw new ArgumentException("Output path is required.", nameof(options));
        if (options.FrameRate is < 10 or > 60)
            throw new ArgumentOutOfRangeException(nameof(options), "Frame rate must be between 10 and 60 fps.");

        var aligned = RecordingRegion.AlignEven(options.Region);
        var profile = RecordingEncoding.Resolve(aligned, options.FrameRate, options.Codec, options.QualityPreset, options.CustomBitrateMbps);
        var config = new RecordConfig
        {
            Region = aligned,
            Fps = (uint)options.FrameRate,
            CaptureCursor = options.CaptureCursor ? 1u : 0u,
            CaptureSystemAudio = options.CaptureSystemAudio ? 1u : 0u,
            CaptureMicrophone = options.CaptureMicrophone ? 1u : 0u,
            Codec = (uint)profile.Codec,
            BitrateBps = profile.BitrateBps,
            MaxBitrateBps = profile.MaxBitrateBps,
            Quality = profile.Quality
        };

        int status = ScreenshotRecordStartV1(in config, options.OutputPath, out nint sessionHandle);
        CheckStatus(status, default);
        if (sessionHandle == 0)
            throw new InvalidDataException("Native screen recorder did not return a session handle.");
        return sessionHandle;
    }

    public static void SetPaused(nint sessionHandle, bool paused)
    {
        if (sessionHandle == 0) throw new ArgumentException("Invalid recording session handle.", nameof(sessionHandle));
        CheckStatus(ScreenshotRecordSetPausedV1(sessionHandle, paused ? 1u : 0u), default);
    }

    public static RecordingStats GetStats(nint sessionHandle)
    {
        if (sessionHandle == 0) throw new ArgumentException("Invalid recording session handle.", nameof(sessionHandle));
        CheckStatus(ScreenshotRecordGetStatsV1(sessionHandle, out var native), default);
        return new RecordingStats(
            TimeSpan.FromTicks(Math.Max(0, native.Elapsed100ns)),
            native.VideoFrames,
            native.IsPaused != 0,
            native.HasSystemAudio != 0,
            native.HasMicrophone != 0);
    }

    public static void Stop(nint sessionHandle, bool discardOutput)
    {
        if (sessionHandle == 0) throw new ArgumentException("Invalid recording session handle.", nameof(sessionHandle));
        CheckStatus(ScreenshotRecordStopV1(sessionHandle, discardOutput ? 1u : 0u), default);
    }

    public static void ExtractVideoFrames(
        string mp4Path,
        uint targetFps,
        uint maxWidth,
        Action<BgraImage, int> onFrame,
        CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(mp4Path))
            throw new ArgumentException("MP4 path is required.", nameof(mp4Path));
        ArgumentNullException.ThrowIfNull(onFrame);
        if (targetFps is 0 or > 60)
            throw new ArgumentOutOfRangeException(nameof(targetFps));
        token.ThrowIfCancellationRequested();

        byte[]? reusable = null;
        Exception? managedError = null;
        VideoFrameCallback callback = (pixelsPtr, width, height, stride, delayCs, _) =>
        {
            if (token.IsCancellationRequested)
                return unchecked((int)0x800704C7);

            try
            {
                int needed = checked(stride * height);
                if (reusable is null || reusable.Length < needed)
                    reusable = new byte[needed];
                Marshal.Copy(pixelsPtr, reusable, 0, needed);
                var frame = new BgraImage(reusable, width, height, stride);
                onFrame(frame, delayCs);
                return 0;
            }
            catch (OperationCanceledException)
            {
                return unchecked((int)0x800704C7);
            }
            catch (Exception error)
            {
                managedError = error;
                return Marshal.GetHRForException(error);
            }
        };

        int status = ScreenshotExtractVideoFramesV1(
            mp4Path, targetFps, maxWidth, callback, nint.Zero, token.WaitHandle.SafeWaitHandle);
        GC.KeepAlive(callback);

        if (managedError is not null)
            throw managedError;
        CheckStatus(status, token);
    }

    private static void CheckStatus(int status, CancellationToken token)
    {
        if (status == unchecked((int)0x800704C7)) throw new OperationCanceledException(token);
        if (status < 0) Marshal.ThrowExceptionForHR(status, new IntPtr(-1));
        if (status != 0) throw new InvalidDataException("Incomplete screen recorder result.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecordConfig
    {
        public PixelRect Region;
        public uint Fps;
        public uint CaptureCursor;
        public uint CaptureSystemAudio;
        public uint CaptureMicrophone;
        public uint Codec;
        public uint BitrateBps;
        public uint MaxBitrateBps;
        public uint Quality;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RecordStats
    {
        public long Elapsed100ns;
        public ulong VideoFrames;
        public uint IsPaused;
        public uint HasSystemAudio;
        public uint HasMicrophone;
        public int LastError;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int VideoFrameCallback(
        nint bgraPixels, int width, int height, int stride, int delayCentiseconds, nint context);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int ScreenshotRecordStartV1(
        in RecordConfig config, string outputPath, out nint sessionHandle);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotRecordSetPausedV1(nint sessionHandle, uint paused);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotRecordGetStatsV1(nint sessionHandle, out RecordStats stats);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern int ScreenshotRecordStopV1(nint sessionHandle, uint discardOutput);

    [DefaultDllImportSearchPaths(SearchPaths)]
    [DllImport(Library, ExactSpelling = true, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Unicode)]
    private static extern int ScreenshotExtractVideoFramesV1(
        string mp4Path, uint targetFps, uint maxWidth,
        VideoFrameCallback callback, nint context, SafeWaitHandle cancelEvent);
}
