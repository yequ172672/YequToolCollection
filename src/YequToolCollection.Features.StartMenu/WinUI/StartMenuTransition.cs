using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Windows.Graphics;
using Windows.UI.ViewManagement;
using YequToolCollection.Features.StartMenu.Windowing;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.WinUI;

internal sealed class StartMenuTransition
{
    private readonly Window window;
    private readonly nint source, overlay;
    private readonly DispatcherQueueTimer timer;
    private readonly Stopwatch clock = new();
    private nint thumbnail;
    private PixelRect button, target, canvas;
    private double progress, from, duration;
    public bool Closing { get; private set; }
    public bool AtRest { get; private set; }
    public event Action? Revealed;

    public StartMenuTransition(Window window)
    {
        this.window = window;
        source = WinRT.Interop.WindowNative.GetWindowHandle(window);
        // A composition-only popup has no redirection bitmap, client paint or
        // nonclient frame. Its only visible pixels come from the DWM thumbnail.
        const uint noRedirect = 0x00200000, noActivate = 0x08000000, tool = 0x80, transparent = 0x20;
        overlay = CreateWindowExW(noRedirect | noActivate | tool | transparent,
            "STATIC", "", 0x80000000, 0, 0, 1, 1, 0, 0, 0, 0);
        if (overlay == 0) throw new Win32Exception();
        Attribute(source, 3, 1);
        Attribute(overlay, 3, 1);
        Attribute(overlay, 2, 1);
        Attribute(overlay, 33, 1);
        Attribute(overlay, 34, -2);
        timer = window.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(16);
        timer.Tick += (_, _) => Tick();
    }

    public void Prepare(PixelRect startButton, RectInt32 bounds)
    {
        button = startButton;
        target = new(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height);
        progress = 0;
        // Keep a full-resolution live source on the target monitor while DWM
        // excludes the interactive HWND from the desktop.
        Attribute(source, 13, 1); // DWMWA_CLOAK
        window.AppWindow.MoveAndResize(new(target.Left, target.Top, target.Width, target.Height));
    }

    public void Show() => Start(false);

    private void BeginPreview()
    {
        // The invisible resize margins belong to the real HWND. Place the
        // client-only thumbnail over the actual client area at the handoff.
        Point origin = default;
        if (GetClientRect(source, out var client) && ClientToScreen(source, ref origin))
            target = new(origin.X, origin.Y, origin.X + client.Width, origin.Y + client.Height);
        canvas = new(Math.Min(target.Left, button.Left), Math.Min(target.Top, button.Top),
            Math.Max(target.Right, button.Right), Math.Max(target.Bottom, button.Bottom));
        Marshal.ThrowExceptionForHR(DwmRegisterThumbnail(overlay, source, out thumbnail));
        if (!Render() || !SetWindowPos(overlay, -1, canvas.Left, canvas.Top, canvas.Width, canvas.Height, 0x50))
            throw new InvalidOperationException("Could not display the Start Menu transition.");
    }

    public void Hide()
    {
        if (AtRest)
        {
            var p = window.AppWindow.Position;
            var s = window.AppWindow.Size;
            target = new(p.X, p.Y, p.X + s.Width, p.Y + s.Height);
            AtRest = false;
        }
        Start(true);
    }

    public void Stop()
    {
        timer.Stop();
        EndPreview();
        DestroyWindow(overlay);
    }

    private void EndPreview()
    {
        ShowWindow(overlay, 0);
        if (thumbnail != 0) DwmUnregisterThumbnail(thumbnail);
        thumbnail = 0;
    }

    private void Start(bool closing)
    {
        timer.Stop();
        Closing = closing;
        from = progress;
        duration = closing ? 150 * progress : 250 * (1 - progress);
        if (!new UISettings().AnimationsEnabled || duration < 1)
        {
            Finish();
            return;
        }
        if (thumbnail == 0)
        {
            try
            {
                BeginPreview();
                Attribute(source, 13, 1);
            }
            catch (Exception error) when (error is COMException or InvalidOperationException or ArgumentException)
            {
                DiagnosticLog.Write($"Start Menu transition unavailable: {error.Message}");
                Finish();
                return;
            }
        }
        clock.Restart();
        timer.Start();
    }

    private void Tick()
    {
        double elapsed = clock.Elapsed.TotalMilliseconds / duration;
        if (elapsed >= 1)
        {
            Finish();
            return;
        }
        // TileStart's entrance spline has x=t^3. Ease the return to rest at
        // the button so the last display interval covers only a small distance.
        double t = Closing ? 1 - elapsed : Math.Cbrt(elapsed);
        double eased = t * t * (3 - 2 * t);
        progress = Closing ? from * eased : from + (1 - from) * eased;
        if (!Render()) Finish();
    }

    private bool Render()
    {
        var r = StartWindowPlacement.TransitionBounds(target, button, progress);
        var frame = new ThumbnailProperties
        {
            Flags = 0x1D, // destination, opacity, visible, source client area only
            Destination = new(r.Left - canvas.Left, r.Top - canvas.Top, r.Right - canvas.Left, r.Bottom - canvas.Top),
            Visible = 1, ClientOnly = 1, Opacity = (byte)Math.Round(255 * progress)
        };
        return DwmUpdateThumbnailProperties(thumbnail, ref frame) >= 0;
    }

    private void Finish()
    {
        timer.Stop();
        progress = Closing ? 0 : 1;
        if (Closing) window.AppWindow.Hide();
        else AtRest = true;
        Attribute(source, 13, 0);
        EndPreview();
        if (!Closing) Revealed?.Invoke();
    }

    public void SetRestCorners(bool rounded) => Attribute(source, 33, rounded ? 2 : 1);

    [StructLayout(LayoutKind.Sequential)]
    private struct ThumbnailProperties
    {
        public uint Flags;
        public PixelRect Destination, Source;
        public byte Opacity;
        public int Visible, ClientOnly;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point { public int X, Y; }

    [DllImport("user32.dll")] private static extern bool GetClientRect(nint hwnd, out PixelRect client);
    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref Point origin);

    private static void Attribute(nint window, uint attribute, int value) =>
        DwmSetWindowAttribute(window, attribute, ref value, sizeof(int));

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hwnd, uint attribute, ref int value, int size);
    [DllImport("dwmapi.dll")] private static extern int DwmRegisterThumbnail(nint dest, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUnregisterThumbnail(nint thumbnail);
    [DllImport("dwmapi.dll")] private static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref ThumbnailProperties properties);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(uint exStyle, string className, string name, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint data);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
}
