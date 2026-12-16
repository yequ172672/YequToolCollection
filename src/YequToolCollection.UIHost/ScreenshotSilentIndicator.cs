using Microsoft.UI.Dispatching;
using System.Diagnostics;
using System.Runtime.InteropServices;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

/// <summary>
/// Non-activating, click-through, capture-excluded Win32 layered badge shown in the corner
/// of the captured monitor so fullscreen games and videos are never interrupted.
/// </summary>
internal sealed class ScreenshotSilentIndicator : IDisposable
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

    private static readonly nint HwndTopMost = new(-1);
    private static readonly string ClassName = "YequToolCollection.ScreenshotSilentIndicator";
    private static readonly WndProcDelegate SharedWndProc = WndProc;
    private static ushort registeredAtom;

    private const double FadeInMs = 120;
    private const double HoldMs = 800;
    private const double FadeOutMs = 320;
    private const double TotalMs = FadeInMs + HoldMs + FadeOutMs;

    private enum BadgeKind { Success, Error, Recording }

    private nint hwnd;
    private nint memoryDc;
    private nint dibBitmap;
    private nint previousBitmap;
    private int cachedSize;
    private BadgeKind? cachedKind;
    private DispatcherQueueTimer? timer;
    private long startedAt;
    private Point currentPosition;
    private Size currentSize;
    private bool recordingMode;
    private bool recordingActive;
    private PixelRect recordingBounds;
    private double recordingDpi;
    private bool disposed;

    public void Show(PixelRect monitorBounds, double dpi, bool success) =>
        ShowCore(monitorBounds, dpi, success ? BadgeKind.Success : BadgeKind.Error, continuous: false);

    public void ShowRecording(PixelRect monitorBounds, double dpi)
    {
        recordingActive = true;
        recordingBounds = monitorBounds;
        recordingDpi = dpi;
        ShowCore(monitorBounds, dpi, BadgeKind.Recording, continuous: true);
    }

    public void HideRecording()
    {
        recordingActive = false;
        if (recordingMode)
        {
            recordingMode = false;
            timer?.Stop();
            if (hwnd != 0) ShowWindow(hwnd, SwHide);
        }
    }

    public void Hide()
    {
        recordingActive = false;
        recordingMode = false;
        timer?.Stop();
        if (hwnd != 0) ShowWindow(hwnd, SwHide);
    }

    private void ShowCore(PixelRect monitorBounds, double dpi, BadgeKind kind, bool continuous)
    {
        if (disposed) return;
        try
        {
            EnsureWindow();
            if (hwnd == 0) return;

            double scale = Math.Clamp(dpi > 0 ? dpi / 96.0 : 1.0, 1.0, 4.0);
            int size = Math.Max(20, (int)Math.Round(28 * scale));
            int margin = Math.Max(12, (int)Math.Round(20 * scale));
            int x = monitorBounds.X + Math.Max(0, monitorBounds.Width - size - margin);
            int y = monitorBounds.Y + margin;

            EnsureBitmap(size, kind);
            if (memoryDc == 0 || dibBitmap == 0) return;

            recordingMode = continuous;
            currentPosition = new(x, y);
            currentSize = new(size, size);
            startedAt = Stopwatch.GetTimestamp();

            if (!SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture))
            {
                Trace.TraceWarning("Could not apply WDA_EXCLUDEFROMCAPTURE to indicator window.");
                if (kind == BadgeKind.Recording)
                {
                    recordingActive = false;
                    recordingMode = false;
                    timer?.Stop();
                    ShowWindow(hwnd, SwHide);
                    return;
                }
            }
            ApplyFrame(alpha: continuous ? (byte)220 : (byte)32);
            SetWindowPos(hwnd, HwndTopMost, x, y, size, size, SwpNoActivate | SwpShowWindow | SwpNoSendChanging);

            if (timer is null)
            {
                timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
                timer.Interval = TimeSpan.FromMilliseconds(16);
                timer.IsRepeating = true;
                timer.Tick += OnTick;
            }
            timer.Start();
        }
        catch (Exception error)
        {
            Trace.TraceWarning("Could not display silent screenshot indicator: {0}", error.Message);
        }
    }

    private void OnTick(DispatcherQueueTimer sender, object args)
    {
        if (disposed || hwnd == 0)
        {
            sender.Stop();
            return;
        }

        double elapsedMs = Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        if (recordingMode)
        {
            double pulse = 0.5 + 0.5 * Math.Sin(elapsedMs * 0.0038);
            byte recAlpha = (byte)Math.Clamp((int)Math.Round(150.0 + 105.0 * pulse), 0, 255);
            ApplyFrame(recAlpha);
            return;
        }

        if (elapsedMs >= TotalMs)
        {
            if (recordingActive)
            {
                ShowCore(recordingBounds, recordingDpi, BadgeKind.Recording, continuous: true);
                return;
            }
            sender.Stop();
            ShowWindow(hwnd, SwHide);
            return;
        }

        double opacity;
        if (elapsedMs < FadeInMs)
        {
            double t = elapsedMs / FadeInMs;
            opacity = 1.0 - Math.Pow(1.0 - t, 3);
        }
        else if (elapsedMs < FadeInMs + HoldMs)
        {
            opacity = 1.0;
        }
        else
        {
            double t = (elapsedMs - FadeInMs - HoldMs) / FadeOutMs;
            opacity = 1.0 - t * t;
        }

        byte alpha = (byte)Math.Clamp((int)Math.Round(opacity * 255.0), 0, 255);
        ApplyFrame(alpha);
    }

    private void ApplyFrame(byte alpha)
    {
        var sourceOrigin = new Point(0, 0);
        var blend = new BlendFunction
        {
            BlendOp = AcSrcOver,
            BlendFlags = 0,
            SourceConstantAlpha = alpha,
            AlphaFormat = AcSrcAlpha
        };
        var pos = currentPosition;
        var size = currentSize;
        UpdateLayeredWindow(hwnd, 0, ref pos, ref size, memoryDc, ref sourceOrigin, 0, ref blend, UlwAlpha);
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
            // Keep the indicator out of consecutive rapid-fire screenshots.
            SetWindowDisplayAffinity(hwnd, WdaExcludeFromCapture);
        }
    }

    private void EnsureBitmap(int size, BadgeKind kind)
    {
        if (dibBitmap != 0 && cachedSize == size && cachedKind == kind)
            return;

        ReleaseBitmap();

        nint screenDc = GetDC(0);
        if (screenDc == 0) return;
        try
        {
            memoryDc = CreateCompatibleDC(screenDc);
            if (memoryDc == 0) return;

            var bmi = new BitmapInfo
            {
                bmiHeader = new BitmapInfoHeader
                {
                    biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                    biWidth = size,
                    biHeight = -size, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb
                }
            };

            dibBitmap = CreateDIBSection(screenDc, ref bmi, DibRgbColors, out nint bits, 0, 0);
            if (dibBitmap == 0 || bits == 0)
            {
                ReleaseBitmap();
                return;
            }

            previousBitmap = SelectObject(memoryDc, dibBitmap);
            RenderBadge(bits, size, kind);
            cachedSize = size;
            cachedKind = kind;
        }
        finally
        {
            ReleaseDC(0, screenDc);
        }
    }

    private static void RenderBadge(nint bits, int size, BadgeKind kind)
    {
        byte[] buffer = new byte[size * size * 4];
        double center = (size - 1) * 0.5;
        double outerRadius = size * 0.44;
        double ringThickness = Math.Max(1.0, size * 0.045);
        double dotRadius = size * 0.20;
        double glowRadius = size * 0.34;

        // Premultiplied BGRA composition for crisp anti-aliased rendering on any dark or light game frame.
        // Recording and success badges both render green; only error renders red.
        bool isGreen = kind is BadgeKind.Success or BadgeKind.Recording;
        (double dr, double dg, double db) = isGreen ? (34.0, 211.0, 102.0) : (239.0, 68.0, 68.0);
        (double hr, double hg, double hb) = isGreen ? (134.0, 239.0, 172.0) : (252.0, 165.0, 165.0);

        for (int y = 0; y < size; y++)
        {
            double dy = y - center;
            for (int x = 0; x < size; x++)
            {
                double dx = x - center;
                double dist = Math.Sqrt(dx * dx + dy * dy);

                // Dark translucent pill background
                double bgCov = SmoothStep(outerRadius + 0.75, outerRadius - 0.75, dist);
                double r = 20.0, g = 22.0, b = 26.0, a = bgCov * 0.74;

                // Subtle rim highlight so the badge remains legible over pure-black scenes
                double rimDist = Math.Abs(dist - (outerRadius - ringThickness * 0.5));
                double rimCov = SmoothStep(ringThickness * 0.85, 0.0, rimDist) * bgCov * 0.22;
                CompositeOver(ref r, ref g, ref b, ref a, 255.0, 255.0, 255.0, rimCov);

                // Soft colored halo inside the badge
                if (dist < glowRadius)
                {
                    double halo = Math.Pow(1.0 - dist / glowRadius, 2.0) * 0.34 * bgCov;
                    CompositeOver(ref r, ref g, ref b, ref a, dr, dg, db, halo);
                }

                // Crisp status dot with subtle top-left specular highlight
                double dotCov = SmoothStep(dotRadius + 0.65, dotRadius - 0.65, dist);
                if (dotCov > 0)
                {
                    double specDist = Math.Sqrt(Math.Pow(dx + dotRadius * 0.28, 2) + Math.Pow(dy + dotRadius * 0.28, 2));
                    double spec = SmoothStep(dotRadius * 0.85, 0.0, specDist) * 0.45;
                    double cr = dr + (hr - dr) * spec;
                    double cg = dg + (hg - dg) * spec;
                    double cb = db + (hb - db) * spec;
                    CompositeOver(ref r, ref g, ref b, ref a, cr, cg, cb, dotCov);
                }

                int offset = (y * size + x) * 4;
                buffer[offset] = (byte)Math.Clamp((int)Math.Round(b * a), 0, 255);
                buffer[offset + 1] = (byte)Math.Clamp((int)Math.Round(g * a), 0, 255);
                buffer[offset + 2] = (byte)Math.Clamp((int)Math.Round(r * a), 0, 255);
                buffer[offset + 3] = (byte)Math.Clamp((int)Math.Round(a * 255.0), 0, 255);
            }
        }

        Marshal.Copy(buffer, 0, bits, buffer.Length);
    }

    private static void CompositeOver(ref double dr, ref double dg, ref double db, ref double da,
        double sr, double sg, double sb, double sa)
    {
        if (sa <= 0) return;
        double outA = sa + da * (1.0 - sa);
        if (outA <= 0) return;
        dr = (sr * sa + dr * da * (1.0 - sa)) / outA;
        dg = (sg * sa + dg * da * (1.0 - sa)) / outA;
        db = (sb * sa + db * da * (1.0 - sa)) / outA;
        da = outA;
    }

    private static double SmoothStep(double edge0, double edge1, double x)
    {
        double t = Math.Clamp((x - edge0) / (edge1 - edge0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    private static nint WndProc(nint hWnd, uint msg, nuint wParam, nint lParam) => msg switch
    {
        WmMouseActivate => MaNoActivate,
        WmNcHitTest => HtTransparent,
        _ => DefWindowProcW(hWnd, msg, wParam, lParam)
    };

    private void ReleaseBitmap()
    {
        if (memoryDc != 0 && previousBitmap != 0)
        {
            SelectObject(memoryDc, previousBitmap);
            previousBitmap = 0;
        }
        if (dibBitmap != 0)
        {
            DeleteObject(dibBitmap);
            dibBitmap = 0;
        }
        if (memoryDc != 0)
        {
            DeleteDC(memoryDc);
            memoryDc = 0;
        }
        cachedSize = 0;
        cachedKind = null;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (timer is not null)
        {
            timer.Stop();
            timer.Tick -= OnTick;
            timer = null;
        }
        ReleaseBitmap();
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
