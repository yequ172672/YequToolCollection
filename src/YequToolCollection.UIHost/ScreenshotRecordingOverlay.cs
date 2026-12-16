using System.Diagnostics;
using System.Runtime.InteropServices;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

internal enum RecordingOverlayState { Countdown, Recording, Paused }

/// <summary>
/// Non-activating, click-through, capture-excluded Win32 layered frame drawn strictly outside
/// the target recording region so users see the recorded boundary without interfering with apps or captures.
/// </summary>
internal sealed class ScreenshotRecordingOverlay : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsExTopMost = 0x00000008;
    private const uint WsExTransparent = 0x00000020;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExNoActivate = 0x08000000;

    private const uint WmMouseActivate = 0x0021;
    private const uint WmNcHitTest = 0x0084;
    private const nint MaNoActivate = 3;
    private const nint HtTransparent = -1;

    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int SwHide = 0;
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoSendChanging = 0x0400;
    private const uint UlwAlpha = 0x00000002;
    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const uint DibRgbColors = 0;
    private const uint BiRgb = 0;
    private const int PaddingPx = 3;
    private const int BorderThicknessPx = 2;

    private static readonly nint HwndTopMost = new(-1);
    private static readonly string ClassName = "YequToolCollection.ScreenshotRecordingOverlay";
    private static readonly WndProcDelegate SharedWndProc = WndProc;
    private static ushort registeredAtom;

    private nint hwnd;
    private bool disposed;

    public void Show(PixelRect region, RecordingOverlayState state)
    {
        if (disposed) return;
        try
        {
            EnsureWindow();
            if (hwnd == 0) return;

            int x = region.X - PaddingPx;
            int y = region.Y - PaddingPx;
            int width = checked(region.Width + PaddingPx * 2);
            int height = checked(region.Height + PaddingPx * 2);

            RenderAndApply(x, y, width, height, state);
            SetWindowPos(hwnd, HwndTopMost, x, y, width, height, SwpNoActivate | SwpShowWindow | SwpNoSendChanging);
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Could not display recording overlay: {0}", error.Message);
        }
    }

    public void Hide()
    {
        if (hwnd != 0) ShowWindow(hwnd, SwHide);
    }

    private void EnsureWindow()
    {
        if (hwnd != 0) return;
        nint instance = GetModuleHandleW(null);
        if (registeredAtom == 0)
        {
            var wc = new WndClassEx
            {
                cbSize = (uint)Marshal.SizeOf<WndClassEx>(),
                lpfnWndProc = SharedWndProc,
                hInstance = instance,
                lpszClassName = ClassName
            };
            registeredAtom = RegisterClassExW(ref wc);
        }
        if (registeredAtom == 0) return;

        uint exStyle = WsExLayered | WsExTransparent | WsExTopMost | WsExToolWindow | WsExNoActivate;
        hwnd = CreateWindowExW(exStyle, ClassName, "", WsPopup, 0, 0, 1, 1, 0, 0, instance, 0);
        if (hwnd != 0)
        {
            SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        }
    }

    private void RenderAndApply(int x, int y, int width, int height, RecordingOverlayState state)
    {
        nint screenDc = GetDC(0);
        if (screenDc == 0) return;

        nint memoryDc = 0;
        nint dib = 0;
        nint oldBmp = 0;
        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == 0) return;

            var bmi = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                }
            };

            dib = CreateDIBSection(screenDc, ref bmi, DibRgbColors, out nint bits, 0, 0);
            if (dib == 0 || bits == 0) return;

            oldBmp = SelectObject(memoryDc, dib);
            PaintBorder(bits, width, height, state);

            var dst = new Point(x, y);
            var size = new Size(width, height);
            var src = new Point(0, 0);
            var blend = new BlendFunction
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };
            UpdateLayeredWindow(hwnd, 0, ref dst, ref size, memoryDc, ref src, 0, ref blend, UlwAlpha);
        }
        finally
        {
            if (memoryDc != 0 && oldBmp != 0) SelectObject(memoryDc, oldBmp);
            if (dib != 0) DeleteObject(dib);
            if (memoryDc != 0) DeleteDC(memoryDc);
            ReleaseDC(0, screenDc);
        }
    }

    private static void PaintBorder(nint bits, int width, int height, RecordingOverlayState state)
    {
        byte[] buffer = new byte[checked(width * height * 4)];
        (byte r, byte g, byte b, byte a, bool dashed) = state switch
        {
            RecordingOverlayState.Countdown => ((byte)245, (byte)158, (byte)11, (byte)235, true),
            RecordingOverlayState.Paused => ((byte)156, (byte)163, (byte)175, (byte)220, true),
            _ => ((byte)239, (byte)68, (byte)68, (byte)240, false)
        };

        // Premultiplied color values for outer border pixels [0..BorderThicknessPx-1]
        byte pb = (byte)(b * a / 255);
        byte pg = (byte)(g * a / 255);
        byte pr = (byte)(r * a / 255);

        // Dark 1px outer halo at edge for visibility on pure white/red backgrounds
        const byte haloA = 140;

        for (int py = 0; py < height; py++)
        {
            bool inTopBand = py < PaddingPx;
            bool inBottomBand = py >= height - PaddingPx;
            if (!inTopBand && !inBottomBand)
            {
                // Side borders only
                for (int px = 0; px < PaddingPx; px++)
                {
                    if (!dashed || ((py / 8) & 1) == 0)
                        WriteBorderPixel(buffer, py * width + px, px, BorderThicknessPx, pr, pg, pb, a, haloA);
                }
                for (int px = width - PaddingPx; px < width; px++)
                {
                    int distFromInner = width - 1 - px;
                    if (!dashed || ((py / 8) & 1) == 0)
                        WriteBorderPixel(buffer, py * width + px, distFromInner, BorderThicknessPx, pr, pg, pb, a, haloA);
                }
                continue;
            }

            int distY = inTopBand ? py : height - 1 - py;
            for (int px = 0; px < width; px++)
            {
                int distX = px < PaddingPx ? px : (px >= width - PaddingPx ? width - 1 - px : PaddingPx);
                int edgeDist = Math.Min(distX, distY);
                if (!dashed || (((px + py) / 8) & 1) == 0)
                    WriteBorderPixel(buffer, py * width + px, edgeDist, BorderThicknessPx, pr, pg, pb, a, haloA);
            }
        }

        Marshal.Copy(buffer, 0, bits, buffer.Length);
    }

    private static void WriteBorderPixel(byte[] buffer, int pixelIndex, int distFromOuter,
        int thickness, byte pr, byte pg, byte pb, byte a, byte haloA)
    {
        int offset = pixelIndex * 4;
        if (distFromOuter == 0)
        {
            // Outer 1px dark contrast halo
            buffer[offset] = 16;
            buffer[offset + 1] = 16;
            buffer[offset + 2] = 16;
            buffer[offset + 3] = haloA;
        }
        else if (distFromOuter <= thickness)
        {
            buffer[offset] = pb;
            buffer[offset + 1] = pg;
            buffer[offset + 2] = pr;
            buffer[offset + 3] = a;
        }
    }

    private static nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam) => msg switch
    {
        WmMouseActivate => MaNoActivate,
        WmNcHitTest => HtTransparent,
        _ => DefWindowProcW(hWnd, msg, wParam, lParam)
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (hwnd != 0)
        {
            DestroyWindow(hwnd);
            hwnd = 0;
        }
    }

    private delegate nint WndProcDelegate(nint hWnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClassEx
    {
        public uint cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point(int x, int y)
    {
        public int X = x;
        public int Y = y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size(int cx, int cy)
    {
        public int Width = cx;
        public int Height = cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader bmiHeader;
        public uint bmiColors;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern nint GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassExW(ref WndClassEx lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, nint parent, nint menu, nint instance, nint param);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint DefWindowProcW(nint hWnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint hWnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(nint hWnd, uint affinity);

    [DllImport("user32.dll")]
    private static extern bool UpdateLayeredWindow(nint hWnd, nint hdcDst, ref Point pptDst, ref Size psize,
        nint hdcSrc, ref Point pptSrc, uint crKey, ref BlendFunction pblend, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern nint GetDC(nint hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(nint hWnd, nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateCompatibleDC(nint hDC);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(nint hDC);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hDC, ref BitmapInfo pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern nint SelectObject(nint hDC, nint hGdiObj);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(nint hObject);
}
