using System.Diagnostics;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow
{
    private readonly List<string> openedFiles = [];
    private readonly Dictionary<(long Id, string Path), OpenedFile> openedFileWatches = new();
    private readonly CancellationTokenSource openedFileLifetime = new();
    private DispatcherTimer? openedFileTimer;
    private bool scanningOpenedFiles;
    private const string ExportHtmlPolicy =
        """<meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">""";
    private async Task OpenEntryAsync(ClipboardEntry entry)
    {
        var token = openedFileLifetime.Token;
        string? application = currentSettings().OpenWith(entry.ContentType);
        if (entry.ContentType.IsText() && TryGetWebAddress(entry.Content) is { } address)
        {
            OpenWith(address, entry.ContentType == ClipboardContentType.Url ? application : currentSettings().OpenWith(ClipboardContentType.Url));
            await RecordOpenedAsync(entry, token);
            return;
        }
        if (entry.ContentType is ClipboardContentType.File or ClipboardContentType.Video)
        {
            var paths = ContentPolicy.NormalizeLineEndings(entry.Content).Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Where(path => File.Exists(path) || Directory.Exists(path)).ToArray();
            if (paths.Length == 0)
            {
                SetStatus("Missing");
                return;
            }
            if (application is not null && paths.Length > 1)
            {
                var launch = new ProcessStartInfo(application.Trim('"')) { UseShellExecute = true };
                foreach (string path in paths) launch.ArgumentList.Add(path);
                Process.Start(launch)?.Dispose();
                foreach (string path in paths)
                    WatchOpenedFile(entry, path, editable: false);
                await RecordOpenedAsync(entry, token);
                return;
            }
            foreach (string path in paths)
            {
                OpenWith(path, Directory.Exists(path) ? null : application);
                WatchOpenedFile(entry, path, editable: false);
            }
            await RecordOpenedAsync(entry, token);
            return;
        }
        if (entry.ContentType == ClipboardContentType.Image)
        {
            string? path = profile.Attachments.ResolveExistingPath(entry.Content);
            if (path is null)
            {
                var snapshot = await new Win32PastePayloadResolver(profile.Attachments).ResolveAsync(entry, plain: false, token);
                path = await ExportForExternalUseAsync(snapshot.Image, "." + ClipboardImages.Extension(snapshot.Image.Span), token);
            }
            OpenWith(path, application);
            WatchOpenedFile(entry, path, editable: false);
            await RecordOpenedAsync(entry, token);
            return;
        }

        bool rich = entry.ContentType == ClipboardContentType.RichText;
        string exportText = rich ? ExportHtmlPolicy + (entry.HtmlContent is { Length: > 0 } html
            ? RichClipboardFormats.Unpack(html).Html : $"<pre>{System.Net.WebUtility.HtmlEncode(entry.Content)}</pre>") : entry.Content;
        var existingExport = openedFileWatches.Values.FirstOrDefault(item =>
            item.Editable && item.Entry.Id == entry.Id && item.Entry.Content == entry.Content &&
            item.Entry.HtmlContent == entry.HtmlContent && File.Exists(item.Path));
        string textPath = existingExport?.Path ??
            await ExportForExternalUseAsync(Encoding.UTF8.GetBytes(exportText), rich ? ".html" : ".txt", token);
        WatchOpenedFile(entry, textPath, editable: !rich);
        OpenWith(textPath, application);
        await RecordOpenedAsync(entry, token);
    }

    private async Task RecordOpenedAsync(ClipboardEntry entry, CancellationToken token)
    {
        if (entry.Id > 0) await profile.History.RecordUseAsync(entry.Id, currentSettings().Enabled("app.move_to_top_after_paste"), token);
        await RefreshAsync();
    }

    private sealed class OpenedFile(ClipboardEntry entry, string path, bool editable, FileStamp stamp)
    {
        public ClipboardEntry Entry { get; set; } = entry;
        public string Path { get; } = path;
        public bool Editable { get; } = editable;
        public FileStamp Stamp { get; set; } = stamp;
        public DateTime Expires { get; set; } = DateTime.UtcNow.AddHours(1);
    }

    private readonly record struct FileStamp(DateTime LastWrite, long Length)
    {
        public static FileStamp Read(string path)
        {
            var info = new FileInfo(path);
            return info.Exists ? new(info.LastWriteTimeUtc, info.Length) : default;
        }
    }

    private void WatchOpenedFile(ClipboardEntry entry, string path, bool editable)
    {
        if (!Path.IsPathFullyQualified(path) || !File.Exists(path) || openedFileLifetime.IsCancellationRequested)
            return;
        var key = (entry.Id, path);
        if (openedFileWatches.TryGetValue(key, out var existing))
            existing.Expires = DateTime.UtcNow.AddHours(1);
        else
            openedFileWatches[key] = new(entry, path, editable, FileStamp.Read(path));
        if (openedFileTimer is null)
        {
            openedFileTimer = new() { Interval = TimeSpan.FromSeconds(2) };
            openedFileTimer.Tick += async (_, _) => await RefreshOpenedFilesAsync();
        }
        openedFileTimer.Start();
    }

    private async Task RefreshOpenedFilesAsync()
    {
        if (scanningOpenedFiles || closed)
            return;
        scanningOpenedFiles = true;
        var token = openedFileLifetime.Token;
        try
        {
            foreach (var (key, watched) in openedFileWatches.ToArray())
            {
                if (watched.Expires <= DateTime.UtcNow)
                {
                    openedFileWatches.Remove(key);
                    continue;
                }
                try
                {
                    var stamp = await Task.Run(() => FileStamp.Read(watched.Path), token);
                    if (stamp == watched.Stamp)
                        continue;
                    if (watched.Editable && stamp != default)
                        await ApplyOpenedEditAsync(watched, stamp, token);
                    token.ThrowIfCancellationRequested();
                    watched.Stamp = stamp;
                    watched.Expires = DateTime.UtcNow.AddHours(1);
                    await RefreshAsync();
                }
                catch (IOException) { /* A writer may still be saving the file. Retry on the next tick. */ }
                catch (Exception error) when (error is UnauthorizedAccessException or DecoderFallbackException or KeyNotFoundException
                    or ArgumentException or InvalidOperationException)
                {
                    Trace.TraceWarning("Clipboard edit watcher: {0}", error.GetType().Name);
                    openedFileWatches.Remove(key);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            scanningOpenedFiles = false;
            if (openedFileWatches.Count == 0)
                openedFileTimer?.Stop();
        }
    }

    private async Task ApplyOpenedEditAsync(OpenedFile watched, FileStamp stamp, CancellationToken token)
    {
        const int maxBytes = 4 * 1024 * 1024;
        if (stamp.Length > maxBytes)
            return;
        string changed = await Task.Run(async () =>
        {
            await using var stream = new FileStream(watched.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, true);
            if (stream.Length > maxBytes)
                throw new IOException("The file changed while reading.");
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            return await reader.ReadToEndAsync(token);
        }, token);
        if (await Task.Run(() => FileStamp.Read(watched.Path), token) != stamp)
            throw new IOException("The file changed while reading.");

        var original = watched.Entry;
        if (changed == original.Content)
            return;
        var current = await workspace.GetAsync(original.Id, token);
        if (current is not { IsUnavailable: false } || current.ContentType != original.ContentType ||
            current.Content != original.Content || current.HtmlContent != original.HtmlContent)
            return;

        // Use the existing edit path so the repository updates hashes, search, and encrypted fields together.
        var draft = current with { Content = changed, HtmlContent = null };
        if (current.Id > 0)
            await profile.History.EditAsync(current.Id, draft.ContentType, draft.Content, draft.HtmlContent, draft.IsExternal, token);
        else
            await workspace.EditClipAsync(current.Id, draft);
        watched.Entry = draft;
    }

    private void StopOpenedFileWatches()
    {
        openedFileTimer?.Stop();
        openedFileWatches.Clear();
        openedFileLifetime.Cancel();
        openedFileLifetime.Dispose();
    }

    private static string? TryGetWebAddress(string content)
    {
        string text = content.Trim();
        if (ContentPolicy.BaiduShareTitle(text) is not null)
        {
            text = ContentPolicy.NormalizeLineEndings(text).Split('\n')
                .SelectMany(line => line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                .Select(part => part.Replace("链接：", "", StringComparison.Ordinal).Replace("链接:", "", StringComparison.Ordinal))
                .FirstOrDefault(part => part.StartsWith("https://pan.baidu.com/", StringComparison.OrdinalIgnoreCase)) ?? "";
        }
        if (text.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
            text = "https://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
            ? uri.AbsoluteUri : null;
    }

    private static void OpenWith(string path, string? application)
    {
        if (application is null)
        {
            OpenShell(path);
            return;
        }
        var launch = new ProcessStartInfo(application.Trim('"')) { UseShellExecute = true };
        launch.ArgumentList.Add(path);
        Process.Start(launch)?.Dispose();
    }

    private async Task<string> ExportForExternalUseAsync(ReadOnlyMemory<byte> bytes, string extension, CancellationToken token)
    {
        string directory = Directory.CreateDirectory(Path.Combine(profile.DirectoryPath, "preview-exports")).FullName;
        string path = Path.Combine(directory, $"{Guid.NewGuid():N}{extension}");
        bool created = false;
        try
        {
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
                bufferSize: 81920, useAsync: true);
            created = true;
            await stream.WriteAsync(bytes, token);
        }
        catch
        {
            if (created)
                DeleteExport(path);
            throw;
        }
        openedFiles.Add(path);
        return path;
    }

    private static void DeleteExport(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Trace.TraceWarning("Temporary clipboard export: {0}", error.GetType().Name); }
    }

    private static string EmbeddedImageName(string source)
    {
        string mime = source.Split(';', 2)[0];
        string extension = mime.ToLowerInvariant() switch
        {
            "data:image/jpeg" => "jpg", "data:image/gif" => "gif", "data:image/bmp" => "bmp",
            "data:image/webp" => "webp", _ => "png"
        };
        return $"clipboard.{extension}";
    }

    internal static void OpenShell(string path) => Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();

    private static void RevealFile(string path, bool directory)
    {
        if (directory)
        {
            OpenShell(path);
            return;
        }
        var explorer = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
        explorer.ArgumentList.Add("/select," + path);
        Process.Start(explorer)?.Dispose();
    }

    private async Task SaveFileAsync(string source, bool image, Window? owner = null)
    {
        bool embedded = image && source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        string name = embedded ? EmbeddedImageName(source) : Path.GetFileName(source);
        var picker = new FileSavePicker { SuggestedFileName = name };
        picker.FileTypeChoices.Add(presentation.Text("AllFiles"), [Path.HasExtension(name) ? Path.GetExtension(name) : ".bin"]);
        WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(owner ?? this));
        if (await picker.PickSaveFileAsync() is not { } file || closed) return;
        string temporary = Path.Combine(Path.GetDirectoryName(file.Path)!, $".clipboard-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                if (embedded && TierHash.TryImageData(source, out var bytes)) await output.WriteAsync(bytes);
                else
                {
                    await using var input = File.OpenRead(source);
                    await input.CopyToAsync(output);
                }
            }
            File.Move(temporary, file.Path, overwrite: true);
        }
        finally { DeleteExport(temporary); }
    }
}
