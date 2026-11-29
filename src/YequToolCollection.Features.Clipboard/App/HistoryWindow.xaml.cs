using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.App;

public partial class HistoryWindow : Window
{
    private readonly HistoryViewModel model;
    private readonly HistoryWorkspace workspace;
    private readonly Action openSettings;
    private readonly Func<long?, bool, bool, Task> paste;
    private readonly Action<ClipboardEntry> openSticker;
    private readonly PasteQueueService queue;
    private readonly DispatcherTimer refreshTimer;
    private readonly DispatcherTimer hoverTimer;
    private ListBoxItem? hoveredRow;
    private long? pressedClip;
    private bool pressedPinHandle;
    private Point pressPosition;
    private CancellationTokenSource? previewWork;
    private CancellationTokenSource? tagsWork;
    private CancellationTokenSource? lifetime;
    private CompactPreviewWindow? compactPreview;
    private TagManagerWindow? openTagManager;
    private ClipboardEntry? rendered;
    private IReadOnlyList<SavedTag> displayedTags = [];
    private AppSettings settings = new();
    private bool updatingAnnotation;
    private bool dirtyAnnotation;
    private bool composing;
    private bool closing;
    private bool actionRunning;
    private bool statusRetained;
    private bool refreshPending;
    private HashSet<string> visibleTags = new(StringComparer.OrdinalIgnoreCase);
    private int blurGuards;
    private bool applyingSettings;
    private bool changingSort;
    private bool dragging;
    private ListBoxItem? pinDropRow;
    private long lastDragScroll;
    private bool preservePopupForPaste;
    private GridLength listWidth = new(5, GridUnitType.Star);
    private GridLength detailWidth = new(5, GridUnitType.Star);
    private const string SortSetting = "app.clipboard_sort_mode";
    private const string KeepOpenSetting = "app.window_pinned";
    private const string SplitViewSetting = "app.split_view";
    private const string PinDragFormat = "ClipboardPlus.PinnedClip";
    private static readonly (HistorySort Mode, string Value, string Label)[] SortModes =
    [
        (HistorySort.Activity, "activity", "Activity"),
        (HistorySort.Created, "created", "Created"),
        (HistorySort.LastUsed, "last_used", "Last used"),
        (HistorySort.Usage, "usage", "Usage count"),
        (HistorySort.Manual, "manual", "Manual")
    ];

    internal HistoryWindow(HistoryViewModel model, HistoryWorkspace workspace, PreviewMedia media, PasteQueueService queue,
        Action openSettings, Func<long?, bool, bool, Task> paste, Action<ClipboardEntry> openSticker,
        Presentation presentation, ClipboardModule? module = null)
    {
        this.model = model;
        this.workspace = workspace;
        this.queue = queue;
        this.openSettings = openSettings;
        this.paste = paste;
        this.openSticker = openSticker;
        this.presentation = presentation;
        this.module = module;
        Media = media;
        InitializeComponent();
        DataContext = model;
        refreshTimer = new(TimeSpan.FromMilliseconds(160), DispatcherPriority.Background, RefreshTick, Dispatcher);
        refreshTimer.Stop();
        hoverTimer = new(TimeSpan.FromMilliseconds(130), DispatcherPriority.Background, HoverTick, Dispatcher);
        hoverTimer.Stop();
        model.PropertyChanged += ModelChanged;
        TextCompositionManager.AddPreviewTextInputStartHandler(SearchBox, CompositionStarted);
        TextCompositionManager.AddPreviewTextInputUpdateHandler(SearchBox, CompositionStarted);
        TextCompositionManager.AddPreviewTextInputHandler(SearchBox, CompositionEnded);
        SearchBox.LostKeyboardFocus += SearchLostFocus;
        foreach (string type in new[] { "All", "Text", "Image", "File", "Url", "Code", "Video", "RichText" })
        {
            var filter = Enum.TryParse<ClipboardContentType>(type, out var kind) ? kind : (ClipboardContentType?)null;
            AddPill(TypeTabs, "TypeFilter", type, typeFilter: filter);
        }
        RebuildTags();
        RenderDetail();
        presentation.ThemeChanged += UpdateBackdrop;
        presentation.Changed += UpdatePopupLabels;
        UpdatePopupLabels();
        UpdateStatus();
    }

    internal PreviewMedia Media { get; }
    public AppSettings PrivacySettings => (AppSettings)GetValue(PrivacySettingsProperty);
    public static readonly DependencyProperty PrivacySettingsProperty =
        DependencyProperty.Register(nameof(PrivacySettings), typeof(AppSettings), typeof(HistoryWindow),
            new PropertyMetadata(new AppSettings()));

    internal bool IsMasked(ClipboardEntry entry) =>
        PrivacyMaskingPolicy.ShouldMask(entry, settings, model.RevealedId == entry.Id);

    internal Task<ClipboardEntry?> ReadClipAsync(long id, CancellationToken token) => workspace.GetAsync(id, token);
    public bool Compact => (bool)GetValue(CompactProperty);
    public string PinDragHint => Presentation.Text("ReorderPinnedClip", "Drag to reorder pinned clips");
    public static readonly DependencyProperty CompactProperty =
        DependencyProperty.Register(nameof(Compact), typeof(bool), typeof(HistoryWindow));
    public HistoryListLayout ListLayout => (HistoryListLayout)GetValue(ListLayoutProperty);
    public static readonly DependencyProperty ListLayoutProperty =
        DependencyProperty.Register(nameof(ListLayout), typeof(HistoryListLayout), typeof(HistoryWindow),
            new PropertyMetadata(new HistoryListLayout()));
    public IReadOnlyDictionary<string, System.Windows.Media.Brush> TagColors =>
        (IReadOnlyDictionary<string, System.Windows.Media.Brush>)GetValue(TagColorsProperty);
    public static readonly DependencyProperty TagColorsProperty =
        DependencyProperty.Register(nameof(TagColors), typeof(IReadOnlyDictionary<string, System.Windows.Media.Brush>),
            typeof(HistoryWindow), new PropertyMetadata(new Dictionary<string, System.Windows.Media.Brush>()));

    private readonly ClipboardModule? module;

    private TierStorage Profile => module?.ActiveHistoryProfile
        ?? throw new InvalidOperationException("The clipboard profile is unavailable.");

    internal event Action? Hiding;
    internal event Action<nint>? ActivatedFrom;

    internal void ApplySettings(AppSettings current)
    {
        bool previewChanged = settings.Enabled("app.privacy_protection") != current.Enabled("app.privacy_protection") ||
            settings.Enabled("app.rich_text_snapshot_preview") != current.Enabled("app.rich_text_snapshot_preview");
        string target = current.Get(SettingsViewModel.TranslateTarget) ?? "auto";
        string previousTarget = settings.Get(SettingsViewModel.TranslateTarget) ?? "auto";
        settings = current;
        SetValue(PrivacySettingsProperty, current);
        if (TranslateLanguage.SelectedValue is null || target != previousTarget)
        {
            TranslateLanguage.SelectedValue = target;
            if (TranslateLanguage.SelectedValue is null)
                TranslateLanguage.SelectedValue = "auto";
        }
        if (previewChanged)
        {
            model.HideReveal();
            CloseCompactPreview();
            rendered = null;
            RenderDetail();
        }
        bool compact = current.Enabled(SettingsViewModel.Compact);
        SetValue(CompactProperty, compact);
        SetValue(ListLayoutProperty, new HistoryListLayout(
            current.Enabled("app.show_app_border"),
            current.Enabled("app.show_source_app_icon"), current.Enabled("app.hide_unselected_item_actions"),
            !compact || current.Enabled("app.compact_show_time"),
            Math.Clamp(current.Integer("app.clipboard_item_font_size", 14), 9, 36),
            Math.Clamp(current.Integer("app.clipboard_tag_font_size", 12), 8, 32)));
        SearchRow.Visibility = VisibleWhen(current.Enabled("app.show_search_box"));
        if (SearchRow.Visibility == Visibility.Collapsed)
            SearchBox.Clear();
        ScrollTop.Visibility = VisibleWhen(current.Enabled("app.show_scroll_top_button"));
        TagManager.Visibility = VisibleWhen(current.Enabled("app.tag_manager_enabled"));
        EmojiPanel.Visibility = VisibleWhen(current.Enabled("app.emoji_panel_enabled"));
        Topmost = current.Enabled(KeepOpenSetting);
        KeepOpen.IsChecked = Topmost;
        var sort = SortModes.FirstOrDefault(choice => choice.Value == (current.Get(SortSetting) ?? "manual")).Mode;
        applyingSettings = true;
        SortSelector.SelectedIndex = Array.FindIndex(SortModes, choice => choice.Mode == sort);
        applyingSettings = false;
        _ = model.SortAsync(sort);
        ApplySplitView(current.Enabled(SplitViewSetting));
        UpdateBackdrop();
        Banner.SetResourceReference(TextBlock.TextProperty, "Paused");
        UpdateBanner();
    }

    private static Visibility VisibleWhen(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void ApplySplitView(bool enabled)
    {
        SplitView.IsChecked = enabled;
        if (enabled == (DetailPane.Visibility == Visibility.Visible))
            return;
        CloseCompactPreview();
        if (enabled)
        {
            ListColumn.Width = listWidth;
            DetailColumn.Width = detailWidth;
        }
        else
        {
            listWidth = ListColumn.Width;
            detailWidth = DetailColumn.Width;
            ListColumn.Width = new(1, GridUnitType.Star);
            DetailColumn.Width = new(0);
        }
        SplitterColumn.Width = new(enabled ? 8 : 0);
        DetailColumn.MinWidth = enabled ? 180 : 0;
        DetailPane.Visibility = DetailSplitter.Visibility = VisibleWhen(enabled);
        RenderDetail();
    }

    private void UpdatePopupLabels()
    {
        applyingSettings = true;
        SortSelector.ItemsSource = SortModes.Select(choice =>
            new SortOption(choice.Mode, Presentation.Text("Sort" + choice.Mode, choice.Label))).ToArray();
        SortSelector.SelectedIndex = Array.FindIndex(SortModes, choice => choice.Mode == model.Sort);
        applyingSettings = false;
        string sort = Presentation.Text("SortHistory", "Sort history");
        SortSelector.ToolTip = sort;
        System.Windows.Automation.AutomationProperties.SetName(SortSelector, sort);
        KeepOpen.Content = Presentation.Text("KeepWindowOpen", "Stay on top");
        KeepOpen.ToolTip = Presentation.Text("KeepWindowOpenHint", "Keep history visible when another window is active");
        SplitView.Content = Presentation.Text("Preview");
        SplitView.ToolTip = Presentation.Text("SplitView", "Show list and detail side by side");
        NewClip.Content = Presentation.Text("NewClip", "New clip");
        TagManager.Content = Presentation.Text("TagManager", "Manage tags");
        EmojiPanel.Content = Presentation.Text("EmojiPanel", "Emoji");
        ScrollTop.Content = Presentation.Text("ScrollToTop", "Back to top");
        UpdateClearButton();
    }

    private sealed record SortOption(HistorySort Mode, string Label)
    {
        public override string ToString() => Label;
    }

    private async void SortChanged(object sender, SelectionChangedEventArgs e)
    {
        if (applyingSettings || changingSort || SortSelector.SelectedItem is not SortOption choice)
            return;
        changingSort = true;
        SortSelector.IsEnabled = false;
        try
        {
            await Profile.Settings.SaveAsync(new Dictionary<string, string>
            {
                [SortSetting] = SortModes.First(mode => mode.Mode == choice.Mode).Value
            });
            await model.SortAsync(choice.Mode);
        }
        catch (Exception error)
        {
            Log(error, "History sort");
            SetStatus("ActionError");
            SortSelector.SelectedIndex = Array.FindIndex(SortModes, mode => mode.Mode == model.Sort);
        }
        finally
        {
            SortSelector.IsEnabled = true;
            changingSort = false;
        }
    }

    private async void KeepOpenClick(object sender, RoutedEventArgs e)
    {
        bool old = Topmost;
        using var guard = HoldOpen();
        Topmost = KeepOpen.IsChecked == true;
        KeepOpen.IsEnabled = false;
        try
        {
            await Profile.Settings.SaveAsync(new Dictionary<string, string> { [KeepOpenSetting] = Topmost ? "true" : "false" });
        }
        catch (Exception error)
        {
            Topmost = old;
            KeepOpen.IsChecked = old;
            Log(error, "Keep history open");
            SetStatus("ActionError");
        }
        finally { KeepOpen.IsEnabled = true; }
    }

    private async void SplitViewClick(object sender, RoutedEventArgs e)
    {
        if (actionRunning)
        {
            SplitView.IsChecked = DetailPane.Visibility == Visibility.Visible;
            return;
        }
        bool enabled = SplitView.IsChecked == true;
        await RunActionAsync(async () =>
        {
            try
            {
                await Profile.Settings.SaveAsync(new Dictionary<string, string> { [SplitViewSetting] = enabled ? "true" : "false" });
                ApplySplitView(enabled);
            }
            catch
            {
                SplitView.IsChecked = !enabled;
                throw;
            }
        });
    }

    internal async Task PresentAsync(bool focusSearch)
    {
        bool opening = !IsVisible;
        if (opening)
        {
            lifetime = new();
            if (!statusRetained)
                Status.Text = "";
            Show();
        }
        Activate();
        if (focusSearch || opening)
        {
            _ = Dispatcher.InvokeAsync(() =>
            {
                if (IsVisible)
                {
                    if (SearchRow.Visibility == Visibility.Visible)
                    {
                        SearchBox.Focus();
                        SearchBox.SelectAll();
                    }
                    else
                        Clips.Focus();
                }
            }, DispatcherPriority.Input);
        }
        if (opening)
        {
            UpdateQueue();
            await Task.WhenAll(model.ShowAsync(), RefreshTagsAsync());
            if (IsVisible && model.Error is null)
                Trace.TraceInformation("History opened with {0} loaded rows.", model.Items.Count);
        }
    }

    internal void Dismiss() => Dismiss(force: false);

    private void Dismiss(bool force)
    {
        if (!IsVisible || (!force && preservePopupForPaste))
            return;
        Hiding?.Invoke();
        refreshTimer.Stop();
        hoverTimer.Stop();
        hoveredRow = null;
        CloseCompactPreview();
        pressedClip = null;
        refreshPending = false;
        lifetime?.Cancel();
        lifetime?.Dispose();
        lifetime = null;
        tagsWork?.Cancel();
        tagsWork?.Dispose();
        tagsWork = null;
        composing = false;
        rendered = null;
        dirtyAnnotation = false;
        statusRetained = false;
        Hide();
        model.Hide();
        RenderDetail();
        Media.Invalidate();
    }

    internal void ClosePermanently()
    {
        closing = true;
        Dismiss(force: true);
        presentation.Changed -= UpdatePopupLabels;
        model.PropertyChanged -= ModelChanged;
        model.Dispose();
        StopOpenedFileWatches();
        foreach (string path in openedFiles)
            DeleteExport(path);
        openedFiles.Clear();
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (!closing)
        {
            e.Cancel = true;
            Dismiss(force: true);
        }
    }

    protected override void OnDeactivated(EventArgs e)
    {
        base.OnDeactivated(e);
        _ = Dispatcher.InvokeAsync(() =>
        {
            CloseCompactPreview();
            if (IsVisible && !Topmost && !IsActive && blurGuards == 0 && !dirtyAnnotation && !EditorFocused())
                Dismiss();
        }, DispatcherPriority.Background);
    }

    internal IDisposable HoldOpen()
    {
        blurGuards++;
        return new Guard(() => blurGuards--);
    }

    internal void NotifyHistoryChanged()
    {
        if (!IsVisible)
            return;
        refreshPending = true;
        refreshTimer.Stop();
        refreshTimer.Start();
    }

    internal void SetStatus(string key, bool retainOnReopen = false)
    {
        Status.SetResourceReference(TextBlock.TextProperty, key);
        statusRetained = retainOnReopen;
    }

    internal void UpdateQueue()
    {
        int count = queue.Items.Count;
        Queue.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Queue.Content = string.Format(Presentation.Text("Queued"), count);
    }

    private void UpdateBanner() => Banner.Visibility = settings.Enabled(SettingsViewModel.Paused)
        ? Visibility.Visible : Visibility.Collapsed;

    private async void RefreshTick(object? sender, EventArgs args)
    {
        refreshTimer.Stop();
        if (IsVisible && !dirtyAnnotation)
        {
            if (model.IsLoading)
            {
                refreshTimer.Start();
                return;
            }
            refreshPending = false;
            await Task.WhenAll(model.RefreshAsync(), RefreshTagsAsync(), openTagManager?.RefreshAsync() ?? Task.CompletedTask);
        }
    }

    private async Task RefreshTagsAsync()
    {
        tagsWork?.Cancel();
        tagsWork?.Dispose();
        var token = (tagsWork = new()).Token;
        try
        {
            var tags = await workspace.TagsAsync(token);
            if (!token.IsCancellationRequested && !displayedTags.SequenceEqual(tags))
            {
                displayedTags = tags;
                SetValue(TagColorsProperty, tags.Select(tag => (tag.Name, Brush: ReadTagColor(tag.Color)))
                    .Where(tag => tag.Brush is not null)
                    .GroupBy(tag => tag.Name, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(group => group.Key, group => group.First().Brush!, StringComparer.OrdinalIgnoreCase));
                RebuildTags();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Log(error, "History tags"); }
    }

    private void RebuildTagsIfNeeded()
    {
        var currentTags = model.Items.SelectMany(item => item.Tags).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (visibleTags.SetEquals(currentTags))
            return;
        visibleTags = currentTags;
        RebuildTags();
    }

    private void RebuildTags()
    {
        TagPills.Children.Clear();
        AddPill(TagPills, "TagFilter", "AllTags");
        var names = displayedTags.Select(tag => tag.Name).Concat(visibleTags);
        if (model.TagFilter is { } selectedTag)
            names = names.Append(selectedTag);
        foreach (string name in names.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name, StringComparer.CurrentCultureIgnoreCase))
            AddPill(TagPills, "TagFilter", name, tag: name);
    }

    private void AddPill(Panel parent, string group, string label, ClipboardContentType? typeFilter = null, string? tag = null)
    {
        bool setsType = group == "TypeFilter";
        var button = new System.Windows.Controls.RadioButton
        {
            GroupName = group,
            Style = (Style)FindResource("Pill"),
            IsChecked = setsType ? model.TypeFilter == typeFilter : model.TagFilter == tag
        };
        if (tag is null)
            button.SetResourceReference(ContentControl.ContentProperty, label);
        else
        {
            button.Content = label;
            if (TagColors.TryGetValue(tag, out var brush))
            {
                var content = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
                content.Children.Add(new System.Windows.Shapes.Ellipse
                {
                    Fill = brush, Width = 7, Height = 7, Margin = new Thickness(0, 0, 5, 0),
                    VerticalAlignment = VerticalAlignment.Center
                });
                content.Children.Add(new TextBlock { Text = label });
                button.Content = content;
                System.Windows.Automation.AutomationProperties.SetName(button, label);
            }
        }
        button.Checked += async (_, _) => await model.FilterAsync(
            setsType ? typeFilter : model.TypeFilter, setsType ? model.TagFilter : tag);
        parent.Children.Add(button);
    }

    internal static System.Windows.Media.Brush? ReadTagColor(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return null;
        try
        {
            if (System.Windows.Media.ColorConverter.ConvertFromString(value) is System.Windows.Media.Color color)
            {
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                return brush;
            }
        }
        catch (FormatException) { }
        catch (NotSupportedException) { }
        return null;
    }

    private async void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!composing)
            await model.SearchAsync(SearchBox.Text);
    }

    private void CompositionStarted(object sender, TextCompositionEventArgs e)
    {
        if (composing)
            return;
        composing = true;
        model.BeginComposition();
    }

    private void CompositionEnded(object sender, TextCompositionEventArgs e) => FinishComposition();
    private void SearchLostFocus(object sender, KeyboardFocusChangedEventArgs e) => FinishComposition();

    private void FinishComposition()
    {
        if (!composing)
            return;
        _ = Dispatcher.InvokeAsync(async () =>
        {
            if (!composing)
                return;
            composing = false;
            await model.EndCompositionAsync(SearchBox.Text);
        }, DispatcherPriority.Input);
    }

    private async void ClipSelected(object sender, SelectionChangedEventArgs e)
    {
        if (!model.IsLoading && e.OriginalSource == Clips)
            await model.SelectAsync(Clips.SelectedItem as ClipboardEntry);
    }

    private void ClipHover(object sender, System.Windows.Input.MouseEventArgs args)
    {
        CloseCompactPreview();
        hoveredRow = sender as ListBoxItem;
        hoverTimer.Stop();
        hoverTimer.Start();
    }

    private void ClipHoverEnded(object sender, System.Windows.Input.MouseEventArgs args)
    {
        if (ReferenceEquals(sender, hoveredRow))
        {
            hoverTimer.Stop();
            hoveredRow = null;
            CloseCompactPreview();
        }
    }

    private async void HoverTick(object? sender, EventArgs args)
    {
        hoverTimer.Stop();
        if (hoveredRow is not { IsMouseOver: true, DataContext: ClipboardEntry entry } row ||
            model.IsLoading || actionRunning || composing || dirtyAnnotation || dragging || pressedClip is not null || blurGuards != 0)
            return;
        if (DetailPane.Visibility == Visibility.Visible)
            Clips.SelectedItem = entry;
        else if (Compact && !IsMasked(entry))
            await ShowCompactPreviewAsync(row, entry);
    }

    private void ClipPress(object sender, MouseButtonEventArgs args)
    {
        var source = args.OriginalSource as DependencyObject;
        CloseCompactPreview();
        pressedClip = IsInsideButton(source) ? null : RowUnder(source)?.Id;
        pressedPinHandle = source is FrameworkElement { Tag: "PinDragHandle" };
        pressPosition = args.GetPosition(Clips);
    }

    private async void ClipDrag(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (dragging || actionRunning || model.IsLoading || pressedClip is not { } id)
            return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            pressedClip = null;
            return;
        }
        var offset = e.GetPosition(Clips) - pressPosition;
        if (Math.Abs(offset.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(offset.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;
        bool reorder = pressedPinHandle && string.IsNullOrWhiteSpace(model.SearchText) &&
            model.TypeFilter is null && model.TagFilter is null;
        pressedClip = null;
        CloseCompactPreview();
        dragging = true;
        using var guard = HoldOpen();
        try
        {
            var token = lifetime?.Token ?? new CancellationToken(true);
            var data = new System.Windows.DataObject();
            if (reorder)
            {
                if (ParsedSearchQuery.Parse(model.SearchText).IsSearch || !model.Items.Any(entry => entry.Id == id && entry.IsPinned))
                    return;
                data.SetData(PinDragFormat, id.ToString(System.Globalization.CultureInfo.InvariantCulture), autoConvert: false);
            }
            else
            {
                if (model.Items.FirstOrDefault(entry => entry.Id == id) is not { } summary ||
                    await GetVisibleClipAsync(summary) is not { } entry || !IsVisible)
                    return;
                await PopulateDragDataAsync(data, entry, token);
            }
            if (data.GetFormats().Length == 0 || Mouse.LeftButton != MouseButtonState.Pressed || token.IsCancellationRequested)
                return;
            var result = System.Windows.DragDrop.DoDragDrop(Clips, data,
                reorder ? DragDropEffects.Move : DragDropEffects.Copy);
            if (result == DragDropEffects.Copy && !Topmost)
                Dismiss(force: true);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log(error, "Clip drag"); SetStatus("ActionError"); }
        finally
        {
            MarkPinDrop(null, before: false);
            dragging = false;
        }
    }

    private bool TryPinDrop(System.Windows.DragEventArgs e, out long id, out ListBoxItem? target, out bool before)
    {
        id = 0;
        target = null;
        before = false;
        if (!dragging || (e.AllowedEffects & DragDropEffects.Move) == 0 ||
            e.Data.GetData(PinDragFormat, false) is not string value ||
            !long.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, out id) ||
            e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(Clips, source) is not ListBoxItem { DataContext: ClipboardEntry { IsPinned: true } item } row ||
            item.Id == id)
            return false;
        target = row;
        before = e.GetPosition(row).Y < row.ActualHeight / 2;
        return true;
    }

    private void ClipDragOver(object sender, System.Windows.DragEventArgs e)
    {
        bool move = TryPinDrop(e, out _, out var row, out bool before);
        MarkPinDrop(row, before);
        e.Effects = move ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        if (!dragging || (e.AllowedEffects & DragDropEffects.Move) == 0 ||
            Environment.TickCount64 - lastDragScroll < 60 || FindScrollViewer(Clips) is not { } scroll)
            return;
        double y = e.GetPosition(scroll).Y;
        if (y < 24)
            scroll.LineUp();
        else if (y > scroll.ActualHeight - 24)
            scroll.LineDown();
        lastDragScroll = Environment.TickCount64;
    }

    private void ClipDragLeave(object sender, System.Windows.DragEventArgs e) => MarkPinDrop(null, before: false);

    private void MarkPinDrop(ListBoxItem? row, bool before)
    {
        if (pinDropRow is not null && !ReferenceEquals(pinDropRow, row))
            pinDropRow.ClearValue(FrameworkElement.TagProperty);
        pinDropRow = row;
        if (row is not null)
            row.Tag = before ? "PinDropBefore" : "PinDropAfter";
    }

    private async void ClipDrop(object sender, System.Windows.DragEventArgs e)
    {
        e.Handled = true;
        bool move = TryPinDrop(e, out long id, out var row, out bool before);
        MarkPinDrop(null, before: false);
        e.Effects = move ? DragDropEffects.Move : DragDropEffects.None;
        if (!move || row?.DataContext is not ClipboardEntry target)
            return;
        await RunActionAsync(async () =>
        {
            await model.ReorderPinsAsync(Profile.History, id, target.Id, before, lifetime?.Token ?? new CancellationToken(true));
            await model.RefreshAsync();
        });
    }

    private async void ClipRelease(object sender, MouseButtonEventArgs args)
    {
        long? pressed = pressedClip;
        pressedClip = null;
        var difference = args.GetPosition(Clips) - pressPosition;
        if (pressedPinHandle || pressed is null || model.IsLoading || composing || dirtyAnnotation ||
            Math.Abs(difference.X) > SystemParameters.MinimumHorizontalDragDistance ||
            Math.Abs(difference.Y) > SystemParameters.MinimumVerticalDragDistance ||
            RowUnder(args.OriginalSource as DependencyObject)?.Id != pressed)
            return;

        args.Handled = true;
        await MousePasteAsync(pressed.Value);
    }

    private void ClipRightClick(object sender, MouseButtonEventArgs e)
    {
        if (RowUnder(e.OriginalSource as DependencyObject) is not { } entry)
            return;
        e.Handled = true;
        Clips.SelectedItem = entry;
        OpenMenu(Clips, entry);
    }

    private void OpenDetailActions(object sender, RoutedEventArgs e)
    {
        if (model.Selected is { } item)
            OpenMenu(Actions, item);
    }

    private void OpenCardActions(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardEntry entry } anchor)
        {
            Clips.SelectedItem = entry;
            OpenMenu(anchor, entry);
        }
    }

    private async void RevealRowClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ClipboardEntry entry })
            await ToggleRevealAsync(entry);
    }

    private async Task ToggleRevealAsync(ClipboardEntry entry)
    {
        if (!PrivacyMaskingPolicy.ShouldMask(entry, settings))
            return;
        var selecting = model.SelectAsync(entry);
        if (model.Selected?.Id == entry.Id)
            model.ToggleReveal(entry);
        await selecting;
    }

    private void OpenMenu(FrameworkElement anchor, ClipboardEntry entry)
    {
        CloseCompactPreview();
        var menu = new ContextMenu { PlacementTarget = anchor, Placement = PlacementMode.MousePoint };
        var guard = HoldOpen();
        menu.Closed += (_, _) => guard.Dispose();
        AddMenuItem(menu, "Paste", () => MousePasteAsync(entry.Id));
        AddMenuItem(menu, "PlainPaste", () => PasteKeepingPopupAsync(entry.Id, true, false));
        AddMenuItem(menu, "CopyOnly", () => paste(entry.Id, false, true));
        menu.Items.Add(new Separator());
        if (PrivacyMaskingPolicy.ShouldMask(entry, settings))
            AddMenuItem(menu, IsMasked(entry) ? "Reveal" : "Hide", () => ToggleRevealAsync(entry));
        AddMenuItem(menu, "EditClip", () => EditClipAsync(entry), "Edit clip");
        AddMenuItem(menu, "OpenDefault", () => OpenClipAsync(entry), "Open in default app");
        if (entry.ContentType == ClipboardContentType.Image)
            AddMenuItem(menu, "SaveEmojiFavorite", () => SaveEmojiFavoriteAsync(entry), "Add to emoji favorites");
        AddMenuItem(menu, entry.IsPinned ? "Unpin" : "Pin", () => PinAsync(entry));
        AddMenuItem(menu, "Sticker", () => StickerAsync(entry));
        AddMenuItem(menu, "Enqueue", () => EnqueueAsync(entry));
        AddMenuItem(menu, "Delete", () => DeleteAsync(entry));
        menu.IsOpen = true;
    }

    private static void AddMenuItem(ItemsControl menu, string label, Func<Task> execute, string? fallback = null)
    {
        var item = new System.Windows.Controls.MenuItem();
        item.Header = Presentation.Text(label, fallback);
        item.Click += async (_, _) => await execute();
        menu.Items.Add(item);
    }

    private async void QuickPasteClick(object sender, RoutedEventArgs e)
    {
        if (((FrameworkElement)sender).DataContext is ClipboardEntry entry)
            await MousePasteAsync(entry.Id);
    }

    private async Task MousePasteAsync(long id)
    {
        string? mode = settings.Values.GetValueOrDefault(SettingsViewModel.ClickMode);
        mode ??= settings.Enabled("app.click_copy_only") ? "copy" : settings.Get(SettingsViewModel.ClickMode);
        bool copyOnly = mode == "copy";
        await PasteKeepingPopupAsync(id, mode == "left_plain", copyOnly);
        if (copyOnly)
        {
            SearchBox.Clear();
            if (!Topmost) Dismiss(force: true);
        }
    }

    private async Task PasteKeepingPopupAsync(long? id, bool plain, bool copyOnly)
    {
        if (preservePopupForPaste)
            return;
        preservePopupForPaste = Topmost && !copyOnly;
        CloseCompactPreview();
        try { await paste(id, plain, copyOnly); }
        finally { preservePopupForPaste = false; }
    }

    private async Task PinAsync(ClipboardEntry entry) => await RunActionAsync(async () =>
    {
        long id = await workspace.PinAsync(entry.Id, !entry.IsPinned);
        if (id != entry.Id)
            model.PreferSelection(id, entry);
        await model.RefreshAsync();
    });

    private async Task StickerAsync(ClipboardEntry entry) => await RunActionAsync(async () =>
    {
        if (IsMasked(entry))
        {
            SetStatus("Sensitive");
            return;
        }
        if (await workspace.GetAsync(entry.Id, lifetime?.Token ?? new CancellationToken(true)) is { IsUnavailable: false } full &&
            (full.ContentType.IsText() || full.ContentType == ClipboardContentType.Image))
            openSticker(full);
    });

    private async Task<ClipboardEntry?> GetVisibleClipAsync(ClipboardEntry summary)
    {
        var clip = await workspace.GetAsync(summary.Id, lifetime?.Token ?? new CancellationToken(true));
        if (clip is not { IsUnavailable: false })
        {
            SetStatus("Unavailable");
            return null;
        }
        if (IsMasked(clip))
        {
            SetStatus("Sensitive");
            return null;
        }
        return clip;
    }

    private async void NewClipClick(object sender, RoutedEventArgs e) => await RunActionAsync(async () =>
    {
        var dialog = new ManualClipWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.Draft is not { } draft || !IsVisible)
            return;
        var token = lifetime?.Token ?? new CancellationToken(true);
        var saved = await Profile.History.SaveCaptureAsync(draft with { SourceApp = "Manual" }, deduplicate: false,
            enforceLimit: settings.Enabled("app.persistent_limit_enabled"), token);
        model.PreferSelection(saved.Id, draft);
        await model.RefreshAsync();
    });

    private Task EditClipAsync(ClipboardEntry entry) => RunActionAsync(async () =>
    {
        if (await GetVisibleClipAsync(entry) is not { } full)
            return;
        var dialog = new ManualClipWindow(full) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Draft is { } draft && IsVisible)
            await SaveEditAsync(full, draft);
    });

    private async Task SaveEditAsync(ClipboardEntry original, ClipboardEntry draft)
    {
        if (original.ContentType == draft.ContentType && original.Content == draft.Content &&
            original.HtmlContent == draft.HtmlContent && original.IsExternal == draft.IsExternal)
            return;
        var token = lifetime?.Token ?? new CancellationToken(true);
        if (original.Id > 0)
            await Profile.History.EditAsync(original.Id, draft.ContentType, draft.Content, draft.HtmlContent, draft.IsExternal, token);
        else
        {
            var edited = original with
            {
                Id = 0, ContentType = draft.ContentType, Content = draft.Content, HtmlContent = draft.HtmlContent,
                IsExternal = draft.IsExternal, Preview = ""
            };
            long id = (await Profile.History.SaveCaptureAsync(edited, deduplicate: false, enforceLimit: false, token)).Id;
            await workspace.DeleteAsync(original.Id);
            model.PreferSelection(id, edited);
        }
        Media.Invalidate();
        await model.RefreshAsync();
    }

    internal static HistoryClearFilter? ToolbarClearFilter(ClipboardContentType? type, string? tag, string search)
    {
        string text = search.Trim();
        if (text.StartsWith("tag:", StringComparison.OrdinalIgnoreCase))
        {
            string term = text[4..].Trim();
            if (term.Length == 0 || (tag is not null && !TagPolicy.EqualsAsciiIgnoreCase(tag, term)))
                return null;
            tag ??= term;
        }
        return new(type, tag, PreserveNotes: tag is null);
    }

    private void UpdateClearButton()
    {
        var filter = ToolbarClearFilter(model.TypeFilter, model.TagFilter, model.SearchText);
        ClearHistoryButton.IsEnabled = filter is not null;
        var scope = ClearScope(filter);
        ClearHistoryButton.ToolTip = scope is null ? Presentation.Text("ClearHistory")
            : string.Format(Presentation.Text("ClearHistoryScope"), scope);
    }

    private static string? ClearScope(HistoryClearFilter? filter)
    {
        string? type = filter?.ContentType is { } contentType ? Presentation.Text(contentType.ToString()) : null;
        return filter?.Tag is { } tag ? type is null ? tag : $"{tag} · {type}" : type;
    }

    private async void ClearHistoryClick(object sender, RoutedEventArgs e) => await RunActionAsync(async () =>
    {
        if (ToolbarClearFilter(model.TypeFilter, model.TagFilter, model.SearchText) is not { } filter)
            return;
        string title = filter.Tag is null ? "ClearHistory" : "ForceClearHistory";
        string message = filter.Tag is null ? "ClearToolbarConfirm" : "ForceClearTagConfirm";
        if (ChoiceDialog.Choose(this, title, message, ClearScope(filter), (title, "clear")) != "clear")
            return;
        int removed = await workspace.ClearAsync(filter);
        Status.Text = string.Format(Presentation.Text("ClearToolbarResult"), removed);
        await Task.WhenAll(model.RefreshAsync(), RefreshTagsAsync());
    });

    private async void TagManagerClick(object sender, RoutedEventArgs e) => await RunActionAsync(async () =>
    {
        var activeProfile = module?.ActiveHistoryProfile;
        var dialog = openTagManager = new TagManagerWindow(workspace, model.TagFilter, activeProfile?.Settings) { Owner = this };
        try { dialog.ShowDialog(); }
        finally { openTagManager = null; }
        if (dialog.PasteId is { } id)
            await MousePasteAsync(id);
        else if (dialog.CopyText is { } text)
            await PublishPickerPayloadAsync(new(0, Text: text), pasteIntoTarget: false, lifetime?.Token ?? new CancellationToken(true));
        if (!dialog.Changed || !IsVisible)
            return;
        var token = lifetime?.Token ?? new CancellationToken(true);
        await RefreshTagsAsync();
        if (model.TagFilter is { } selected && !displayedTags.Any(tag => TagPolicy.EqualsAsciiIgnoreCase(tag.Name, selected)))
            await model.FilterAsync(model.TypeFilter, null);
        else
            await model.RefreshAsync();
        token.ThrowIfCancellationRequested();
        RebuildTags();
    });

    private Task SaveEmojiFavoriteAsync(ClipboardEntry item) => RunActionAsync(async () =>
    {
        if (await GetVisibleClipAsync(item) is not { ContentType: ClipboardContentType.Image } image)
            return;
        var favorites = Profile.EmojiFavorites;
        await Task.Run(() => image.Content.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)
            ? favorites.SaveDataUrl(image.Content) : favorites.SaveFile(image.Content));
        Status.Text = Presentation.Text("EmojiFavoriteSaved", "Added to emoji favorites");
    });

    private async void EmojiPanelClick(object sender, RoutedEventArgs e) => await RunActionAsync(async () =>
    {
        var profile = Profile;
        var token = lifetime?.Token ?? new CancellationToken(true);
        string? selectedTab = (await profile.Settings.LoadAsync(token)).Get("app.emoji_panel_tab");
        token.ThrowIfCancellationRequested();
        var dialog = new EmojiPanelWindow(profile.EmojiFavorites, Media, selectedTab) { Owner = this };
        bool sending = dialog.ShowDialog() == true && dialog.Selection is not null;
        if (!IsVisible)
            return;
        if (selectedTab != dialog.ActiveTab)
            await profile.Settings.SaveAsync(new Dictionary<string, string> { ["app.emoji_panel_tab"] = dialog.ActiveTab }, token);
        if (!sending)
            return;
        var payload = new ClipboardSnapshot(0, Text: dialog.Selection!);
        if (dialog.IsImage)
        {
            try
            {
                payload = await new Win32PastePayloadResolver(profile.Attachments).ResolveAsync(
                    new ClipboardEntry { ContentType = ClipboardContentType.Image, Content = dialog.Selection! }, plain: false, token);
            }
            catch (FileNotFoundException)
            {
                var image = await Media.ImageAsync(dialog.Selection!, 2400, token);
                if (image is null)
                    throw;
                var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
                encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
                using var output = new MemoryStream();
                encoder.Save(output);
                payload = new(0, Image: output.ToArray());
            }
        }
        await PublishPickerPayloadAsync(payload, pasteIntoTarget: true, token);
    });

    private async Task PublishPickerPayloadAsync(ClipboardSnapshot payload, bool pasteIntoTarget, CancellationToken token)
    {
        var application = module;
        var clipboard = application?.HistoryClipboard ?? throw new InvalidOperationException("Clipboard unavailable.");
        var target = application?.HistoryPasteTarget;
        ITransientClipboardWrite? transient = null;
        if (pasteIntoTarget && target is not null && clipboard is ITransientClipboardPort transientPort &&
            (!payload.Image.IsEmpty || settings.Enabled(SettingsViewModel.TransientPaste)))
        {
            try { transient = await transientPort.WriteTransientAsync(payload, token); }
            catch (IOException error) { Log(error, "Emoji clipboard snapshot"); }
        }
        uint sequence = transient?.Sequence ?? await clipboard.WriteAsync(payload, token);
        if (!pasteIntoTarget)
        {
            SetStatus("Copied");
            return;
        }
        if (target is null)
        {
            SetStatus("Copied");
            return;
        }
        if (module?.HistoryPasteDispatcher is not { } dispatcher || !await dispatcher.PasteAsync(
            target, settings.ConfiguredPasteMethod, sequence, payload.Text.Length > 0 ? payload.Text : null, token))
        {
            SetStatus("PasteRejected", retainOnReopen: true);
            return;
        }
        if (!Topmost)
            Dismiss(force: true);
        if (transient is not null)
        {
            await Task.Delay(250);
            await transient.RestoreIfCurrentAsync();
        }
    }

    private async Task EnqueueAsync(ClipboardEntry entry) => await RunActionAsync(() =>
    {
        queue.Enqueue(entry.Id);
        UpdateQueue();
        return Task.CompletedTask;
    });

    private async Task DeleteAsync(ClipboardEntry entry) => await RunActionAsync(async () =>
    {
        if (entry.IsPinned)
        {
            Status.Text = TryFindResource("PinnedDeleteBlocked") as string ?? "Pinned items cannot be deleted.";
            return;
        }
        int index = model.Items.IndexOf(entry);
        var neighbor = index >= 0 && index + 1 < model.Items.Count ? model.Items[index + 1]
            : index > 0 ? model.Items[index - 1] : null;
        await workspace.DeleteAsync(entry.Id);
        dirtyAnnotation = false;
        await model.RefreshAsync();
        if (neighbor is not null)
            await model.SelectAsync(neighbor);
    });

    private void QueueClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = Queue, Placement = PlacementMode.Top };
        var guard = HoldOpen();
        menu.Closed += (_, _) => guard.Dispose();
        AddMenuItem(menu, "SequentialPaste", () => PasteKeepingPopupAsync(null, false, false));
        AddMenuItem(menu, "ResetQueue", () => { queue.Reset(); return Task.CompletedTask; });
        menu.IsOpen = true;
    }

    private async void HandleKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (composing || e.Key == Key.ImeProcessed || actionRunning)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var modifiers = Keyboard.Modifiers;
        if ((key == Key.F && modifiers == ModifierKeys.Control) || (key == Key.F3 && modifiers == ModifierKeys.None))
        {
            e.Handled = true;
            SearchRow.Visibility = Visibility.Visible;
            SearchBox.Focus();
            SearchBox.SelectAll();
            return;
        }
        if (key == Key.Escape && modifiers == ModifierKeys.None)
        {
            e.Handled = true;
            Dismiss(force: true);
            return;
        }
        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift &&
            (Clips.IsKeyboardFocusWithin || SearchBox.IsKeyboardFocusWithin))
        {
            e.Handled = true;
            int direction = modifiers == ModifierKeys.Shift ? -1 : 1;
            var categories = TypeTabs.Children.OfType<System.Windows.Controls.RadioButton>().ToArray();
            int current = Array.FindIndex(categories, category => category.IsChecked == true);
            categories[(Math.Max(0, current) + direction + categories.Length) % categories.Length].IsChecked = true;
            return;
        }
        if (EditorFocused() || Keyboard.FocusedElement is ButtonBase or System.Windows.Controls.Slider or System.Windows.Controls.ComboBox)
            return;
        if (key is Key.Up or Key.Down && modifiers == ModifierKeys.None)
        {
            if (!settings.Enabled("app.arrow_key_selection"))
            {
                e.Handled = Clips.IsKeyboardFocusWithin;
                return;
            }
            e.Handled = true;
            int index = Clips.SelectedIndex + (key == Key.Down ? 1 : -1);
            if (index >= Clips.Items.Count && model.HasMore)
                await model.LoadMoreAsync();
            if (Clips.Items.Count > 0)
            {
                Clips.SelectedIndex = Math.Clamp(index, 0, Clips.Items.Count - 1);
                Clips.ScrollIntoView(Clips.SelectedItem);
            }
            return;
        }
        bool editingSearch = SearchBox.IsKeyboardFocusWithin;
        bool copyingSelection = editingSearch && SearchBox.SelectionLength != 0;
        if (key is >= Key.D1 and <= Key.D9 or >= Key.NumPad1 and <= Key.NumPad9 &&
            modifiers != ModifierKeys.None && modifiers == QuickModifier())
        {
            e.Handled = true;
            int number = key >= Key.NumPad1 ? key - Key.NumPad1 : key - Key.D1;
            await RunActionAsync(async () =>
            {
                var pinned = await workspace.BrowseAsync(new(PageSize: 9), lifetime?.Token ?? new CancellationToken(true));
                if (pinned.Entries.Where(item => item.IsPinned).ElementAtOrDefault(number) is { } item)
                    await PasteKeepingPopupAsync(item.Id, false, false);
            });
            return;
        }
        if (model.IsLoading || model.Selected is not { } selected)
            return;
        if (key == Key.Enter && modifiers is ModifierKeys.None or ModifierKeys.Shift)
        {
            e.Handled = true;
            if (modifiers == ModifierKeys.Shift)
                await PasteKeepingPopupAsync(selected.Id, false, true);
            else
                await MousePasteAsync(selected.Id);
        }
        else if (key == Key.C && modifiers == ModifierKeys.Control && !copyingSelection)
        {
            e.Handled = true;
            await paste(selected.Id, false, true);
        }
        else if (key == Key.Delete && modifiers == ModifierKeys.None && (!editingSearch || SearchBox.Text.Length == 0))
        {
            e.Handled = true;
            await DeleteAsync(selected);
        }
    }

    private ModifierKeys QuickModifier() => settings.Get(SettingsViewModel.QuickModifier) switch
    {
        "ctrl" => ModifierKeys.Control, "alt" => ModifierKeys.Alt, "shift" => ModifierKeys.Shift,
        "win" => ModifierKeys.Windows, _ => ModifierKeys.None
    };

    private bool EditorFocused() => NoteBox.IsKeyboardFocusWithin || TagBox.IsKeyboardFocusWithin ||
        Keyboard.FocusedElement is System.Windows.Controls.TextBox { IsReadOnly: true };

    private ClipboardEntry? RowUnder(DependencyObject? source) => source is not null &&
        ItemsControl.ContainerFromElement(Clips, source) is ListBoxItem row ? row.DataContext as ClipboardEntry : null;

    private static bool IsInsideButton(DependencyObject? source)
    {
        for (var current = source; current is Visual; current = VisualTreeHelper.GetParent(current))
        {
            if (current is ButtonBase)
                return true;
        }
        return false;
    }

    private async void LoadMore(object sender, RoutedEventArgs e) => await model.LoadMoreAsync();
    private void ScrollTopClick(object sender, RoutedEventArgs e)
    {
        if (FindScrollViewer(Clips) is { } scroll)
            scroll.ScrollToTop();
        else if (Clips.Items.Count > 0)
            Clips.ScrollIntoView(Clips.Items[0]);
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject root)
    {
        for (int index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
        {
            var child = VisualTreeHelper.GetChild(root, index);
            if (child is ScrollViewer scroll)
                return scroll;
            if (FindScrollViewer(child) is { } nested)
                return nested;
        }
        return null;
    }


    private async void ListScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (e.VerticalChange > 0 && e.ExtentHeight - e.VerticalOffset - e.ViewportHeight < 110)
            await model.LoadMoreAsync();
    }

    private void OpenSettings(object sender, RoutedEventArgs e) => openSettings();

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(HistoryViewModel.TypeFilter):
            case nameof(HistoryViewModel.TagFilter):
            case nameof(HistoryViewModel.SearchText):
                UpdateClearButton();
                break;
            case nameof(HistoryViewModel.Selected):
                Clips.SelectedItem = model.Selected is { } selected && model.Items.Contains(selected) ? selected : null;
                if (model.Selected is not null && !model.IsLoading)
                    Clips.ScrollIntoView(model.Selected);
                RenderDetail();
                break;
            case nameof(HistoryViewModel.RevealedId):
                CloseCompactPreview();
                goto case nameof(HistoryViewModel.Detail);
            case nameof(HistoryViewModel.Detail):
                RenderDetail();
                break;
            case nameof(HistoryViewModel.Error):
            case nameof(HistoryViewModel.IsLoading):
                if (!model.IsLoading)
                    RebuildTagsIfNeeded();
                UpdateStatus();
                break;
            case nameof(HistoryViewModel.HasMore):
                UpdateStatus();
                break;
        }
    }

    private void UpdateStatus()
    {
        More.Visibility = model.HasMore ? Visibility.Visible : Visibility.Collapsed;
        More.IsEnabled = !model.IsLoading;
        Empty.Visibility = model.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.SetResourceReference(TextBlock.TextProperty, model.IsLoading ? "Loading" : "EmptyHistory");
        if (model.Error is { } key)
            SetStatus(key);
    }

    private void TypeBadgeLoaded(object sender, RoutedEventArgs args) => SetBadge((TextBlock)sender);
    private void TypeBadgeChanged(object sender, DependencyPropertyChangedEventArgs args) => SetBadge((TextBlock)sender);
    private static void SetBadge(TextBlock text)
    {
        if (text.DataContext is ClipboardEntry entry)
            text.SetResourceReference(TextBlock.TextProperty, entry.ContentType.ToString());
    }

    private async void SaveAnnotationClick(object sender, RoutedEventArgs e)
        => await SaveAnnotationAsync();

    private async Task SaveAnnotationAsync()
    {
        if (model.Detail is not { } detail || !dirtyAnnotation)
            return;
        string note = NoteBox.Text;
        string[] tags = TagPolicy.Normalize(TagBox.Text.Split([',', '，', '\n']));
        await RunActionAsync(async () =>
        {
            long id = await workspace.AnnotateAsync(detail.Id, note, tags);
            dirtyAnnotation = false;
            if (id != detail.Id)
                model.PreferSelection(id, detail);
            rendered = null;
            refreshPending = false;
            await Task.WhenAll(model.RefreshAsync(), RefreshTagsAsync());
        });
    }

    private void AnnotationChanged(object sender, TextChangedEventArgs args)
    {
        if (updatingAnnotation || rendered is null)
            return;
        dirtyAnnotation = NoteBox.Text != rendered.Note || TagBox.Text != string.Join(", ", rendered.Tags);
        SaveAnnotation.IsEnabled = dirtyAnnotation;
        if (!dirtyAnnotation && refreshPending && !refreshTimer.IsEnabled)
            refreshTimer.Start();
    }

    private async Task RunActionAsync(Func<Task> operation)
    {
        if (actionRunning)
            return;
        actionRunning = true;
        CloseCompactPreview();
        using var guard = HoldOpen();
        try { await operation(); }
        catch (OperationCanceledException) { }
        catch (Exception error) { Log(error, "History action"); SetStatus("ActionError"); }
        finally { actionRunning = false; }
    }

    private static void Log(Exception error, string activity) =>
        Trace.TraceError("{0} failed: {1}", activity, error.GetType().Name);

    private sealed class Guard(Action release) : IDisposable
    {
        private Action? release = release;
        public void Dispose() => Interlocked.Exchange(ref release, null)?.Invoke();
    }
}
