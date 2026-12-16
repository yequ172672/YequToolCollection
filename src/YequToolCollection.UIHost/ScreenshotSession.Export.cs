using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

internal sealed partial class ScreenshotSession
{
    internal static async Task EncodeAsync(BgraImage image, IRandomAccessStream stream, Guid format)
    {
        byte[] pixels = image.Pixels;
        int rowBytes = checked(image.Width * 4);
        if (image.Stride != rowBytes || pixels.Length != checked(rowBytes * image.Height))
        {
            pixels = new byte[checked(rowBytes * image.Height)];
            for (int row = 0; row < image.Height; row++)
                image.Pixels.AsSpan(row * image.Stride, rowBytes).CopyTo(pixels.AsSpan(row * rowBytes));
        }

        var encoder = await BitmapEncoder.CreateAsync(format, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
            (uint)image.Width, (uint)image.Height, image.DpiX, image.DpiY, pixels);
        await encoder.FlushAsync();
    }

    internal static async Task ExportAsync(BgraImage image, ScreenshotSettings settings, CancellationToken token,
        Action<DataPackage>? publishClipboard = null)
    {
        token.ThrowIfCancellationRequested();
        bool save = !string.IsNullOrWhiteSpace(settings.SaveFolder);
        if (!save && !settings.CopyToClipboard) return;

        using var png = new InMemoryRandomAccessStream();
        await EncodeAsync(image, png, BitmapEncoder.PngEncoderId);
        token.ThrowIfCancellationRequested();

        if (save)
        {
            Directory.CreateDirectory(settings.SaveFolder!);
            string path = Path.Combine(settings.SaveFolder!, $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.png");
            using var input = png.GetInputStreamAt(0).AsStreamForRead();
            await using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            try { await input.CopyToAsync(output, token); }
            catch { await output.DisposeAsync(); File.Delete(path); throw; }
        }

        token.ThrowIfCancellationRequested();
        if (settings.CopyToClipboard)
        {
            PublishPngToClipboard(png, publishClipboard);
        }
    }

    internal static async Task<string> ExportSilentFullscreenAsync(BgraImage image, ScreenshotSettings settings,
        string? fullscreenAppName, CancellationToken token, Action<DataPackage>? publishClipboard = null)
    {
        token.ThrowIfCancellationRequested();
        string folder = settings.ResolveSilentFullscreenSaveFolder(fullscreenAppName);

        using var png = new InMemoryRandomAccessStream();
        await EncodeAsync(image, png, BitmapEncoder.PngEncoderId);
        token.ThrowIfCancellationRequested();

        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, $"Screenshot-{DateTime.Now:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.png");
        using (var input = png.GetInputStreamAt(0).AsStreamForRead())
        await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            try { await input.CopyToAsync(output, token); }
            catch { await output.DisposeAsync(); File.Delete(path); throw; }
        }

        token.ThrowIfCancellationRequested();
        if (settings.SilentFullscreenCopyToClipboard)
        {
            try
            {
                PublishPngToClipboard(png, publishClipboard);
            }
            catch (Exception error)
            {
                System.Diagnostics.Trace.TraceWarning("Silent fullscreen screenshot saved to {0}, but clipboard copy failed: {1}", path, error.Message);
            }
        }

        return path;
    }

    private static void PublishPngToClipboard(InMemoryRandomAccessStream png, Action<DataPackage>? publishClipboard)
    {
        png.Seek(0);
        var data = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
        // The data package can outlive both this method and the editor window.
        data.SetBitmap(RandomAccessStreamReference.CreateFromStream(png.CloneStream()));
        (publishClipboard ?? PublishClipboard)(data);
    }

    private static void PublishClipboard(DataPackage data)
    {
        Clipboard.SetContent(data);
        Clipboard.Flush();
    }
}
