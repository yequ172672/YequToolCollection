using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow : Window
{
    private readonly HistoryWorkspace workspace;
    private readonly HistoryViewModel model;
    private readonly Presentation presentation;
    private readonly Func<long?, bool, bool, Task> paste;
    private readonly Func<ClipboardEntry, string, Task> pasteLink;
    private readonly Func<ClipboardEntry, Task> save;
    private readonly Action showSettings;
    private readonly Func<string, string, Task> saveOption;
    private readonly PasteQueueService queue;
    private readonly Func<string, Task> copyText;
    private readonly Func<uint, uint, long?, string?, Task?> localShortcut;
    private readonly Func<AppSettings> currentSettings;
    private readonly HistoryPlacement placement;
    private readonly TierStorage profile;
    private readonly Func<ClipboardSnapshot, Task> sendPickerPayload;
    private readonly Dictionary<long, StickerWindow> stickers = [];
    private CompactPreviewWindow? compact;
    private TagManagerWindow? tags;
    private IReadOnlyDictionary<string, string?> tagColors = new Dictionary<string, string?>();
    private EmojiPanelWindow? emoji;
    private bool selecting;
    private bool closed;
    private bool composing;
    private int actionsInProgress;
    private string? statusKey;
    private bool wasActivated;
    private readonly DispatcherTimer hoverTimer = new() { Interval = TimeSpan.FromMilliseconds(130) };
    private HistoryCard? hoverCard;

    internal HistoryWindow(HistoryWorkspace workspace, Presentation presentation,
        Func<long?, bool, bool, Task> paste, Func<ClipboardEntry, string, Task> pasteLink,
        Func<ClipboardEntry, Task> save, Action showSettings, Func<AppSettings> currentSettings,
        TierStorage profile, Func<ClipboardSnapshot, Task> sendPickerPayload, HistoryPlacement placement,
        Func<string, string, Task> saveOption, PasteQueueService queue, Func<string, Task> copyText,
        Func<uint, uint, long?, string?, Task?> localShortcut)
    {
        this.workspace = workspace;
        this.presentation = presentation;
        this.paste = paste;
        this.pasteLink = pasteLink;
        this.save = save;
        this.showSettings = showSettings;
        this.currentSettings = currentSettings;
        this.profile = profile;
        this.sendPickerPayload = sendPickerPayload;
        this.placement = placement;
        this.saveOption = saveOption;
        this.queue = queue;
        this.copyText = copyText;
        this.localShortcut = localShortcut;
        model = new(workspace.BrowseAsync, workspace.GetAsync);
        InitializeComponent();
        WindowChrome.UsePanel(this, Root);
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsResizable = true;
            presenter.IsAlwaysOnTop = true;
        }
        var appWindow = AppWindow;
        global::Windows.Foundation.TypedEventHandler<AppWindow, AppWindowClosingEventArgs> onClosing = (_, _) =>
        {
            RememberPlacement();
            ReleaseSettingsWindow();
        };
        appWindow.Closing += onClosing;
        ConfigureHistoryInput();
        Clips.ItemsSource = model.Items;
        SearchBox.TextCompositionStarted += (_, _) => { composing = true; model.BeginComposition(); };
        SearchBox.TextCompositionEnded += async (_, _) => { composing = false; await model.EndCompositionAsync(SearchBox.Text); };
        model.PropertyChanged += ModelChanged;
        presentation.LanguageChanged += RefreshText;
        presentation.ThemeChanged += RefreshTheme;
        Closed += (_, _) =>
        {
            closed = true;
            appWindow.Closing -= onClosing;
            StopHover();
            StopOpenedFileWatches();
            foreach (var path in openedFiles) DeleteExport(path);
            IsVisible = false;
            model.PropertyChanged -= ModelChanged;
            model.Dispose();
            presentation.LanguageChanged -= RefreshText;
            presentation.ThemeChanged -= RefreshTheme;
            CloseSensitivePreviews();
            foreach (var sticker in stickers.Values.ToArray()) sticker.Close();
            tags?.Close();
            emoji?.Close();
        };
        RefreshText();
        RefreshTheme();
        UpdateActions();
    }

    private sealed record TagOption(string? Tag, string Label)
    {
        public override string ToString() => Label;
    }

    public bool IsVisible { get; private set; }

    private sealed record FilterOption(ClipboardContentType? Type, string Label)
    {
        public override string ToString() => Label;
    }

    internal bool WinVPaste { get; private set; }

    internal async Task ShowPanelAsync(bool focusSearch, bool winV = false)
    {
        WinVPaste = winV;
        wasActivated = false;
        if (!IsVisible) placement.Arrange(AppWindow, SettingsViewModel.InitialPlacement(currentSettings()));
        ApplyLayout();
        if (focusSearch) SearchRow.Visibility = Visibility.Visible;
        IsVisible = true;
        Activate();
        Win32Windows.ActivateWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
        Title = AppWindow.Title = Heading.Text = presentation.Text("History");
        if (SearchRow.Visibility == Visibility.Visible) FocusSearch();
        else
        {
            if (SearchBox.Text.Length != 0) SearchBox.Text = "";
            Clips.Focus(FocusState.Programmatic);
        }
        await model.SortAsync(CurrentSort());
        if (!IsVisible) return;
        await Task.WhenAll(model.ShowAsync(), RefreshTagsAsync());
    }

    internal void HidePanel()
    {
        if (!IsVisible) return;
        if (historyDialog is { } dialog)
        {
            if (!hideAfterDialog)
            {
                hideAfterDialog = true;
                if (historyDialogOpened) dialog.Hide();
            }
            return;
        }
        RememberPlacement();
        StopHover();
        cancelImagePan?.Invoke();
        composing = false;
        IsVisible = false;
        model.Hide();
        CloseSensitivePreviews();
        AppWindow.Hide();
        ReleaseSettingsWindow();
    }

    private void RememberPlacement()
    {
        if (IsVisible && SettingsViewModel.InitialPlacement(currentSettings()) == "remembered")
            placement.Remember(AppWindow.Position, AppWindow.Size, WindowChrome.RasterizationScale(this));
    }

    private void CloseSensitivePreviews()
    {
        compact?.Close();
        foreach (var sticker in stickers.Values.Where(sticker => sticker.Sensitive).ToArray()) sticker.Close();
    }

    internal async Task RefreshAsync()
    {
        if (!IsVisible || EditingAnnotation) return;
        await Task.WhenAll(model.RefreshAsync(), RefreshTagsAsync());
        if (tags != null) await tags.RefreshCurrentAsync();
    }

    internal void QueueChanged() => UpdateActions();

    internal async Task SettingsChangedAsync()
    {
        model.HideReveal();
        tags?.Close();
        CloseSensitivePreviews();
        StopHover();
        ApplyLayout();
        RefreshLayoutLabels();
        RefreshTheme();
        await model.SortAsync(CurrentSort());
        await RefreshAsync();
    }

    internal void SetStatus(string? key)
    {
        statusKey = key;
        Status.Text = key is null ? "" : presentation.Text(key);
    }

    private void RefreshTheme()
    {
        presentation.ApplyTo(Root);
        var settings = currentSettings();
        bool acrylic = settings.Enabled(SettingsViewModel.Translucency) &&
            Microsoft.UI.Composition.SystemBackdrops.DesktopAcrylicController.IsSupported() &&
            !new global::Windows.UI.ViewManagement.AccessibilitySettings().HighContrast;
        if (acrylic && SystemBackdrop is not Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop)
            SystemBackdrop = new Microsoft.UI.Xaml.Media.DesktopAcrylicBackdrop();
        if (!acrylic) SystemBackdrop = null;
        Surface.Opacity = acrylic ? Math.Clamp(settings.Integer(SettingsViewModel.SurfaceOpacity, 50), 20, 100) / 100d : 1;
    }

    private void RefreshText()
    {
        Title = AppWindow.Title = Heading.Text = presentation.Text("History");
        AutomationProperties.SetName(CloseButton, presentation.Text("Hide"));
        AutomationProperties.SetName(TypeFilter, presentation.Text("ContentType"));
        AutomationProperties.SetName(TagFilter, presentation.Text("FilterTag"));
        AutomationProperties.SetName(SearchBox, presentation.Text("Search"));
        AutomationProperties.SetName(SettingsButton, presentation.Text("Settings"));
        AutomationProperties.SetName(TagsButton, presentation.Text("TagManager"));
        AutomationProperties.SetName(EmojiButton, presentation.Text("EmojiPanel"));
        SearchBox.PlaceholderText = presentation.Text("SearchHint");
        PreviewHeading.Text = presentation.Text("Preview");
        AutomationProperties.SetName(PreviewMenuButton, HistoryCard.MoreActionsLabel(presentation));
        PasteButton.Text = presentation.Text("Paste");
        CopyButton.Content = presentation.Text("Copy");
        EditButton.Content = presentation.Text("Edit");
        MoreButton.Content = presentation.Text("LoadMore");
        NewButton.Content = presentation.Text("NewClip");
        SettingsLabel.Text = presentation.Text("Settings");
        TagsLabel.Text = presentation.Text("TagManager");
        EmojiLabel.Text = presentation.Text("EmojiPanel");
        CompactButton.Text = presentation.Text("Compact");
        AnnotationButton.Content = presentation.Text("Tags");
        NoteButton.Content = presentation.Text("Note");
        TranslateButton.Content = presentation.Text("Translate");
        SaveImageButton.Content = presentation.Text("Save");
        AutomationProperties.SetName(SaveImageButton, presentation.Text("SaveAs"));
        OpenButton.Text = presentation.Text("OpenDefault");
        ZoomButton.Text = presentation.Text("ZoomIn");
        StickerButton.Text = presentation.Text("Sticker");
        FavoriteButton.Text = presentation.Text("SaveEmojiFavorite");
        DeleteButton.Text = presentation.Text("Delete");
        SetStatus(statusKey);
        RefreshLayoutLabels();
        ClipboardContentType[] types =
        [
            ClipboardContentType.Text, ClipboardContentType.Image, ClipboardContentType.File, ClipboardContentType.Url,
            ClipboardContentType.Code, ClipboardContentType.Video, ClipboardContentType.RichText
        ];
        var options = new[] { new FilterOption(null, presentation.Text("All")) }.Concat(
            types.Select(type => new FilterOption(type, presentation.Text(type.ToString())))).ToArray();
        selecting = true;
        TypeFilter.ItemsSource = options;
        TypeFilter.SelectedItem = options.First(option => option.Type == model.TypeFilter);
        selecting = false;
        UpdateActions();
        _ = RunAsync(RefreshTagsAsync);
        _ = RefreshPreviewAsync();
    }

    private async void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(model.Selected))
        {
            selecting = true;
            Clips.SelectedItem = model.Selected;
            selecting = false;
            RefreshCards();
        }
        if (args.PropertyName is nameof(model.RevealedId) or nameof(model.QuickSlots)) RefreshCards();
        if (args.PropertyName is nameof(model.Detail) or nameof(model.RevealedId)) await RefreshPreviewAsync();
        if (args.PropertyName == nameof(model.Error) && model.Error != null) SetStatus(model.Error);
        UpdateActions();
    }

    private void UpdateActions()
    {
        Empty.Visibility = model.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = presentation.Text(model.IsLoading ? "Loading" : "EmptyHistory");
        bool selected = model.Selected != null && !model.IsLoading;
        PreviewMenuButton.IsEnabled = PasteButton.IsEnabled = CopyButton.IsEnabled = PinButton.IsEnabled = DeleteButton.IsEnabled = selected;
        bool revealed = model.Selected is { } choice &&
            (!PrivacyMaskingPolicy.ShouldMask(choice, currentSettings()) || model.RevealedId == choice.Id);
        EditButton.IsEnabled = CompactButton.IsEnabled = OpenButton.IsEnabled = selected && revealed;
        StickerButton.IsEnabled = selected && revealed && model.Selected is { } st && (st.ContentType.IsText() || st.ContentType == ClipboardContentType.Image);
        AnnotationButton.IsEnabled = NoteButton.IsEnabled = selected && revealed && activeNote != null;
        TranslateButton.IsEnabled = selected && revealed && model.Selected?.ContentType.IsText() == true;
        SaveImageButton.Visibility = model.Selected?.ContentType == ClipboardContentType.Image ? Visibility.Visible : Visibility.Collapsed;
        SaveImageButton.IsEnabled = selected && revealed;
        ZoomButton.IsEnabled = selected && revealed && imageZoomViewer != null;
        FavoriteButton.IsEnabled = selected && revealed && model.Selected?.ContentType == ClipboardContentType.Image;
        PinButton.Text = presentation.Text(model.Selected?.IsPinned == true ? "Unpin" : "Pin");
        int queued = queue.Items.Count;
        QueueButton.Visibility = queued == 0 ? Visibility.Collapsed : Visibility.Visible;
        QueueButton.Content = string.Format(presentation.Text("Queued"), queued);
        MoreButton.IsEnabled = model.HasMore && !model.IsLoading;
        var filter = ReadClearFilter();
        ClearButton.IsEnabled = filter is not null && !model.IsLoading;
        string scope = filter is null ? "" : ClearScope(filter);
        string clearLabel = scope.Length > 0 ? string.Format(presentation.Text("ClearHistoryScope"), scope) : presentation.Text("ClearHistory");
        AutomationProperties.SetName(ClearButton, clearLabel);
        ToolTipService.SetToolTip(ClearButton, clearLabel);
    }

    private async Task RefreshPreviewAsync()
    {
        if (closed || !IsVisible || DetailPane.Visibility != Visibility.Visible || model.Detail is not { } entry)
        {
            if (!closed) SetPreview(null);
            return;
        }
        if (PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) && model.RevealedId != entry.Id)
        {
            var reveal = new Button { Content = presentation.Text("Reveal") };
            reveal.Click += (_, _) => model.Reveal();
            SetPreview(reveal);
            return;
        }
        try
        {
            var (preview, imageViewer, cancelPan) = await BuildDetailAsync(entry);
            if (!closed && IsVisible && SplitOption.IsOn && ReferenceEquals(model.Detail, entry) &&
                (!PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) || model.RevealedId == entry.Id))
                SetPreview(preview, imageViewer, cancelPan);
        }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
        {
            if (!closed && IsVisible && SplitOption.IsOn && ReferenceEquals(model.Detail, entry) &&
                (!PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) || model.RevealedId == entry.Id))
                SetPreview(new TextBlock { Text = presentation.Text("Unavailable") });
        }
    }

    private async void SearchChanged(object sender, TextChangedEventArgs args)
    {
        if (!composing) await model.SearchAsync(SearchBox.Text);
    }

    private async void FilterChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!selecting && TypeFilter.SelectedItem is FilterOption option)
            await model.FilterAsync(option.Type, (TagFilter.SelectedItem as TagOption)?.Tag);
    }

    private async Task RefreshTagsAsync()
    {
        if (!IsVisible || closed) return;
        var saved = await workspace.TagsAsync(CancellationToken.None);
        if (!IsVisible || closed) return;
        tagColors = saved.ToDictionary(tag => tag.Name, tag => tag.Color, StringComparer.Ordinal);
        RefreshCards();
        var options = new[] { new TagOption(null, presentation.Text("AllTags")) }.Concat(
            saved.Select(tag => new TagOption(tag.Name, tag.Name))).ToArray();
        var selected = options.FirstOrDefault(option => option.Tag == model.TagFilter) ?? options[0];
        selecting = true;
        TagFilter.ItemsSource = options;
        TagFilter.SelectedItem = selected;
        selecting = false;
        if (selected.Tag != model.TagFilter) await model.FilterAsync(model.TypeFilter, selected.Tag);
    }

    private async Task HistoryChangedAsync()
    {
        await RefreshTagsAsync();
        await model.RefreshAsync();
    }

    private async void SelectClip(object sender, SelectionChangedEventArgs args)
    {
        if (!selecting && !model.IsLoading && Clips.SelectedItem is ClipboardEntry entry) await model.SelectAsync(entry);
    }

    private void DismissClick(object sender, RoutedEventArgs args) => HidePanel();
    private void SettingsClick(object sender, RoutedEventArgs args) => OpenSettings();
    private async void LoadMore(object sender, RoutedEventArgs args) => await model.LoadMoreAsync();
    private async void PasteClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(entry => paste(entry.Id, false, false));
    private async void CopyClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(entry => paste(entry.Id, false, true));
    private async void PinClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(PinAsync);

    private async Task PinAsync(ClipboardEntry entry)
    {
        long savedId = await workspace.PinAsync(entry.Id, !entry.IsPinned);
        if (savedId != entry.Id) model.PreferSelection(savedId, entry);
        await model.RefreshAsync();
    }
    private async void EditClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(EditEntryAsync);

    private async Task EditEntryAsync(ClipboardEntry summary)
    {
        var entry = await ReadVisibleAsync(summary);
        if (entry is null || await EditManualClipAsync(entry) is not { } updated) return;
        long id = await workspace.SaveManualEditAsync(entry, updated);
        if (id != entry.Id) model.PreferSelection(id, entry);
        await model.RefreshAsync();
    }
    private async void NewClick(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (await EditManualClipAsync() is not { } entry) return;
        await save(entry);
        await model.RefreshAsync();
    });

    private async Task<ClipboardEntry?> EditManualClipAsync(ClipboardEntry? entry = null)
    {
        var dialog = new ManualClipDialog(this, presentation, entry);
        return await ShowHistoryDialogAsync(dialog) == ContentDialogResult.Primary ? dialog.Draft : null;
    }

    private async void TagsClick(object sender, RoutedEventArgs args) => await RunAsync(OpenTagsAsync);

    private async Task OpenTagsAsync()
    {
        if (tags == null)
        {
            tags = new(presentation, workspace, HistoryChangedAsync, currentSettings, id => paste(id, false, false), copyText, saveOption);
            tags.Closed += (_, _) => tags = null;
            KeepAboveHistory(tags);
        }
        tags.Activate();
        await tags.RefreshAsync(model.TagFilter);
    }

    private async void EmojiClick(object sender, RoutedEventArgs args) => await RunAsync(OpenEmojiAsync);

    private async Task OpenEmojiAsync()
    {
        if (emoji == null)
        {
            emoji = new(presentation, profile, sendPickerPayload, currentSettings().Get("app.emoji_panel_tab"), saveOption);
            emoji.Closed += (_, _) => emoji = null;
            KeepAboveHistory(emoji);
        }
        emoji.Activate();
        await emoji.LoadAsync();
    }

    internal async Task VerifyAuxiliaryWindowsAsync(long id, long imageId)
    {
        await model.RefreshAsync();
        var entry = model.Items.Single(item => item.Id == id);
        await VerifyHistoryCardsAsync(imageId, id);
        await model.SelectAsync(entry);
        await OpenTagsAsync();
        if (tags?.AppWindow.IsVisible != true) throw new InvalidOperationException("The Clipboard tag manager did not open.");
        await OpenEmojiAsync();
        if (emoji?.AppWindow.IsVisible != true) throw new InvalidOperationException("The Clipboard emoji picker did not open.");
        await OpenPreviewAsync(entry, sticker: false);
        if (compact?.AppWindow.IsVisible != true) throw new InvalidOperationException("The compact preview did not open.");
        OpenSettings();
        if (settingsWindow?.AppWindow.IsVisible != true) throw new InvalidOperationException("Clipboard settings did not open.");
        VerifyAuxiliaryZOrder(tags);
        VerifyAuxiliaryZOrder(emoji);
        VerifyAuxiliaryZOrder(compact);
        VerifyAuxiliaryZOrder(settingsWindow);
        await ShowPanelAsync(focusSearch: false);
        VerifyAuxiliaryZOrder(tags);
        VerifyAuxiliaryZOrder(emoji);
        VerifyAuxiliaryZOrder(compact);
        VerifyAuxiliaryZOrder(settingsWindow);
        tags.Close();
        emoji.Close();
        compact.Close();
        var settings = settingsWindow;
        HidePanel();
        VerifySettingsDetached(settings);
        await ShowPanelAsync(focusSearch: false);
        await OpenPreviewAsync(entry, sticker: true);
        if (!stickers.TryGetValue(id, out var sticker) || !sticker.AppWindow.IsVisible)
            throw new InvalidOperationException("The Clipboard sticker did not open.");
        sticker.Close();
        await SaveAnnotationAsync(entry.Id, "Updated Clipboard smoke note", ["WinUI smoke", "Annotation"]);
        if (await workspace.GetAsync(entry.Id) is not { Note: "Updated Clipboard smoke note" } annotated ||
            !annotated.Tags.Contains("Annotation"))
            throw new InvalidOperationException("Clipboard notes and tags did not persist.");
        await model.FilterAsync(ClipboardContentType.Text, "Annotation");
        if (model.Items.Single().Id != id || ReadClearFilter() is not { Tag: "Annotation", PreserveNotes: false })
            throw new InvalidOperationException("The tag did not scope the Clipboard history and clear action.");
        await model.FilterAsync(null, null);
        await RefreshTagsAsync();
        await VerifyClearAsync(id);
        var missingFile = await ClipboardPreview.CreateAsync(new ClipboardEntry
        {
            ContentType = ClipboardContentType.File, Content = Path.Combine(profile.DirectoryPath, "missing.txt")
        }, 600, presentation);
        if (missingFile is not StackPanel files || files.Children.Single() is not StackPanel row ||
            row.Children.LastOrDefault() is not TextBlock missing || missing.Text != presentation.Text("Missing"))
            throw new InvalidOperationException("Clipboard file preview did not mark the missing attachment.");

        var rich = await ClipboardPreview.CreateAsync(new ClipboardEntry
        {
            ContentType = ClipboardContentType.RichText, Content = "Formatted sample",
            HtmlContent = "<b>Formatted</b> sample<script>ignored script</script><img src='https://example.invalid/beacon'>"
        }, 600, presentation);
        if (rich is not RichTextBlock document || document.Blocks.Single() is not Paragraph paragraph ||
            string.Concat(paragraph.Inlines.OfType<Run>().Select(run => run.Text)) != "Formatted sample")
            throw new InvalidOperationException("Clipboard rich preview did not render the local text.");
    }

    private async void FavoriteClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(FavoriteAsync);

    private async Task FavoriteAsync(ClipboardEntry summary)
    {
        if (await workspace.GetAsync(summary.Id) is not { ContentType: ClipboardContentType.Image } entry ||
            closed || !IsVisible || (PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) && model.RevealedId != entry.Id)) return;
        await Task.Run(() => entry.Content.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            ? profile.EmojiFavorites.SaveDataUrl(entry.Content) : profile.EmojiFavorites.SaveFile(entry.Content));
        SetStatus("EmojiFavoriteSaved");
    }

    private async void CompactClick(object sender, RoutedEventArgs args) =>
        await PerformSelectedAsync(entry => OpenPreviewAsync(entry, sticker: false));

    private async void StickerClick(object sender, RoutedEventArgs args) =>
        await PerformSelectedAsync(entry => OpenPreviewAsync(entry, sticker: true));

    private async Task OpenPreviewAsync(ClipboardEntry summary, bool sticker)
    {
        if (sticker && stickers.TryGetValue(summary.Id, out var existing)) { existing.Activate(); return; }
        if (await workspace.GetAsync(summary.Id) is not { } entry || closed || !IsVisible) return;
        if (PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) && model.RevealedId != entry.Id) return;
        var preview = sticker ? await ClipboardPreview.CreateAsync(entry, 1200, presentation) : await CompactBodyAsync(entry);
        if (closed || !IsVisible || (PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) && model.RevealedId != entry.Id)) return;
        if (sticker)
        {
            var window = new StickerWindow(presentation, preview, () => paste(entry.Id, false, true), owner => SaveFileAsync(entry.Content, true, owner), TagPolicy.IsSensitive(entry.Tags));
            if (!stickers.TryAdd(entry.Id, window)) { window.Close(); return; }
            window.Closed += (_, _) => stickers.Remove(entry.Id);
            window.Activate();
        }
        else
        {
            compact?.Close();
            compact = new(presentation, "Preview", preview);
            compact.Closed += (_, _) => compact = null;
            KeepAboveHistory(compact);
            compact.Activate();
        }
    }

    private async Task EditAnnotationAsync(ClipboardEntry summary)
    {
        if (await workspace.GetAsync(summary.Id) is not { } entry || closed || !IsVisible ||
            (PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()) && model.RevealedId != entry.Id)) return;
        var note = new TextBox { Header = presentation.Text("Note"), Text = entry.Note, AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap, MinHeight = 72 };
        var tagInput = new TextBox { Header = presentation.Text("Tags"), Text = string.Join(", ", entry.Tags),
            PlaceholderText = presentation.Text("TagHint") };
        var panel = new StackPanel { Spacing = 10 };
        panel.Children.Add(note);
        panel.Children.Add(tagInput);
        var dialog = new ContentDialog
        {
            Title = presentation.Text("Tags") + " · " + presentation.Text("Note"), Content = panel,
            PrimaryButtonText = presentation.Text("Save"), CloseButtonText = presentation.Text("Cancel")
        };
        if (await ShowHistoryDialogAsync(dialog) != ContentDialogResult.Primary) return;
        var tags = TagPolicy.Normalize(tagInput.Text.Split([',', '，', '\n'], StringSplitOptions.TrimEntries)).ToArray();
        await SaveAnnotationAsync(entry.Id, note.Text, tags);
    }

    private async Task SaveAnnotationAsync(long id, string note, string[] tags)
    {
        long savedId = await workspace.AnnotateAsync(id, note, tags);
        if (savedId != id && model.Selected is { } selected && selected.Id == id)
            model.PreferSelection(savedId, selected);
        await HistoryChangedAsync();
    }

    private HistoryClearFilter? ReadClearFilter() =>
        HistoryWorkspace.ToolbarClearFilter(model.TypeFilter, model.TagFilter, model.SearchText);

    private string ClearScope(HistoryClearFilter filter) => string.Join(" · ",
        new[] { filter.Tag, filter.ContentType is { } type ? presentation.Text(type.ToString()) : null }.OfType<string>());

    private async void ClearClick(object sender, RoutedEventArgs args) => await RunAsync(async () =>
    {
        if (ReadClearFilter() is not { } filter) return;
        string title = presentation.Text(filter.Tag is null ? "ClearHistory" : "ForceClearHistory");
        string message = presentation.Text(filter.Tag is null ? "ClearToolbarConfirm" : "ForceClearTagConfirm");
        string label = ClearScope(filter);
        var dialog = new ContentDialog
        {
            Title = title, Content = label.Length == 0 ? message : label + "\n\n" + message,
            PrimaryButtonText = title, CloseButtonText = presentation.Text("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        if (await ShowHistoryDialogAsync(dialog) != ContentDialogResult.Primary) return;
        int removed = await workspace.ClearAsync(filter);
        Status.Text = string.Format(presentation.Text("ClearToolbarResult"), removed);
        await HistoryChangedAsync();
    });

    private async void DeleteClick(object sender, RoutedEventArgs args) => await PerformSelectedAsync(DeleteAsync);

    private async Task DeleteAsync(ClipboardEntry entry)
    {
        var confirm = new ContentDialog
        {
            Title = presentation.Text("Delete"),
            PrimaryButtonText = presentation.Text("Delete"), CloseButtonText = presentation.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await ShowHistoryDialogAsync(confirm) != ContentDialogResult.Primary) return;
        if (stickers.TryGetValue(entry.Id, out var sticker)) sticker.Close();
        compact?.Close();
        await workspace.DeleteAsync(entry.Id);
        await model.RefreshAsync();
    }

    private Task PerformSelectedAsync(Func<ClipboardEntry, Task> action) =>
        Clips.SelectedItem is ClipboardEntry selected ? RunAsync(() => action(selected)) : Task.CompletedTask;

    private ContentDialog? historyDialog;
    private bool historyDialogOpened;
    private bool hideAfterDialog;

    private async Task<ContentDialogResult> ShowHistoryDialogAsync(ContentDialog dialog)
    {
        if (closed || !IsVisible || historyDialog != null || Root.XamlRoot is not { } root)
            return ContentDialogResult.None;

        // WinUI opens the popup asynchronously. Track it before ShowAsync so a hide or
        // a second command can see the pending dialog even before Opened fires.
        historyDialog = dialog;
        try
        {
            dialog.XamlRoot = root;
            dialog.Opened += DialogOpened;
            var result = await dialog.ShowAsync();
            return hideAfterDialog || closed ? ContentDialogResult.None : result;
        }
        finally
        {
            dialog.Opened -= DialogOpened;
            historyDialog = null;
            historyDialogOpened = false;
            if (hideAfterDialog)
            {
                hideAfterDialog = false;
                if (!closed) HidePanel();
            }
        }

        void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
        {
            historyDialogOpened = true;
            if (hideAfterDialog)
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (ReferenceEquals(historyDialog, sender)) sender.Hide();
                });
        }
    }

    private async Task RunAsync(Func<Task> action)
    {
        actionsInProgress++;
        try { await action(); }
        catch (OperationCanceledException) when (closed) { }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); SetStatus("ActionError"); }
        finally { actionsInProgress--; }
    }
}
