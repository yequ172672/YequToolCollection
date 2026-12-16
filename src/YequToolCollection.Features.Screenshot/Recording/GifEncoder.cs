using System.Buffers.Binary;
using System.Text;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.Features.Screenshot.Recording;

/// <summary>
/// Pure-managed streaming GIF89a animated encoder with a fixed 256-color RGB+grayscale palette,
/// 4x4 ordered Bayer dithering, and zero-allocation LZW compression.
/// </summary>
public sealed class GifEncoder : IDisposable
{
    private const int PaletteSize = 256;
    private const int MinCodeSize = 8;
    private const int ClearCode = 256;
    private const int EndOfInfoCode = 257;
    private const int MaxCode = 4095;
    private const int HashSize = 16381; // Prime larger than 4096 for fast open-addressing LZW lookup

    private static readonly byte[] GlobalPalette = BuildPalette();
    private static readonly int[] PaletteR = ExtractChannel(0);
    private static readonly int[] PaletteG = ExtractChannel(1);
    private static readonly int[] PaletteB = ExtractChannel(2);
    private static readonly int[] Bayer4x4 =
    [
         0,  8,  2, 10,
        12,  4, 14,  6,
         3, 11,  1,  9,
        15,  7, 13,  5
    ];

    private readonly Stream output;
    private readonly int width;
    private readonly int height;
    private readonly byte[] indexedPixels;
    private readonly int[] hashKeys = new int[HashSize];
    private readonly int[] hashValues = new int[HashSize];
    private readonly byte[] subBlock = new byte[255];
    private int subBlockCount;
    private int bitBuffer;
    private int bitCount;
    private bool finished;
    private bool disposed;

    public GifEncoder(Stream output, int width, int height, int loopCount = 0)
    {
        ArgumentNullException.ThrowIfNull(output);
        if (!output.CanWrite) throw new ArgumentException("Stream must be writable.", nameof(output));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (width > ushort.MaxValue || height > ushort.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(width), "GIF dimensions cannot exceed 65535.");
        ArgumentOutOfRangeException.ThrowIfNegative(loopCount);

        this.output = output;
        this.width = width;
        this.height = height;
        indexedPixels = new byte[checked(width * height)];

        WriteHeader(loopCount);
    }

    public int Width => width;
    public int Height => height;

    public static BgraImage ResizeForGif(BgraImage source, int maxWidth)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxWidth);
        if (source.Width <= maxWidth) return source;

        int targetWidth = maxWidth;
        int targetHeight = Math.Max(1, (int)Math.Round((double)source.Height * targetWidth / source.Width));
        int targetStride = checked(targetWidth * 4);
        var pixels = new byte[checked(targetStride * targetHeight)];

        for (int y = 0; y < targetHeight; y++)
        {
            double sy = (y + 0.5) * source.Height / targetHeight - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, source.Height - 1);
            int y1 = Math.Clamp(y0 + 1, 0, source.Height - 1);
            double fy = Math.Clamp(sy - y0, 0, 1);

            for (int x = 0; x < targetWidth; x++)
            {
                double sx = (x + 0.5) * source.Width / targetWidth - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, source.Width - 1);
                int x1 = Math.Clamp(x0 + 1, 0, source.Width - 1);
                double fx = Math.Clamp(sx - x0, 0, 1);

                int p00 = y0 * source.Stride + x0 * 4;
                int p10 = y0 * source.Stride + x1 * 4;
                int p01 = y1 * source.Stride + x0 * 4;
                int p11 = y1 * source.Stride + x1 * 4;

                int dst = y * targetStride + x * 4;
                for (int c = 0; c < 3; c++)
                {
                    double top = source.Pixels[p00 + c] * (1 - fx) + source.Pixels[p10 + c] * fx;
                    double bot = source.Pixels[p01 + c] * (1 - fx) + source.Pixels[p11 + c] * fx;
                    pixels[dst + c] = (byte)Math.Clamp((int)Math.Round(top * (1 - fy) + bot * fy), 0, 255);
                }
                pixels[dst + 3] = 255;
            }
        }

        return new BgraImage(pixels, targetWidth, targetHeight, targetStride, source.DpiX, source.DpiY);
    }

    public void AddFrame(BgraImage frame, int delayCentiseconds)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (finished) throw new InvalidOperationException("GIF encoder has already finished.");
        ArgumentNullException.ThrowIfNull(frame);
        if (frame.Width != width || frame.Height != height)
            throw new ArgumentException($"Frame dimensions {frame.Width}x{frame.Height} do not match GIF dimensions {width}x{height}.", nameof(frame));

        QuantizeFrame(frame);

        ushort clampedDelay = (ushort)Math.Clamp(delayCentiseconds, 2, ushort.MaxValue);
        Span<byte> gce = [0x21, 0xF9, 0x04, 0x04, 0x00, 0x00, 0x00, 0x00]; // disposal method 1 (do not dispose)
        BinaryPrimitives.WriteUInt16LittleEndian(gce[4..6], clampedDelay);
        output.Write(gce);

        Span<byte> descriptor = [0x2C, 0, 0, 0, 0, 0, 0, 0, 0, 0x00];
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[5..7], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(descriptor[7..9], (ushort)height);
        output.Write(descriptor);

        WriteLzwImageData();
    }

    public void Finish()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (finished) return;
        output.WriteByte(0x3B);
        output.Flush();
        finished = true;
    }

    public void Dispose()
    {
        if (disposed) return;
        if (!finished)
        {
            try { Finish(); }
            catch { /* Best effort on dispose */ }
        }
        disposed = true;
    }

    private void WriteHeader(int loopCount)
    {
        output.Write("GIF89a"u8);

        Span<byte> lsd = stackalloc byte[7];
        BinaryPrimitives.WriteUInt16LittleEndian(lsd[0..2], (ushort)width);
        BinaryPrimitives.WriteUInt16LittleEndian(lsd[2..4], (ushort)height);
        lsd[4] = 0xF7; // Global color table present (1), color resolution 7 (8-bit), unsorted (0), size 7 (256 colors)
        lsd[5] = 0x00; // Background color index
        lsd[6] = 0x00; // Pixel aspect ratio
        output.Write(lsd);
        output.Write(GlobalPalette);

        // NETSCAPE2.0 looping extension
        output.Write([0x21, 0xFF, 0x0B]);
        output.Write(Encoding.ASCII.GetBytes("NETSCAPE2.0"));
        Span<byte> loopBlock = [0x03, 0x01, 0x00, 0x00, 0x00];
        BinaryPrimitives.WriteUInt16LittleEndian(loopBlock[2..4], (ushort)Math.Clamp(loopCount, 0, ushort.MaxValue));
        output.Write(loopBlock);
    }

    private void QuantizeFrame(BgraImage frame)
    {
        byte[] src = frame.Pixels;
        int stride = frame.Stride;
        int dst = 0;

        for (int y = 0; y < height; y++)
        {
            int row = y * stride;
            int bayerRow = (y & 3) * 4;
            for (int x = 0; x < width; x++)
            {
                int px = row + x * 4;
                int b = src[px];
                int g = src[px + 1];
                int r = src[px + 2];

                int bayer = Bayer4x4[bayerRow + (x & 3)] - 8; // -8..+7
                int dither = bayer * 3; // scale nicely for 51-step RGB cube

                int dr = Math.Clamp(r + dither, 0, 255);
                int dg = Math.Clamp(g + dither, 0, 255);
                int db = Math.Clamp(b + dither, 0, 255);

                int ri = (dr * 5 + 127) / 255;
                int gi = (dg * 5 + 127) / 255;
                int bi = (db * 5 + 127) / 255;
                int cubeIdx = (ri * 6 + gi) * 6 + bi;

                int maxC = Math.Max(r, Math.Max(g, b));
                int minC = Math.Min(r, Math.Min(g, b));
                if (maxC - minC <= 14)
                {
                    int gray = (r * 77 + g * 150 + b * 29) >> 8;
                    int dGray = Math.Clamp(gray + (bayer >> 1), 0, 255);
                    int grayStep = Math.Clamp((dGray * 41 + 127) / 255, 0, 41);
                    int grayIdx = grayStep switch
                    {
                        0 => 0,
                        41 => 215,
                        _ => 216 + (grayStep - 1)
                    };

                    int cubeDist = DistSq(r, g, b, PaletteR[cubeIdx], PaletteG[cubeIdx], PaletteB[cubeIdx]);
                    int grayDist = DistSq(r, g, b, PaletteR[grayIdx], PaletteG[grayIdx], PaletteB[grayIdx]);
                    indexedPixels[dst++] = (byte)(grayDist < cubeDist ? grayIdx : cubeIdx);
                }
                else
                {
                    indexedPixels[dst++] = (byte)cubeIdx;
                }
            }
        }
    }

    private static int DistSq(int r1, int g1, int b1, int r2, int g2, int b2)
    {
        int dr = r1 - r2;
        int dg = g1 - g2;
        int db = b1 - b2;
        return dr * dr + dg * dg + db * db;
    }

    private void WriteLzwImageData()
    {
        output.WriteByte(MinCodeSize);
        subBlockCount = 0;
        bitBuffer = 0;
        bitCount = 0;

        int codeSize = MinCodeSize + 1;
        int nextCode = EndOfInfoCode + 1;
        Array.Fill(hashKeys, -1);

        EmitCode(ClearCode, codeSize);

        int prefix = indexedPixels[0];
        for (int i = 1; i < indexedPixels.Length; i++)
        {
            byte symbol = indexedPixels[i];
            int key = (prefix << 8) | symbol;
            int slot = (int)((uint)key * 2654435761u % HashSize);

            while (hashKeys[slot] != -1 && hashKeys[slot] != key)
            {
                slot++;
                if (slot == HashSize) slot = 0;
            }

            if (hashKeys[slot] == key)
            {
                prefix = hashValues[slot];
            }
            else
            {
                EmitCode(prefix, codeSize);

                if (nextCode <= MaxCode)
                {
                    hashKeys[slot] = key;
                    hashValues[slot] = nextCode;
                    nextCode++;
                    if (nextCode == (1 << codeSize) && codeSize < 12)
                        codeSize++;
                }
                else
                {
                    EmitCode(ClearCode, codeSize);
                    Array.Fill(hashKeys, -1);
                    codeSize = MinCodeSize + 1;
                    nextCode = EndOfInfoCode + 1;
                }

                prefix = symbol;
            }
        }

        EmitCode(prefix, codeSize);
        EmitCode(EndOfInfoCode, codeSize);
        FlushBitsAndSubBlocks();
        output.WriteByte(0x00); // Block terminator
    }

    private void EmitCode(int code, int codeSize)
    {
        bitBuffer |= code << bitCount;
        bitCount += codeSize;

        while (bitCount >= 8)
        {
            subBlock[subBlockCount++] = (byte)(bitBuffer & 0xFF);
            bitBuffer >>= 8;
            bitCount -= 8;

            if (subBlockCount == subBlock.Length)
                FlushSubBlock();
        }
    }

    private void FlushBitsAndSubBlocks()
    {
        if (bitCount > 0)
        {
            subBlock[subBlockCount++] = (byte)(bitBuffer & 0xFF);
            bitBuffer = 0;
            bitCount = 0;
        }
        FlushSubBlock();
    }

    private void FlushSubBlock()
    {
        if (subBlockCount == 0) return;
        output.WriteByte((byte)subBlockCount);
        output.Write(subBlock, 0, subBlockCount);
        subBlockCount = 0;
    }

    private static byte[] BuildPalette()
    {
        var table = new byte[PaletteSize * 3];
        int pos = 0;

        for (int r = 0; r < 6; r++)
        {
            for (int g = 0; g < 6; g++)
            {
                for (int b = 0; b < 6; b++)
                {
                    table[pos++] = (byte)(r * 51);
                    table[pos++] = (byte)(g * 51);
                    table[pos++] = (byte)(b * 51);
                }
            }
        }

        for (int k = 1; k <= 40; k++)
        {
            byte shade = (byte)Math.Round(k * 255.0 / 41.0);
            table[pos++] = shade;
            table[pos++] = shade;
            table[pos++] = shade;
        }

        return table;
    }

    private static int[] ExtractChannel(int offset)
    {
        var values = new int[PaletteSize];
        for (int i = 0; i < PaletteSize; i++)
            values[i] = GlobalPalette[i * 3 + offset];
        return values;
    }
}
