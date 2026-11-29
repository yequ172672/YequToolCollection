using System.Diagnostics;
using System.IO;
using System.Text;
using System.Windows.Input;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using SaveDialog = Microsoft.Win32.SaveFileDialog;

namespace YequToolCollection.Features.Clipboard.App;

public partial class HistoryWindow
{
    private readonly ITranslateService translator = new GoogleTranslateService();
    private CancellationTokenSource? translationWork;
    private string? translatedText;
    private readonly List<string> openedFiles = [];
    private readonly Dictionary<(long Id, string Path), OpenedFile> openedFileWatches = new();
    private readonly CancellationTokenSource openedFileLifetime = new();
    private System.Windows.Threading.DispatcherTimer? openedFileTimer;
    private bool scanningOpenedFiles;
    internal bool HasOpenFileWatches => openedFileWatches.Count != 0;
    private const string ExportHtmlPolicy =
        """<meta charset="utf-8"><meta http-equiv="Content-Security-Policy" content="default-src 'none'; img-src data:; style-src 'unsafe-inline'; base-uri 'none'; form-action 'none'">""";
    private CancellationTokenSource? compactWork;

    private void CloseCompactPreview()
    {
        compactWork?.Cancel();
        compactWork?.Dispose();
        compactWork = null;
        compactPreview?.Close();
        compactPreview = null;
    }

    private async Task ShowCompactPreviewAsync(ListBoxItem row, ClipboardEntry summary)
    {
        CloseCompactPreview();
        var token = (compactWork = new()).Token;
        try
        {
            var value = await workspace.GetAsync(summary.Id, token);
            token.ThrowIfCancellationRequested();
            if (value is not { IsUnavailable: false } || IsMasked(value) ||
                !IsActive || !row.IsMouseOver || row.DataContext is not ClipboardEntry current || current.Id != summary.Id)
                return;
            var popup = compactPreview = new CompactPreviewWindow(this);
            popup.Present(value);
            FrameworkElement content;
            if (value.ContentType == ClipboardContentType.Image)
            {
                var image = await Media.ImageAsync(value.Content, 660, token);
                content = image is null ? Message("Missing") :
                    new System.Windows.Controls.Image { Source = image, Stretch = Stretch.Uniform };
            }
            else if (value.ContentType == ClipboardContentType.Video)
            {
                popup.SetVideoFrame(value.Content);
                return;
            }
            else if (value.ContentType == ClipboardContentType.RichText)
            {
                content = PreviewRichText(value);
            }
            else
            {
                string? file = value.ContentType == ClipboardContentType.File
                    ? ContentPolicy.NormalizeLineEndings(value.Content).Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
                    : null;
                string text = file is null ? value.Content : (await ReadTextFileAsync(file, token))?.Text ?? value.Content;
                content = PreviewText(text[..Math.Min(text.Length, 8_000)],
                    value.ContentType == ClipboardContentType.Code || (file is not null && IsCodeFile(file)));
            }
            token.ThrowIfCancellationRequested();
            popup.SetPreview(content);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log(error, "Compact preview");
            if (!token.IsCancellationRequested)
                compactPreview?.SetPreview(Message("Unavailable"));
        }
    }

    private void RenderDetail()
    {
        var selected = model.Selected;
        bool hidden = selected is not null && IsMasked(selected);
        bool showDetail = IsVisible && DetailPane.Visibility == Visibility.Visible;
        var value = showDetail && !hidden && model.Detail?.Id == selected?.Id ? model.Detail : null;
        if (value is not null && ReferenceEquals(rendered, value))
            return;

        previewWork?.Cancel();
        previewWork?.Dispose();
        previewWork = null;
        rendered = value;
        PreviewHost.Content = null;
        CloseTranslation();
        Annotation.Visibility = Visibility.Collapsed;
        TagEditor.Visibility = NoteEditor.Visibility = Visibility.Collapsed;
        updatingAnnotation = true;
        NoteBox.Text = value?.Note ?? "";
        TagBox.Text = value is null ? "" : string.Join(", ", value.Tags);
        updatingAnnotation = false;
        dirtyAnnotation = false;
        SaveAnnotation.IsEnabled = false;
        Actions.IsEnabled = selected is not null;
        if (!showDetail || selected is null)
        {
            PreviewHost.Content = Message("SelectClip");
            return;
        }

        if (hidden)
        {
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(Message("Sensitive"));
            var reveal = Button("Reveal", () => { model.Reveal(); return Task.CompletedTask; });
            reveal.HorizontalAlignment = System.Windows.HorizontalAlignment.Center;
            reveal.Margin = new Thickness(0, 10, 0, 0);
            stack.Children.Add(reveal);
            PreviewHost.Content = stack;
            return;
        }
        if (value is null)
        {
            PreviewHost.Content = Message("Loading");
            return;
        }
        if (value.IsUnavailable)
        {
            PreviewHost.Content = Message("Unavailable");
            return;
        }

        Annotation.Visibility = Visibility.Visible;
        TranslateAction.IsEnabled = value.ContentType.IsText() && !string.IsNullOrWhiteSpace(value.Content);
        switch (value.ContentType)
        {
            case ClipboardContentType.Image:
                var work = previewWork = new();
                _ = RenderImageAsync(value, work.Token);
                break;
            case ClipboardContentType.File:
            case ClipboardContentType.Video:
                var fileWork = previewWork = new();
                PreviewHost.Content = RenderFiles(value, fileWork.Token);
                break;
            case ClipboardContentType.RichText:
                PreviewHost.Content = RenderTextActions(value, PreviewRichText(value));
                break;
            default:
                PreviewHost.Content = RenderText(value);
                break;
        }
    }

    private void ToggleTagEditor(object sender, RoutedEventArgs e)
    {
        TagEditor.Visibility = TagEditor.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (TagEditor.Visibility == Visibility.Visible) { TagBox.Focus(); TagBox.SelectAll(); }
    }

    private void ToggleNoteEditor(object sender, RoutedEventArgs e)
    {
        NoteEditor.Visibility = NoteEditor.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
        if (NoteEditor.Visibility == Visibility.Visible) { NoteBox.Focus(); NoteBox.CaretIndex = NoteBox.Text.Length; }
    }

    private async void AnnotationEditorKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            await SaveAnnotationAsync();
        }
    }

    private async void AnnotationEditorLostFocus(object sender, RoutedEventArgs e)
    {
        if (dirtyAnnotation && !TagBox.IsKeyboardFocusWithin && !NoteBox.IsKeyboardFocusWithin)
            await SaveAnnotationAsync();
    }

    private void CopyDetailClick(object sender, RoutedEventArgs e)
    {
        if (model.Selected is { } selected) _ = PasteKeepingPopupAsync(selected.Id, false, true);
    }

    private async void EditDetailClick(object sender, RoutedEventArgs e)
    {
        if (model.Selected is { } selected) await EditClipAsync(selected);
    }

    private async void TranslateClick(object sender, RoutedEventArgs e)
    {
        if (rendered is not { IsUnavailable: false } entry || !entry.ContentType.IsText() || IsMasked(entry))
            return;
        TranslationCard.Visibility = Visibility.Visible;
        await TranslateCurrentAsync();
    }

    private async Task TranslateCurrentAsync()
    {
        if (rendered is not { } entry || lifetime is not { } popup || IsMasked(entry))
            return;
        StopTranslation();
        var work = translationWork = CancellationTokenSource.CreateLinkedTokenSource(popup.Token);
        var token = work.Token;
        translatedText = null;
        CopyTranslation.IsEnabled = false;
        TranslationText.SetResourceReference(TextBlock.TextProperty, "Translating");
        try
        {
            string target = TranslateLanguage.SelectedValue as string ?? "auto";
            string result = await translator.TranslateAsync(entry.Content, target, token);
            token.ThrowIfCancellationRequested();
            translatedText = result;
            TranslationText.Text = result;
            CopyTranslation.IsEnabled = !string.IsNullOrWhiteSpace(result);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log(error, "Translate");
            if (!token.IsCancellationRequested)
                TranslationText.SetResourceReference(TextBlock.TextProperty, "TranslationFailed");
        }
        finally
        {
            if (ReferenceEquals(translationWork, work))
            {
                translationWork = null;
                work.Dispose();
            }
        }
    }

    private async void TranslateLanguageChanged(object sender, SelectionChangedEventArgs e)
    {
        if (TranslationCard?.Visibility == Visibility.Visible && IsLoaded)
            await TranslateCurrentAsync();
    }

    private async void CopyTranslationClick(object sender, RoutedEventArgs e)
    {
        if (translatedText is { Length: > 0 } text)
            await RunActionAsync(async () =>
            {
                if (module?.HistoryClipboard is not { } clipboard)
                    return;
                await clipboard.WriteUserCopyAsync(new(0, text), lifetime?.Token ?? new CancellationToken(true));
                SetStatus("Copied");
            });
    }

    private void CloseTranslationClick(object sender, RoutedEventArgs e) => CloseTranslation();

    private void CloseTranslation()
    {
        StopTranslation();
        translatedText = null;
        TranslationCard.Visibility = Visibility.Collapsed;
        TranslationText.Text = "";
        CopyTranslation.IsEnabled = false;
    }

    private void StopTranslation()
    {
        var work = translationWork;
        translationWork = null;
        work?.Cancel();
        work?.Dispose();
    }

    private FrameworkElement PreviewRichText(ClipboardEntry value)
    {
        if (!settings.Enabled("app.rich_text_snapshot_preview"))
            return CreateRichPreview(value);
        if (value.Content.Length > 32_768 || value.HtmlContent?.Length > 131_072)
            return CreateRichPreview(value);

        double width = Math.Clamp(PreviewHost.ActualWidth > 0 ? PreviewHost.ActualWidth : 640, 200, 720);
        var rich = CreateRichPreview(value);
        rich.Width = width;
        var bounds = new Size(width, 1_200);
        rich.Measure(bounds);
        if (rich.DesiredSize.Height >= bounds.Height)
            return CreateRichPreview(value);
        rich.Arrange(new Rect(0, 0, width, Math.Max(1, rich.DesiredSize.Height)));
        rich.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(width), (int)Math.Ceiling(rich.ActualHeight), 96, 96,
            PixelFormats.Pbgra32);
        bitmap.Render(rich);
        bitmap.Freeze();
        var image = new System.Windows.Controls.Image { Source = bitmap, Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly, VerticalAlignment = VerticalAlignment.Top };
        AutomationProperties.SetName(image, Presentation.Text("Preview"));
        return new ScrollViewer { Content = image, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static System.Windows.Controls.RichTextBox CreateRichPreview(ClipboardEntry value)
    {
        var rich = new System.Windows.Controls.RichTextBox(RichPreview.Create(value))
        {
            IsReadOnly = true, IsDocumentEnabled = false, BorderThickness = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Background = Brushes.Transparent
        };
        rich.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Ink");
        return rich;
    }

    private FrameworkElement RenderText(ClipboardEntry value)
        => RenderTextActions(value, PreviewText(value.Content, value.ContentType == ClipboardContentType.Code));

    private static System.Windows.Controls.TextBox PreviewText(string body, bool code)
    {
        var text = new System.Windows.Controls.TextBox
        {
            Text = body, IsReadOnly = true, BorderThickness = new Thickness(0),
            VerticalContentAlignment = VerticalAlignment.Top,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            TextWrapping = code ? TextWrapping.NoWrap : TextWrapping.Wrap,
            HorizontalScrollBarVisibility = code ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        if (code)
            text.FontFamily = new System.Windows.Media.FontFamily("Consolas");
        return text;
    }

    private FrameworkElement RenderTextActions(ClipboardEntry value, FrameworkElement preview)
    {
        if (value.ContentType != ClipboardContentType.Url && settings.OpenWith(value.ContentType) is null)
            return preview;
        var panel = new DockPanel();
        var open = Button("OpenFile", () => RunActionAsync(() => OpenEntryAsync(value)));
        open.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
        DockPanel.SetDock(open, Dock.Bottom);
        panel.Children.Add(open);
        panel.Children.Add(preview);
        return panel;
    }

    private async Task RenderImageAsync(ClipboardEntry entry, CancellationToken token)
    {
        PreviewHost.Content = Message("Loading");
        try
        {
            var bitmap = await Media.ImageAsync(entry.Content, 1800, token);
            token.ThrowIfCancellationRequested();
            if (bitmap is null)
            {
                PreviewHost.Content = Message(entry.FilePreviewExists ? "Unavailable" : "Missing");
                return;
            }

            var panel = new DockPanel();
            var controls = new WrapPanel { Margin = new Thickness(0, 7, 0, 0) };
            DockPanel.SetDock(controls, Dock.Bottom);
            panel.Children.Add(controls);
            var image = new System.Windows.Controls.Image { Source = bitmap, Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly, Margin = new Thickness(3) };
            var scroll = new ScrollViewer { Content = image, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            panel.Children.Add(scroll);

            var zoom = new System.Windows.Controls.Slider { Minimum = 0.25, Maximum = 4, Value = 1, Width = 115,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 7, 0) };
            AutomationProperties.SetName(zoom, Presentation.Text("ZoomIn"));
            var level = new TextBlock { Text = "100%", VerticalAlignment = VerticalAlignment.Center, MinWidth = 42 };
            zoom.ValueChanged += (_, _) => ResizeImage();
            scroll.SizeChanged += (_, _) => ResizeImage();
            controls.Children.Add(zoom);
            controls.Children.Add(level);
            controls.Children.Add(Button("OpenFile", () => RunActionAsync(() => OpenEntryAsync(entry))));
            controls.Children.Add(Button("SaveAs", () => SaveFileAsync(entry.Content, image: true)));
            PreviewHost.Content = panel;

            void ResizeImage()
            {
                if (scroll.ViewportWidth <= 10 || scroll.ViewportHeight <= 10 ||
                    !double.IsFinite(scroll.ViewportWidth) || !double.IsFinite(scroll.ViewportHeight))
                    return;
                double fit = Math.Min(1, Math.Min((scroll.ViewportWidth - 8) / bitmap.PixelWidth,
                    (scroll.ViewportHeight - 8) / bitmap.PixelHeight));
                // Keep the initial fit independent of scrollbars introduced by zoom.
                double width = Math.Max(1, bitmap.PixelWidth * fit * zoom.Value);
                double height = Math.Max(1, bitmap.PixelHeight * fit * zoom.Value);
                image.StretchDirection = StretchDirection.Both;
                image.Width = width;
                image.Height = height;
                level.Text = $"{zoom.Value:P0}";
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            Log(error, "Image preview");
            if (!token.IsCancellationRequested)
                PreviewHost.Content = Message("Unavailable");
        }
    }

    private FrameworkElement RenderFiles(ClipboardEntry entry, CancellationToken token)
    {
        var rows = new StackPanel();
        var textFiles = new List<(StackPanel Row, string Path)>();
        foreach (string raw in entry.Content.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string path = raw.TrimEnd('\r');
            bool file = File.Exists(path);
            bool directory = Directory.Exists(path);
            var row = new StackPanel { Margin = new Thickness(0, 0, 0, 11) };
            var name = new TextBlock { Text = path, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };
            row.Children.Add(name);
            if (!file && !directory)
            {
                var missing = Message("Missing");
                missing.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                missing.SetResourceReference(TextBlock.ForegroundProperty, "Warning");
                row.Children.Add(missing);
            }
            else
            {
                var buttons = new WrapPanel();
                buttons.Children.Add(Button("OpenFile", () => RunActionAsync(async () =>
                {
                    OpenWith(path, directory ? null : settings.OpenWith(entry.ContentType));
                    WatchOpenedFile(entry, path, editable: false);
                    await RecordOpenedAsync(entry, token);
                })));
                buttons.Children.Add(Button("RevealFile", () => RunActionAsync(() => { RevealFile(path, directory); return Task.CompletedTask; })));
                if (file)
                    buttons.Children.Add(Button("SaveAs", () => SaveFileAsync(path, image: false)));
                row.Children.Add(buttons);
                if (file && entry.ContentType == ClipboardContentType.File && IsTextFile(path))
                    textFiles.Add((row, path));
            }
            rows.Children.Add(row);
        }
        if (textFiles.Count != 0)
            _ = AddTextFilePreviewsAsync(textFiles, token);
        return new ScrollViewer { Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private static readonly HashSet<string> CodeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".fs", ".vb", ".cpp", ".c", ".h", ".hpp", ".rs", ".go", ".java", ".kt", ".swift",
        ".js", ".jsx", ".ts", ".tsx", ".vue", ".svelte", ".py", ".rb", ".php", ".lua", ".ps1", ".psm1",
        ".bat", ".cmd", ".sh", ".sql", ".css", ".scss", ".html", ".htm", ".xml", ".xaml", ".json", ".jsonc",
        ".toml", ".yaml", ".yml", ".ini", ".cfg", ".conf", ".csproj", ".sln", ".svg", ".gradle"
    };

    private static readonly HashSet<string> TextExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        "", ".txt", ".md", ".markdown", ".rst", ".csv", ".tsv", ".log", ".diff", ".patch", ".nfo", ".rtf"
    };

    private static bool IsCodeFile(string path) => CodeExtensions.Contains(Path.GetExtension(path));
    private static bool IsTextFile(string path) => IsCodeFile(path) || TextExtensions.Contains(Path.GetExtension(path));

    private static Task<(string Text, bool Truncated)?> ReadTextFileAsync(string path, CancellationToken token) =>
        Task.Run<(string Text, bool Truncated)?>(async () =>
        {
            if (!IsTextFile(path) || !Path.IsPathFullyQualified(path))
                return null;
            const int limit = 32768;
            try
            {
                await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                    bufferSize: 4096, useAsync: true);
                using var reader = new StreamReader(file, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
                var buffer = new char[limit + 1];
                int count = await reader.ReadBlockAsync(buffer.AsMemory(), token);
                string text = new(buffer, 0, Math.Min(count, limit));
                if (text.Any(character => char.IsControl(character) && character is not ('\n' or '\r' or '\t' or '\f')))
                    return null;
                return (text, count > limit);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
            {
                return null;
            }
        }, token);

    private static async Task AddTextFilePreviewsAsync(IEnumerable<(StackPanel Row, string Path)> files, CancellationToken token)
    {
        try
        {
            foreach (var (row, path) in files)
            {
                if (await ReadTextFileAsync(path, token) is not { } preview)
                    continue;
                token.ThrowIfCancellationRequested();
                var text = PreviewText(preview.Text, IsCodeFile(path));
                text.MaxHeight = 285;
                text.BorderThickness = new Thickness(1);
                text.MinHeight = 54;
                row.Children.Add(text);
                if (preview.Truncated)
                    row.Children.Add(new TextBlock { Text = Presentation.Text("FilePreviewTruncated", "Showing the first 32,768 characters."),
                        TextWrapping = TextWrapping.Wrap });
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Log(error, "Text file preview"); }
    }

    private async Task PopulateDragDataAsync(System.Windows.DataObject data, ClipboardEntry entry, CancellationToken token)
    {
        var snapshot = await new Win32PastePayloadResolver(Profile.Attachments).ResolveAsync(entry, plain: false, token);
        if (entry.ContentType.IsText())
            data.SetText(snapshot.Text, TextDataFormat.UnicodeText);
        string? html = snapshot.Html;
        if (html is null && entry.ContentType == ClipboardContentType.Url && TryGetWebAddress(snapshot.Text) is { } address)
            html = $"<a href=\"{System.Net.WebUtility.HtmlEncode(address)}\">{System.Net.WebUtility.HtmlEncode(snapshot.Text)}</a>";
        else if (html is null && entry.ContentType == ClipboardContentType.Code)
            html = $"<pre><code>{System.Net.WebUtility.HtmlEncode(snapshot.Text)}</code></pre>";
        if (html is not null)
            data.SetData(System.Windows.DataFormats.Html, new MemoryStream(CfHtmlCodec.Encode(html)), autoConvert: false);
        foreach (var format in snapshot.Formats ?? [])
        {
            if (format.Name.Equals(System.Windows.DataFormats.Rtf, StringComparison.OrdinalIgnoreCase))
                data.SetData(System.Windows.DataFormats.Rtf, new MemoryStream(format.Bytes.ToArray()), autoConvert: false);
        }

        var paths = snapshot.Files?.Where(path => Path.IsPathFullyQualified(path) &&
            (File.Exists(path) || Directory.Exists(path))).ToArray() ?? [];
        if (entry.ContentType == ClipboardContentType.Image)
        {
            var bitmap = await Media.ImageAsync(entry.Content, 2400, token);
            if (bitmap is not null)
                data.SetImage(bitmap);
            if (paths.Length == 0 && !snapshot.Image.IsEmpty)
                paths = [await ExportForExternalUseAsync(snapshot.Image,
                    "." + (ClipboardImages.Extension(snapshot.Image.Span) ?? "png"), token)];
        }
        if (paths.Length != 0)
        {
            var files = new System.Collections.Specialized.StringCollection();
            files.AddRange(paths);
            data.SetFileDropList(files);
        }
    }

    private Task OpenClipAsync(ClipboardEntry item) => RunActionAsync(async () =>
    {
        if (await GetVisibleClipAsync(item) is { } entry)
            await OpenEntryAsync(entry);
    });

    private async Task OpenEntryAsync(ClipboardEntry entry)
    {
        var token = lifetime?.Token ?? new CancellationToken(true);
        string? application = settings.OpenWith(entry.ContentType);
        if (entry.ContentType == ClipboardContentType.Url && TryGetWebAddress(entry.Content) is { } address)
        {
            OpenWith(address, application);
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
            string? path = Profile.Attachments.ResolveExistingPath(entry.Content);
            if (path is null)
            {
                var snapshot = await new Win32PastePayloadResolver(Profile.Attachments).ResolveAsync(entry, plain: false, token);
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
        if (module is { } app)
        {
            await app.RecordOpenedClipAsync(entry.Id, token);
            NotifyHistoryChanged();
        }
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
        if (scanningOpenedFiles || actionRunning)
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
                    Media.Invalidate();
                    rendered = null;
                    NotifyHistoryChanged();
                }
                catch (IOException) { /* A writer may still be saving the file. Retry on the next tick. */ }
                catch (Exception error) when (error is UnauthorizedAccessException or DecoderFallbackException or KeyNotFoundException
                    or ArgumentException or InvalidOperationException)
                {
                    Log(error, "Opened clip watcher");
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
            await Profile.History.EditAsync(current.Id, draft.ContentType, draft.Content, draft.HtmlContent, draft.IsExternal, token);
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
        string path = Path.Combine(Path.GetTempPath(), $"ClipboardPlus-{Guid.NewGuid():N}{extension}");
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
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { Log(error, "Temporary clip export"); }
    }

    private Task SaveFileAsync(string source, bool image) => RunActionAsync(async () =>
    {
        bool embedded = image && source.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        string name = embedded ? EmbeddedImageName(source) : Path.GetFileName(source);
        var dialog = new SaveDialog
        {
            Title = Presentation.Text("SaveAs"), FileName = name, AddExtension = true,
            DefaultExt = Path.GetExtension(name), Filter = $"{Presentation.Text("AllFiles")}|*.*", OverwritePrompt = true
        };
        if (dialog.ShowDialog(this) != true)
            return;
        var token = lifetime?.Token ?? new CancellationToken(true);
        string destination = dialog.FileName;
        string temporary = Path.Combine(Path.GetDirectoryName(destination)!, $".clipboardplus-{Guid.NewGuid():N}.tmp");
        try
        {
            await Task.Run(async () =>
            {
                await using var input = image ? PreviewMedia.OpenImage(source) : File.OpenRead(source);
                await using var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                    bufferSize: 81920, useAsync: true);
                await input.CopyToAsync(output, token);
            }, token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, destination, overwrite: true);
        }
        finally { File.Delete(temporary); }
    });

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

    private static TextBlock Message(string key)
    {
        var block = new TextBlock { HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.TextProperty, key);
        block.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        return block;
    }

    private static System.Windows.Controls.Button Button(string key, Func<Task> click)
    {
        var button = new System.Windows.Controls.Button { Margin = new Thickness(0, 2, 5, 2) };
        button.SetResourceReference(ContentControl.ContentProperty, key);
        button.Click += async (_, _) => await click();
        return button;
    }
}

public sealed class HistoryThumbnail : System.Windows.Controls.Image
{
    public static readonly DependencyProperty MaskedProperty =
        DependencyProperty.Register(nameof(Masked), typeof(bool), typeof(HistoryThumbnail),
            new PropertyMetadata(true, (owner, _) => ((HistoryThumbnail)owner).Reload()));

    public bool Masked
    {
        get => (bool)GetValue(MaskedProperty);
        set => SetValue(MaskedProperty, value);
    }

    private CancellationTokenSource? work;

    public HistoryThumbnail()
    {
        Loaded += (_, _) => Reload();
        Unloaded += (_, _) => Reset();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible && Window.GetWindow(this) is HistoryWindow { IsVisible: false })
                Reset();
            else if (IsVisible && Source is null && work is null)
                Reload();
        };
        DataContextChanged += (_, _) => Reload();
    }

    private void Reset()
    {
        var previous = work;
        work = null;
        previous?.Cancel();
        previous?.Dispose();
        Source = null;
        Visibility = Visibility.Collapsed;
    }

    private async void Reload()
    {
        Reset();
        if (!IsLoaded || Masked || Window.GetWindow(this) is not HistoryWindow { IsVisible: true } window ||
            DataContext is not ClipboardEntry { ContentType: ClipboardContentType.Image } entry || window.IsMasked(entry))
            return;

        var request = work = new();
        var token = request.Token;
        try
        {
            BitmapSource? bitmap;
            if (TagPolicy.IsSensitive(entry.Tags))
            {
                var image = await window.ReadClipAsync(entry.Id, token);
                bitmap = image is { IsUnavailable: false } && !window.IsMasked(image)
                    ? await window.Media.ImageAsync(image.Content, 100, token) : null;
            }
            else
                bitmap = await window.Media.ThumbnailAsync(entry, token);

            if (!token.IsCancellationRequested && bitmap is not null)
            {
                Source = bitmap;
                Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Trace.TraceWarning("History thumbnail failed: {0}", error.GetType().Name); }
        finally
        {
            if (ReferenceEquals(work, request))
            {
                work = null;
                request.Dispose();
            }
        }
    }
}
