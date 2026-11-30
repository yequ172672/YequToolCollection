using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class WicClipboardCodec
{
    private static readonly Guid Png = new("1b7cfaf4-713f-473c-bbcd-6137425faeaf");
    private static readonly Guid Bgra = new("6fddc324-4e03-4bfe-b185-3d77768dc90f");
    private static readonly Guid FactoryClass = new("cacaf262-9370-4615-a13b-9f5539da4c0a");

    public static byte[]? EncodePng(int width, int height, byte[] pixels, int maximumBytes)
    {
        var stream = CreateMemoryStream(null, 0);
        if (stream is null) return null;
        ImagingFactory? factory = null;
        BitmapEncoder? encoder = null;
        FrameEncode? frame = null;
        try
        {
            factory = CreateFactory();
            factory.CreateEncoder(in Png, 0, out encoder);
            encoder.Initialize(stream, 2); // WICBitmapEncoderNoCache
            encoder.CreateNewFrame(out frame, 0);
            frame.Initialize(0);
            frame.SetSize(width, height);
            frame.SetResolution(96, 96);
            var pixelFormat = Bgra;
            frame.SetPixelFormat(ref pixelFormat);
            if (pixelFormat != Bgra) return null;
            frame.WritePixels(height, width * 4, pixels.Length, pixels);
            frame.Commit();
            encoder.Commit();
            stream.Stat(out var stat, 1);
            if (stat.cbSize <= 0 || stat.cbSize > maximumBytes) return null;
            var encoded = new byte[(int)stat.cbSize];
            stream.Seek(0, 0, 0);
            stream.Read(encoded, encoded.Length, 0);
            return encoded;
        }
        catch (COMException) { return null; }
        finally { Release(frame, encoder, factory, stream); }
    }

    public static (int Width, int Height, byte[] Pixels)? DecodeBgra(byte[] encoded, Func<int, int, bool> validSize, int maximumBytes)
    {
        var stream = CreateMemoryStream(encoded, encoded.Length);
        if (stream is null) return null;
        ImagingFactory? factory = null;
        BitmapDecoder? decoder = null;
        BitmapSource? frame = null;
        FormatConverter? converted = null;
        try
        {
            factory = CreateFactory();
            factory.CreateDecoderFromStream(stream, 0, 0, out decoder);
            decoder.GetFrame(0, out frame);
            frame.GetSize(out int width, out int height);
            if (!validSize(width, height) || (long)width * height * 4 > maximumBytes) return null;
            var pixels = new byte[width * height * 4];
            factory.CreateFormatConverter(out converted);
            converted.Initialize(frame, in Bgra, 0, 0, 0, 0);
            converted.CopyPixels(0, width * 4, pixels.Length, pixels);
            return (width, height, pixels);
        }
        catch (COMException) { return null; }
        finally { Release(converted, frame, decoder, factory, stream); }
    }

    private static ImagingFactory CreateFactory() =>
        (ImagingFactory)Activator.CreateInstance(Type.GetTypeFromCLSID(FactoryClass, throwOnError: true)!)!;

    private static void Release(params object?[] objects)
    {
        foreach (object? item in objects)
            if (item is not null) Marshal.ReleaseComObject(item);
    }

    [DllImport("shlwapi.dll", EntryPoint = "SHCreateMemStream")]
    [return: MarshalAs(UnmanagedType.Interface)]
    private static extern IStream? CreateMemoryStream([In] byte[]? bytes, int length);

    // The unused slots retain the order declared in the Windows SDK's wincodec.h.
    [ComImport, Guid("ec5ec8a9-c395-4314-9c77-54d7a935ff70"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ImagingFactory
    {
        void CreateDecoderFromFilename();
        void CreateDecoderFromStream(IStream stream, nint vendor, int cache, out BitmapDecoder decoder);
        void CreateDecoderFromFileHandle();
        void CreateComponentInfo();
        void CreateDecoder();
        void CreateEncoder(in Guid format, nint vendor, out BitmapEncoder encoder);
        void CreatePalette();
        void CreateFormatConverter(out FormatConverter converter);
    }

    [ComImport, Guid("9edde9e7-8dee-47ea-99df-e6faF2ed44bf"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface BitmapDecoder
    {
        void QueryCapability();
        void Initialize();
        void GetContainerFormat();
        void GetDecoderInfo();
        void CopyPalette();
        void GetMetadataQueryReader();
        void GetPreview();
        void GetColorContexts();
        void GetThumbnail();
        void GetFrameCount();
        void GetFrame(int index, out BitmapSource frame);
    }

    [ComImport, Guid("00000120-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface BitmapSource
    {
        void GetSize(out int width, out int height);
    }

    [ComImport, Guid("00000301-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface FormatConverter
    {
        void GetSize();
        void GetPixelFormat();
        void GetResolution();
        void CopyPalette();
        void CopyPixels(nint rect, int stride, int length,
            [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pixels);
        void Initialize(BitmapSource source, in Guid format, int dither, nint palette, double alphaThreshold, int paletteTranslate);
    }

    [ComImport, Guid("00000103-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface BitmapEncoder
    {
        void Initialize(IStream stream, int cache);
        void GetContainerFormat();
        void GetEncoderInfo();
        void SetColorContexts();
        void SetPalette();
        void SetThumbnail();
        void SetPreview();
        void CreateNewFrame(out FrameEncode frame, nint options);
        void Commit();
    }

    [ComImport, Guid("00000105-a8f2-4877-ba0a-fd2b6645fb94"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface FrameEncode
    {
        void Initialize(nint options);
        void SetSize(int width, int height);
        void SetResolution(double x, double y);
        void SetPixelFormat(ref Guid format);
        void SetColorContexts();
        void SetPalette();
        void SetThumbnail();
        void WritePixels(int lines, int stride, int length,
            [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 2)] byte[] pixels);
        void WriteSource();
        void Commit();
    }
}
