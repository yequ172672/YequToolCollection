using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow
{
    private async Task<FrameworkElement> CompactBodyAsync(ClipboardEntry entry)
    {
        var content = new StackPanel { Spacing = 6 };
        content.Children.Add(new TextBlock { Text = string.Join("  ·  ", new[] { presentation.Text(entry.ContentType.ToString()), entry.SourceApp }
            .Where(value => value.Length > 0)), TextTrimming = TextTrimming.CharacterEllipsis });
        FrameworkElement preview;
        var video = entry.ContentType == ClipboardContentType.Video ? ContentPolicy.NormalizeLineEndings(entry.Content)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(File.Exists) : null;
        if (video != null)
        {
            var file = await global::Windows.Storage.StorageFile.GetFileFromPathAsync(video);
            using var frame = await file.GetThumbnailAsync(global::Windows.Storage.FileProperties.ThumbnailMode.VideosView, 360);
            if (frame != null)
            {
                var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 360 };
                await bitmap.SetSourceAsync(frame);
                preview = new Image { Source = bitmap };
            }
            else preview = new TextBlock { Text = video };
        }
        else preview = await ClipboardPreview.CreateAsync(entry, 360, presentation);
        preview.MaxHeight = 200;
        content.Children.Add(preview);
        if (entry.Tags.Count != 0 || entry.Note.Length != 0)
            content.Children.Add(new TextBlock { Text = string.Join("  ·  ", entry.Tags.Append(entry.Note).Where(text => text.Length > 0)),
                TextTrimming = TextTrimming.CharacterEllipsis });
        return content;
    }

    private async Task<ClipboardEntry?> ReadVisibleAsync(ClipboardEntry summary)
    {
        var entry = await workspace.GetAsync(summary.Id);
        return IsVisible && entry is { IsUnavailable: false } &&
            !PrivacyMaskingPolicy.ShouldMask(entry, currentSettings(), model.RevealedId == entry.Id) ? entry : null;
    }

    private Button DetailAction(string key, Func<Task> action)
    {
        var button = new Button { Content = presentation.Text(key) };
        button.Click += async (_, _) => await RunAsync(action);
        return button;
    }

    private TextBox? activeNote, activeTags;
    private Action<bool>? toggleAnnotation;
    private ScrollViewer? imageZoomViewer;
    private bool EditingAnnotation => activeNote?.FocusState is FocusState.Keyboard or FocusState.Pointer or FocusState.Programmatic ||
        activeTags?.FocusState is FocusState.Keyboard or FocusState.Pointer or FocusState.Programmatic;

    private void TagsAnnotationClick(object sender, RoutedEventArgs args) => toggleAnnotation?.Invoke(true);
    private void NoteAnnotationClick(object sender, RoutedEventArgs args) => toggleAnnotation?.Invoke(false);
    private async void TranslateClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(TranslateAsync);
    private async void OpenClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(async entry =>
    {
        if (await ReadVisibleAsync(entry) is { } full) await OpenEntryAsync(full);
    });
    private async void SaveImageClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(async entry =>
    {
        if (await ReadVisibleAsync(entry) is { ContentType: ClipboardContentType.Image } full)
            await SaveFileAsync(full.Content, true);
    });

    private void SetPreview(FrameworkElement? content, ScrollViewer? imageViewer = null)
    {
        imageZoomViewer = imageViewer;
        Preview.Content = content;
        UpdateActions();
    }

    private void ZoomClick(object sender, RoutedEventArgs args)
    {
        if (imageZoomViewer is not { } viewer) return;
        var zoom = new Slider { Width = 160, Minimum = 0.25, Maximum = 4, StepFrequency = 0.05, Value = viewer.ZoomFactor };
        var level = new TextBlock { Text = viewer.ZoomFactor.ToString("P0"), VerticalAlignment = VerticalAlignment.Center };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(zoom, presentation.Text("ZoomIn"));
        zoom.ValueChanged += (_, args) =>
        {
            viewer.ChangeView(null, null, (float)args.NewValue, true);
            level.Text = args.NewValue.ToString("P0");
        };
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        controls.Children.Add(zoom);
        controls.Children.Add(level);
        var flyout = new Flyout { Content = controls, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Top };
        DispatcherQueue.TryEnqueue(() =>
        {
            if (IsVisible && imageZoomViewer == viewer) flyout.ShowAt(PreviewMenuButton);
        });
    }

    private void AddAnnotationEditor(StackPanel panel, ClipboardEntry entry)
    {
        var note = new TextBox { Header = presentation.Text("Note"), Text = entry.Note, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        var tags = new TextBox { Header = presentation.Text("Tags"), Text = string.Join(", ", entry.Tags),
            PlaceholderText = presentation.Text("TagHint"), Visibility = Visibility.Collapsed };
        string savedNote = note.Text, savedTags = tags.Text;
        long id = entry.Id;
        bool saving = false;
        bool Dirty() => note.Text != savedNote || tags.Text != savedTags;
        var save = new Button { Content = presentation.Text("Save"), IsEnabled = false, Visibility = Visibility.Collapsed };
        save.Click += async (_, _) => await RunAsync(CommitAsync);
        void Toggle(bool editTags)
        {
            var field = editTags ? tags : note;
            field.Visibility = field.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
            save.Visibility = tags.Visibility == Visibility.Visible || note.Visibility == Visibility.Visible
                ? Visibility.Visible : Visibility.Collapsed;
            if (field.Visibility == Visibility.Visible)
            {
                panel.UpdateLayout();
                field.Focus(FocusState.Programmatic);
                if (field == tags) field.SelectAll(); else field.SelectionStart = field.Text.Length;
                field.StartBringIntoView();
            }
            else if (Dirty()) _ = RunAsync(CommitAsync);
        }
        panel.Children.Add(tags);
        panel.Children.Add(note);
        panel.Children.Add(save);
        panel.Loaded += (_, _) =>
        {
            activeNote = note;
            activeTags = tags;
            toggleAnnotation = Toggle;
            if (!closed) UpdateActions();
        };
        panel.Unloaded += (_, _) =>
        {
            if (!ReferenceEquals(activeNote, note)) return;
            activeNote = activeTags = null;
            toggleAnnotation = null;
            if (!closed) UpdateActions();
        };
        foreach (var field in new[] { note, tags })
        {
            field.TextChanged += (_, _) => save.IsEnabled = !saving && Dirty();
            field.PreviewKeyDown += async (_, args) =>
            {
                if (args.Key != global::Windows.System.VirtualKey.Enter ||
                    !Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(global::Windows.System.VirtualKey.Control)
                        .HasFlag(global::Windows.UI.Core.CoreVirtualKeyStates.Down)) return;
                args.Handled = true;
                await RunAsync(CommitAsync);
            };
            field.LostFocus += (_, _) => DispatcherQueue.TryEnqueue(async () =>
            {
                if (!closed && note.FocusState == FocusState.Unfocused && tags.FocusState == FocusState.Unfocused && Dirty())
                    await RunAsync(CommitAsync);
            });
        }

        async Task CommitAsync()
        {
            if (!Dirty() || saving || closed) return;
            saving = true;
            save.IsEnabled = false;
            string nextNote = note.Text, nextTags = tags.Text;
            try
            {
                var normalized = TagPolicy.Normalize(nextTags.Split([',', '，', '\n'], StringSplitOptions.TrimEntries));
                long updated = await workspace.AnnotateAsync(id, nextNote, normalized);
                if (updated != id && model.Selected?.Id == id) model.PreferSelection(updated, entry);
                id = updated;
                savedNote = nextNote;
                savedTags = nextTags;
                await HistoryChangedAsync();
            }
            finally { saving = false; save.IsEnabled = Dirty(); }
        }
    }

    private async Task<(FrameworkElement Content, ScrollViewer? ImageViewer)> BuildDetailAsync(ClipboardEntry entry)
    {
        var preview = await ClipboardPreview.CreateAsync(entry, 1000, presentation);
        var panel = new StackPanel
        {
            Spacing = 6,
            Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
        };
        ScrollViewer? imageViewer = null;
        if (preview is Image image)
        {
            image.Stretch = Stretch.Uniform;
            var fit = new Viewbox { Child = image, Stretch = Stretch.Uniform };
            var viewer = new ScrollViewer
            {
                Content = fit, ZoomMode = ZoomMode.Enabled,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                MinZoomFactor = 0.25f, MaxZoomFactor = 4
            };
            fit.SetBinding(FrameworkElement.MaxWidthProperty, new Binding { Source = viewer, Path = new PropertyPath(nameof(viewer.ViewportWidth)) });
            fit.SetBinding(FrameworkElement.MaxHeightProperty, new Binding { Source = viewer, Path = new PropertyPath(nameof(viewer.ViewportHeight)) });
            imageViewer = viewer;
        }
        else
        {
            panel.Children.Add(preview);
        }
        if (TryGetWebAddress(entry.Content) is { } webAddress)
        {
            panel.AddHandler(UIElement.PointerPressedEvent, new Microsoft.UI.Xaml.Input.PointerEventHandler(async (_, args) =>
            {
                if (!args.GetCurrentPoint(panel).Properties.IsMiddleButtonPressed) return;
                args.Handled = true;
                await RunAsync(async () =>
                {
                    OpenWith(webAddress, currentSettings().OpenWith(ClipboardContentType.Url));
                    await RecordOpenedAsync(entry, openedFileLifetime.Token);
                });
            }), true);
        }
        if (entry.ContentType is ClipboardContentType.File or ClipboardContentType.Video && preview is StackPanel files)
        {
            foreach (var row in files.Children.OfType<StackPanel>())
            {
                if (row.Children.Count != 1 || row.Children[0] is not TextBlock { Text: var path }) continue;
                var tools = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
                bool directory = Directory.Exists(path);
                tools.Children.Add(DetailAction("OpenFile", () => OpenEntryAsync(entry with { Content = path })));
                tools.Children.Add(DetailAction("RevealFile", () => { RevealFile(path, directory); return Task.CompletedTask; }));
                if (!directory) tools.Children.Add(DetailAction("SaveAs", () => SaveFileAsync(path, false)));
                row.Children.Add(tools);
                if (!directory && await ReadTextFileAsync(path, openedFileLifetime.Token) is { } sample)
                    row.Children.Add(new TextBlock { Text = sample.Text + (sample.Truncated ? "…" : ""), MaxHeight = 160,
                        TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                if (closed || !ReferenceEquals(model.Detail, entry)) break;
            }
        }
        if (entry.Tags.Count != 0 || entry.Note.Length != 0)
        {
            var annotation = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true,
                Text = string.Join(Environment.NewLine, new[]
                {
                    entry.Tags.Count == 0 ? "" : presentation.Text("Tags") + "  " + string.Join(" · ", entry.Tags),
                    entry.Note.Length == 0 ? "" : presentation.Text("Note") + "  " + entry.Note
                }.Where(line => line.Length != 0)) };
            panel.Children.Add(annotation);
        }
        AddAnnotationEditor(panel, entry);
        var details = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        if (imageViewer is null) return (details, null);

        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.Children.Add(imageViewer);
        Grid.SetRow(details, 1);
        layout.Children.Add(details);
        // Keep long notes and the annotation editor from consuming the image viewport.
        layout.SizeChanged += (_, args) => details.MaxHeight = args.NewSize.Height / 2;
        return (layout, imageViewer);
    }

    private async Task TranslateAsync(ClipboardEntry entry)
    {
        if (await ReadVisibleAsync(entry) is not { } full || !full.ContentType.IsText()) return;
        var target = new ComboBox { Header = presentation.Text("TranslateTargetLanguage") };
        string[] languages = ["auto", "zh-CN", "en", "zh-TW"];
        target.ItemsSource = new[] { presentation.Text("Automatic"), "简体中文", "English", "繁體中文" };
        target.SelectedIndex = Math.Max(0, Array.IndexOf(languages, currentSettings().Get(SettingsViewModel.TranslateTarget)));
        var output = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        var content = new StackPanel { Spacing = 8 };
        content.Children.Add(target);
        content.Children.Add(new ScrollViewer { Content = output, MaxHeight = 260 });
        var dialog = new ContentDialog { Title = presentation.Text("Translation"),
            Content = content, PrimaryButtonText = presentation.Text("CopyTranslation"), IsPrimaryButtonEnabled = false,
            CloseButtonText = presentation.Text("Close") };
        CancellationTokenSource? work = null;
        async Task Translate()
        {
            work?.Cancel();
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(openedFileLifetime.Token);
            work = pending;
            dialog.IsPrimaryButtonEnabled = false;
            output.Text = presentation.Text("Loading");
            try
            {
                string text = await new GoogleTranslateService().TranslateAsync(full.Content, languages[target.SelectedIndex], pending.Token);
                if (pending.IsCancellationRequested) return;
                output.Text = text;
                dialog.IsPrimaryButtonEnabled = true;
            }
            catch (OperationCanceledException) when (pending.IsCancellationRequested) { }
            catch (Exception) { if (!pending.IsCancellationRequested) output.Text = presentation.Text("TranslationFailed"); }
            finally { if (ReferenceEquals(work, pending)) work = null; }
        }
        target.SelectionChanged += async (_, _) => await Translate();
        dialog.Opened += async (_, _) => await Translate();
        dialog.Closed += (_, _) => work?.Cancel();
        if (await ShowHistoryDialogAsync(dialog) == ContentDialogResult.Primary) await copyText(output.Text);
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

}
