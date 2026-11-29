using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class Win32ClipboardCodecs
{
    private const int MaxFiles = 4096;
    private const int MaxPixels = 32 * 1024 * 1024;

    internal static string[] ReadDropFiles(nint handle)
    {
        uint count = DragQueryFile(handle, uint.MaxValue, null, 0);
        if (count is 0 or > MaxFiles)
            return [];
        var paths = new string[count];
        for (uint index = 0; index < count; index++)
        {
            uint length = DragQueryFile(handle, index, null, 0);
            if (length is 0 or > 32767)
                return [];
            var path = new StringBuilder((int)length + 1);
            if (DragQueryFile(handle, index, path, length + 1) != length)
                return [];
            paths[index] = path.ToString();
        }
        return paths;
    }

    internal static byte[] EncodeDropFiles(IReadOnlyList<string> paths)
    {
        if (paths.Count is 0 or > MaxFiles || paths.Any(path => path.Length is 0 or > 32767 || path.Contains('\0')))
            throw new ArgumentException("Invalid file drop paths.", nameof(paths));
        const int headerSize = 20;
        string list = string.Join('\0', paths) + "\0\0";
        var data = new byte[headerSize + Encoding.Unicode.GetByteCount(list)];
        BinaryPrimitives.WriteUInt32LittleEndian(data, headerSize);
        BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), 1); // DROPFILES.fWide
        Encoding.Unicode.GetBytes(list, data.AsSpan(headerSize));
        return data;
    }

    internal static string DecodeText(ReadOnlySpan<byte> bytes)
    {
        int end = 0;
        while (end + 1 < bytes.Length && (bytes[end] != 0 || bytes[end + 1] != 0))
            end += 2;
        return Encoding.Unicode.GetString(bytes[..end]);
    }

    internal static string? ReadRtfText(byte[] rtf)
    {
        if (!rtf.AsSpan().StartsWith(@"{\rtf"u8))
            return null;
        try
        {
            var document = new FlowDocument();
            var range = new TextRange(document.ContentStart, document.ContentEnd);
            using var stream = new MemoryStream(rtf, writable: false);
            range.Load(stream, DataFormats.Rtf);
            string text = range.Text;
            return text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text;
        }
        catch (Exception error) when (error is ArgumentException or FormatException or InvalidOperationException or IOException)
        {
            return null;
        }
    }

    internal static byte[]? DibToPng(ReadOnlySpan<byte> dib)
    {
        if (dib.Length < 40)
            return null;
        uint header = U32(dib, 0);
        int width = (int)U32(dib, 4);
        int signedHeight = (int)U32(dib, 8);
        if (header < 40 || header > dib.Length || width <= 0 || signedHeight == int.MinValue ||
            !ValidDimensions(width, Math.Abs(signedHeight)) || BinaryPrimitives.ReadUInt16LittleEndian(dib[12..]) != 1)
            return null;
        int height = Math.Abs(signedHeight);
        int bits = BinaryPrimitives.ReadUInt16LittleEndian(dib[14..]);
        uint compression = U32(dib, 16);
        if (bits is not (1 or 4 or 8 or 16 or 24 or 32) || compression is not (0 or 3 or 6) ||
            (bits <= 8 && compression != 0))
            return null;

        int paletteOffset = (int)header;
        uint red = bits == 16 ? 0x7C00u : 0x00FF0000u;
        uint green = bits == 16 ? 0x03E0u : 0x0000FF00u;
        uint blue = bits == 16 ? 0x001Fu : 0x000000FFu;
        bool guessAlpha = bits == 32 && compression == 0;
        uint alpha = guessAlpha ? 0xFF000000u : 0;
        if (compression != 0)
        {
            bool hasAlpha = compression == 6 || header >= 56;
            if (header is > 40 and < 52 || (hasAlpha ? 56 : 52) > dib.Length)
                return null;
            red = U32(dib, 40);
            green = U32(dib, 44);
            blue = U32(dib, 48);
            alpha = hasAlpha ? U32(dib, 52) : 0;
            if (header == 40)
                paletteOffset += hasAlpha ? 16 : 12;
            if (red == 0 || green == 0 || blue == 0)
                return null;
            if (header > 40 && dib.Length - paletteOffset >= 12 && U32(dib, paletteOffset) == red &&
                U32(dib, paletteOffset + 4) == green && U32(dib, paletteOffset + 8) == blue)
                paletteOffset += alpha != 0 && dib.Length - paletteOffset >= 16 &&
                    U32(dib, paletteOffset + 12) == alpha ? 16 : 12;
        }

        uint palette = U32(dib, 32);
        if (bits <= 8)
        {
            uint max = 1u << bits;
            if (palette > max)
                return null;
            palette = palette == 0 ? max : palette;
        }
        long start = paletteOffset + palette * 4L;
        if (header >= 124)
        {
            uint profile = U32(dib, 112), size = U32(dib, 116);
            if (size != 0 && profile == start)
                start += size;
        }

        int stride = (width * bits + 31) / 32 * 4;
        uint declared = U32(dib, 20);
        if (declared != 0 && declared % height == 0 && declared / height >= stride &&
            declared / height <= stride + 4096 && start + declared <= dib.Length)
            stride = (int)(declared / height);
        if (start + (long)stride * height > dib.Length)
            return null;

        var pixels = new byte[width * height * 4];
        bool seenAlpha = false;
        for (int y = 0; y < height; y++)
        {
            int sourceY = signedHeight > 0 ? height - y - 1 : y;
            var row = dib.Slice((int)start + sourceY * stride, stride);
            for (int x = 0; x < width; x++)
            {
                int output = (y * width + x) * 4;
                if (bits <= 8)
                {
                    int bit = x * bits;
                    int color = (row[bit / 8] >> (8 - bits - bit % 8)) & ((1 << bits) - 1);
                    if (color >= palette)
                        return null;
                    dib.Slice(paletteOffset + color * 4, 3).CopyTo(pixels.AsSpan(output));
                    pixels[output + 3] = 255;
                    continue;
                }
                int offset = x * (bits / 8);
                uint pixel = bits switch
                {
                    16 => BinaryPrimitives.ReadUInt16LittleEndian(row[offset..]),
                    24 => (uint)(row[offset] | row[offset + 1] << 8 | row[offset + 2] << 16),
                    _ => U32(row, offset)
                };
                pixels[output] = Component(pixel, blue);
                pixels[output + 1] = Component(pixel, green);
                pixels[output + 2] = Component(pixel, red);
                pixels[output + 3] = alpha == 0 ? (byte)255 : Component(pixel, alpha);
                seenAlpha |= pixels[output + 3] != 0;
            }
        }
        if (guessAlpha && !seenAlpha)
        {
            for (int i = 3; i < pixels.Length; i += 4)
                pixels[i] = 255;
        }

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.Length <= ClipboardImages.MaximumBytes ? stream.ToArray() : null;
    }

    internal static (byte[] Dib, byte[] DibV5)? EncodeDibs(ReadOnlyMemory<byte> encoded, string extension)
    {
        // WIC can allocate decoding buffers when loading an image frame. Bound dimensions
        // from the encoded headers before passing the payload to a decoder.
        if (!ValidEncodedDimensions(encoded.Span, extension))
            return null;
        try
        {
            using var stream = new MemoryStream(encoded.ToArray(), writable: false);
            var decoder = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnDemand);
            var frame = decoder.Frames[0];
            int width = frame.PixelWidth, height = frame.PixelHeight;
            if (!ValidDimensions(width, height))
                return null;
            var converted = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
            int stride = width * 4, size = stride * height;
            if (size > ClipboardImages.MaximumBytes - 124)
                return null;
            var dib = new byte[40 + size];
            var v5 = new byte[124 + size];
            WriteHeader(dib, 40, width, height, size, 0);
            WriteHeader(v5, 124, width, -height, size, 3);
            Put(v5, 40, 0x00FF0000);
            Put(v5, 44, 0x0000FF00);
            Put(v5, 48, 0x000000FF);
            Put(v5, 52, 0xFF000000);
            Put(v5, 56, 0x73524742); // LCS_sRGB
            Put(v5, 108, 4); // LCS_GM_IMAGES
            converted.CopyPixels(v5, stride, 124);
            for (int y = 0; y < height; y++)
                v5.AsSpan(124 + stride * y, stride).CopyTo(dib.AsSpan(40 + stride * (height - 1 - y)));
            for (int i = 43; i < dib.Length; i += 4)
                dib[i] = 0; // BI_RGB's high byte is reserved.
            return (dib, v5);
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or NotSupportedException or
            IOException or FormatException or COMException)
        {
            return null;
        }
    }

    internal static bool ValidEncodedDimensions(ReadOnlySpan<byte> bytes, string extension)
    {
        return extension switch
        {
            "png" => bytes.Length >= 24 && ValidDimensions(BinaryPrimitives.ReadInt32BigEndian(bytes[16..]),
                BinaryPrimitives.ReadInt32BigEndian(bytes[20..])),
            "gif" => bytes.Length >= 10 && ValidDimensions(BinaryPrimitives.ReadUInt16LittleEndian(bytes[6..]),
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[8..])),
            "bmp" when bytes.Length >= 26 && U32(bytes, 14) >= 40 =>
                ValidDimensions((int)U32(bytes, 18), (int)U32(bytes, 22) is int height && height != int.MinValue
                    ? Math.Abs(height) : 0),
            "bmp" when bytes.Length >= 22 && U32(bytes, 14) == 12 =>
                ValidDimensions(BinaryPrimitives.ReadUInt16LittleEndian(bytes[18..]), BinaryPrimitives.ReadUInt16LittleEndian(bytes[20..])),
            "jpg" => ValidJpegDimensions(bytes),
            "webp" => ValidWebpDimensions(bytes),
            _ => false
        };
    }

    private static bool ValidWebpDimensions(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 25)
            return false;
        ReadOnlySpan<byte> chunk = bytes[12..16];
        if (chunk.SequenceEqual("VP8 "u8) && bytes.Length >= 30 && bytes[23..26].SequenceEqual(new byte[] { 0x9D, 0x01, 0x2A }))
            return ValidDimensions(BinaryPrimitives.ReadUInt16LittleEndian(bytes[26..]) & 0x3FFF,
                BinaryPrimitives.ReadUInt16LittleEndian(bytes[28..]) & 0x3FFF);
        if (chunk.SequenceEqual("VP8L"u8) && bytes[20] == 0x2F)
        {
            uint size = U32(bytes, 21);
            return ValidDimensions(1 + (int)(size & 0x3FFF), 1 + (int)(size >> 14 & 0x3FFF));
        }
        return chunk.SequenceEqual("VP8X"u8) && bytes.Length >= 30 &&
            ValidDimensions(1 + (int)(U32(bytes, 24) & 0xFFFFFF), 1 + (bytes[27] | bytes[28] << 8 | bytes[29] << 16));
    }

    private static bool ValidJpegDimensions(ReadOnlySpan<byte> bytes)
    {
        for (int cursor = 2; cursor + 4 <= bytes.Length && bytes[cursor++] == 255;)
        {
            while (cursor < bytes.Length && bytes[cursor] == 255)
                cursor++;
            if (cursor + 2 >= bytes.Length)
                return false;
            byte marker = bytes[cursor++];
            int length = BinaryPrimitives.ReadUInt16BigEndian(bytes[cursor..]);
            if (marker is 0xDA or 0xD9 || length < 2 || length > bytes.Length - cursor)
                return false;
            if (marker is >= 0xC0 and <= 0xCF and not (0xC4 or 0xC8 or 0xCC))
                return length >= 7 && ValidDimensions(BinaryPrimitives.ReadUInt16BigEndian(bytes[(cursor + 5)..]),
                    BinaryPrimitives.ReadUInt16BigEndian(bytes[(cursor + 3)..]));
            cursor += length;
        }
        return false;
    }

    private static bool ValidDimensions(int width, int height) =>
        width is > 0 and <= 32768 && height is > 0 and <= 32768 && (long)width * height <= MaxPixels;

    private static uint U32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
    private static void Put(Span<byte> bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes[offset..], value);
    private static void WriteHeader(Span<byte> bytes, uint size, int width, int height, int pixels, uint compression)
    {
        Put(bytes, 0, size);
        Put(bytes, 4, (uint)width);
        Put(bytes, 8, unchecked((uint)height));
        Put(bytes, 12, 1 | 32u << 16);
        Put(bytes, 16, compression);
        Put(bytes, 20, (uint)pixels);
    }

    private static byte Component(uint pixel, uint mask)
    {
        int shift = BitOperations.TrailingZeroCount(mask);
        uint maximum = mask >> shift;
        return (byte)((((ulong)((pixel & mask) >> shift) * 255) + maximum / 2) / maximum);
    }

    [DllImport("shell32.dll", EntryPoint = "DragQueryFileW", CharSet = CharSet.Unicode)]
    private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? result, uint size);
}
