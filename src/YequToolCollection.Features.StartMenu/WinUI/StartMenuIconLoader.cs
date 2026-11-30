using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.ApplicationModel;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Icons;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.Utilities;

namespace YequToolCollection.Features.StartMenu.WinUI;

internal static class StartMenuIconLoader
{
    private const string AppsFolder = @"shell:AppsFolder\";
    // Rows are virtualized. Keep decoded row icons for the lifetime of their catalog entries.
    private static readonly ConditionalWeakTable<AppEntry, BitmapImage> AppIcons = new();
    private static readonly ConditionalWeakTable<BitmapImage, Task> Loads = new();
    private static readonly Dictionary<string, WeakReference<BitmapImage>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static int additions;
    private static readonly ConditionalWeakTable<BitmapImage, object> FullTileLogos = new();
    internal static bool IsFullTileLogo(BitmapImage image) => FullTileLogos.TryGetValue(image, out _);

    internal static BitmapImage Load(AppEntry app) => AppIcons.GetValue(app,
        static entry => Load(entry.LaunchTarget, entry.AppUserModelId, entry.PackageInstallPath));

    internal static Task WarmAsync(AppEntry app) => Loads.GetValue(Load(app), static _ => Task.CompletedTask);

    internal static BitmapImage Load(string target, string appId = "", string package = "", TileSize? size = null)
    {
        var key = $"{target}\0{appId}\0{package}\0{size}";
        if (Cache.TryGetValue(key, out var cached) && cached.TryGetTarget(out var existing)) return existing;
        if (++additions >= 1024)
        {
            foreach (var stale in Cache.Where(pair => !pair.Value.TryGetTarget(out _)).Select(pair => pair.Key).ToArray())
                Cache.Remove(stale);
            additions = 0;
        }
        var image = new BitmapImage();
        Cache[key] = new(image);
        Loads.Add(image, LoadAsync(image, target, appId, package, size));
        return image;
    }

    private static async Task LoadAsync(BitmapImage image, string target, string appId, string package, TileSize? size)
    {
        if (appId.Length == 0 && target.StartsWith(AppsFolder, StringComparison.OrdinalIgnoreCase))
            appId = target[AppsFolder.Length..];
        try
        {
            var asset = await Task.Run(() => size is { } dimensions
                ? PackagedTileAssetLoader.ResolveAssetPath(package, appId, dimensions)
                    ?? PackagedTileAssetLoader.ResolveKnownShellAliasAssetPath(target, dimensions)
                : PackagedTileAssetLoader.ResolveApplicationIconAssetPath(package, appId));
            if (asset != null)
            {
                using var input = File.OpenRead(asset);
                using var stream = input.AsRandomAccessStream();
                if (size != null) FullTileLogos.Add(image, new object());
                await image.SetSourceAsync(stream);
                return;
            }
        }
        catch (Exception error) { FullTileLogos.Remove(image); DiagnosticLog.Write($"Manifest logo {appId}: {error.Message}"); }
        if (appId.Contains('!'))
        {
            try
            {
                var logo = AppInfo.GetFromAppUserModelId(appId).DisplayInfo.GetLogo(new Windows.Foundation.Size(64, 64));
                using var stream = await logo.OpenReadAsync();
                await image.SetSourceAsync(stream);
                return;
            }
            catch (Exception error) { DiagnosticLog.Write($"Package logo {appId}: {error.Message}"); }
        }
        try
        {
            var bytes = await Task.Run(() => Extract(LaunchTargetResolver.ResolveExistingTarget(target)));
            if (bytes == null) return;
            using var memory = new MemoryStream(bytes);
            using var stream = memory.AsRandomAccessStream();
            await SetShellImageAsync(image, stream);
        }
        catch (Exception error) { DiagnosticLog.Write($"Shell icon {target}: {error.Message}"); }
    }

    private static async Task SetShellImageAsync(BitmapImage image, IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            new BitmapTransform(), ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
        int w = (int)decoder.PixelWidth, h = (int)decoder.PixelHeight;
        int left = w, top = h, right = -1, bottom = -1;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            if (pixels[(y * w + x) * 4 + 3] <= 8) continue;
            left = Math.Min(left, x); right = Math.Max(right, x);
            top = Math.Min(top, y); bottom = Math.Max(bottom, y);
        }
        if (right < left) return;
        int width = right - left + 1, height = bottom - top + 1;
        if (width >= w * .8 && height >= h * .8)
        {
            stream.Seek(0);
            await image.SetSourceAsync(stream);
            return;
        }
        var cropped = new byte[width * height * 4];
        for (int row = 0; row < height; row++)
            Array.Copy(pixels, ((row + top) * w + left) * 4, cropped, row * width * 4, width * 4);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, cropped);
        await encoder.FlushAsync();
        output.Seek(0);
        await image.SetSourceAsync(output);
    }

    private static byte[]? Extract(string target)
    {
        if (Path.GetExtension(target).Equals(".lnk", StringComparison.OrdinalIgnoreCase) && File.Exists(target))
        {
            var shortcutIcon = ExtractShortcut(target);
            if (shortcutIcon != null) return shortcutIcon;
        }
        return ExtractShellItem(target);
    }

    private static byte[]? ExtractShortcut(string path)
    {
        object? shell = null, link = null;
        try
        {
            shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            link = ((dynamic)shell).CreateShortcut(path);
            string location = ((dynamic)link).IconLocation ?? "";
            var split = location.LastIndexOf(',');
            string resource = Environment.ExpandEnvironmentVariables((split < 0 ? location : location[..split]).Trim().Trim('"'));
            int index = split >= 0 && int.TryParse(location[(split + 1)..], out var parsed) ? parsed : 0;
            if (File.Exists(resource) && ExtractIconExW(resource, index, out var icon, 0, 1) > 0 && icon != 0)
            {
                try { return EncodeIcon(icon); }
                finally { DestroyIcon(icon); }
            }
            string target = ((dynamic)link).TargetPath ?? "";
            return File.Exists(target) || Directory.Exists(target) ? ExtractShellItem(target) : null;
        }
        catch (Exception error) { DiagnosticLog.Write($"Shortcut icon {path}: {error.Message}"); return null; }
        finally
        {
            if (link != null) Marshal.ReleaseComObject(link);
            if (shell != null) Marshal.ReleaseComObject(shell);
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(string file, int index, out nint largeIcon, nint smallIcon, uint count);

    private static byte[]? ExtractShellItem(string target)
    {
        if (string.IsNullOrWhiteSpace(target) || SHParseDisplayName(target, 0, out var pidl, 0, out _) < 0) return null;
        try
        {
            if (SHGetFileInfoW(pidl, 0, out var info, (uint)Marshal.SizeOf<FileInfo>(), 0x108) == 0 || info.Icon == 0)
                return null;
            try
            {
                return EncodeIcon(info.Icon);
            }
            finally { DestroyIcon(info.Icon); }
        }
        finally { Marshal.FreeCoTaskMem(pidl); }
    }

    // Serialize a shell HICON as a single-image ICO so WIC can decode both
    // premultiplied colour and legacy AND-mask icons on the XAML dispatcher.
    private static byte[]? EncodeIcon(nint icon)
    {
        if (!GetIconInfo(icon, out var info)) return null;
        var dc = CreateCompatibleDC(0);
        try
        {
            if (dc == 0 || GetObjectW(info.Color, Marshal.SizeOf<Bitmap>(), out var bitmap) == 0) return null;
            int w = bitmap.Width, h = bitmap.Height;
            if (w is <= 0 or > 256 || h is <= 0 or > 256) return null;
            var color = new byte[w * h * 4];
            var mask = new byte[((w + 31) / 32) * 4 * h];
            var header = new BitmapInfo { Size = 40, Width = w, Height = h, Planes = 1, Bits = 32 };
            if (GetDIBits(dc, info.Color, 0, (uint)h, color, ref header, 0) != h) return null;
            header.Bits = 1;
            if (info.Mask != 0) GetDIBits(dc, info.Mask, 0, (uint)h, mask, ref header, 0);
            using var bytes = new MemoryStream();
            using var writer = new BinaryWriter(bytes);
            writer.Write((ushort)0); writer.Write((ushort)1); writer.Write((ushort)1);
            writer.Write((byte)w); writer.Write((byte)h); writer.Write((ushort)0);
            writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(40 + color.Length + mask.Length); writer.Write(22);
            writer.Write(40); writer.Write(w); writer.Write(h * 2);
            writer.Write((ushort)1); writer.Write((ushort)32);
            writer.Write(new byte[24]);
            writer.Write(color); writer.Write(mask);
            return bytes.ToArray();
        }
        finally
        {
            if (dc != 0) DeleteDC(dc);
            if (info.Color != 0) DeleteObject(info.Color);
            if (info.Mask != 0) DeleteObject(info.Mask);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo { public int IsIcon, X, Y; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)]
    private struct Bitmap { public int Type, Width, Height, WidthBytes; public ushort Planes, Bits; public nint Pixels; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public uint Size; public int Width, Height; public ushort Planes, Bits;
        public uint Compression, ImageSize; public int XDpi, YDpi; public uint Used, Important, Black, White;
    }
    [DllImport("user32.dll")] private static extern bool GetIconInfo(nint icon, out IconInfo info);
    [DllImport("gdi32.dll")] private static extern int GetObjectW(nint obj, int size, out Bitmap bitmap);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint source);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint count, [Out] byte[] data, ref BitmapInfo header, uint usage);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string DisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string TypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, nint context, out nint pidl, uint attributes, out uint found);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern nint SHGetFileInfoW(nint pidl, uint attributes, out FileInfo info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
}
