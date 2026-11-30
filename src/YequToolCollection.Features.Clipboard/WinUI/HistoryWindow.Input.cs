using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class HistoryWindow
{
    private readonly HashSet<HistoryCard> cards = [];
    private ToolTip? hoverPreview;
    private bool applyingLayout;
    private bool savingLayout;
    private bool menuOpen;
    private static readonly (HistorySort Mode, string Value)[] SortOptions =
    [
        (HistorySort.Activity, "activity"), (HistorySort.Created, "created"), (HistorySort.LastUsed, "last_used"),
        (HistorySort.Usage, "usage"), (HistorySort.Manual, "manual")
    ];

    private void ConfigureHistoryInput()
    {
        Header.Loaded += (_, _) =>
        {
            Root.XamlRoot.Changed += RootChanged;
            UpdateCaption();
        };
        Header.Unloaded += (_, _) => { if (Root.XamlRoot is { } root) root.Changed -= RootChanged; };
        Header.SizeChanged += (_, _) => UpdateCaption();
        DragSurface.SizeChanged += (_, _) => UpdateCaption();
        Root.SizeChanged += (_, _) => UpdateCaption();
        Root.PreviewKeyDown += HandleKey;
        Clips.AddHandler(UIElement.TappedEvent, new TappedEventHandler(CardTapped), true);
        Clips.AddHandler(UIElement.RightTappedEvent, new RightTappedEventHandler(CardMenu), true);
        Clips.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(ListPointerMoved), true);
        Clips.PointerExited += (_, _) => StopHover();
        foreach (var row in new UIElement[] { ToolbarScroll, TypeFilter, TagFilter, PreviewActionsScroll })
            row.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(ScrollHorizontalRow), true);
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                wasActivated = true;
                return;
            }
            if (!wasActivated || !IsVisible || KeepOption.IsOn) return;
            DispatcherQueue.TryEnqueue(() =>
            {
                var foreground = GetForegroundWindow();
                if (wasActivated && IsVisible && !KeepOption.IsOn && foreground != 0 &&
                    GetWindowThreadProcessId(foreground, out uint pid) != 0 && pid != Environment.ProcessId &&
                    !menuOpen && actionsInProgress == 0 && tags == null && emoji == null && !ContentDialogOpen()) HidePanel();
            });
        };
        hoverTimer.Tick += HoverTick;
        Clips.Loaded += (_, _) =>
        {
            if (FindScroll(Clips) is { } scroll) scroll.ViewChanged += async (_, _) =>
            {
                if (scroll.VerticalOffset > 0 && scroll.ScrollableHeight - scroll.VerticalOffset < 110)
                    await model.LoadMoreAsync();
            };
        };
    }

    private static ScrollViewer? FindScroll(DependencyObject element)
    {
        if (element is ScrollViewer viewer) return viewer;
        for (int i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(element); i++)
            if (FindScroll(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(element, i)) is { } scroll) return scroll;
        return null;
    }

    private static void ScrollHorizontalRow(object sender, PointerRoutedEventArgs args)
    {
        var pointer = args.GetCurrentPoint((UIElement)sender).Properties;
        if (pointer.IsHorizontalMouseWheel || FindScroll((DependencyObject)sender) is not { ScrollableWidth: > 0 } scroll)
            return;
        double offset = Math.Clamp(scroll.HorizontalOffset - pointer.MouseWheelDelta, 0, scroll.ScrollableWidth);
        args.Handled = scroll.ChangeView(offset, null, null, disableAnimation: true);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [System.Runtime.InteropServices.DllImport("user32.dll", ExactSpelling = true)]
    [return: System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private void RootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => UpdateCaption();

    private void UpdateCaption()
    {
        if (closed || Root.XamlRoot is not { } root) return;
        double scale = root.RasterizationScale;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            int minWidth = (int)Math.Round(520 * scale);
            int minHeight = (int)Math.Round(320 * scale);
            if (presenter.PreferredMinimumWidth != minWidth) presenter.PreferredMinimumWidth = minWidth;
            if (presenter.PreferredMinimumHeight != minHeight) presenter.PreferredMinimumHeight = minHeight;
        }

        var origin = DragSurface.TransformToVisual(Root).TransformPoint(default);
        var client = AppWindow.ClientSize;
        int left = Math.Clamp((int)Math.Floor(origin.X * scale), 0, client.Width);
        int top = Math.Clamp((int)Math.Floor(origin.Y * scale), 0, client.Height);
        int right = Math.Clamp((int)Math.Ceiling((origin.X + DragSurface.ActualWidth) * scale), left, client.Width);
        int bottom = Math.Clamp((int)Math.Ceiling((origin.Y + DragSurface.ActualHeight) * scale), top, client.Height);
        var input = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
        input.SetRegionRects(NonClientRegionKind.Caption,
            right > left && bottom > top ? [new RectInt32(left, top, right - left, bottom - top)] : []);
    }

    private void CardLoaded(object sender, RoutedEventArgs args)
    {
        var card = (HistoryCard)sender;
        if (cards.Add(card))
        {
            card.PasteRequested += QuickPaste;
            card.MenuRequested += OpenCardMenu;
        }
        RenderCard(card);
    }

    private void CardUnloaded(object sender, RoutedEventArgs args)
    {
        var card = (HistoryCard)sender;
        cards.Remove(card);
        card.PasteRequested -= QuickPaste;
        card.MenuRequested -= OpenCardMenu;
        if (hoverCard == card) StopHover();
    }

    private void CardChanged(FrameworkElement sender, DataContextChangedEventArgs args)
    {
        var card = (HistoryCard)sender;
        if (hoverCard == card) StopHover();
        if (cards.Contains(card)) RenderCard(card);
    }

    private void RenderCard(HistoryCard card)
    {
        var entry = card.DataContext as ClipboardEntry;
        _ = card.RenderAsync(entry, presentation, currentSettings(), entry != null && model.RevealedId == entry.Id,
            entry == null ? 0 : model.QuickSlots.GetValueOrDefault(entry.Id), workspace.GetAsync, tagColors, ReferenceEquals(hoverCard, card) || model.Selected?.Id == entry?.Id);
    }

    private void RefreshCards()
    {
        foreach (var card in cards) RenderCard(card);
    }

    private void ListPointerMoved(object sender, PointerRoutedEventArgs args)
    {
        for (var element = args.OriginalSource as DependencyObject; element != null && element != Clips;
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (element is not ListViewItem { ContentTemplateRoot: HistoryCard card }) continue;
            ScheduleHover(card, args);
            break;
        }
    }

    private void CardEntered(object sender, PointerRoutedEventArgs args) => ScheduleHover((HistoryCard)sender, args);

    private void ScheduleHover(HistoryCard card, PointerRoutedEventArgs args)
    {
        if (EditingAnnotation || ReferenceEquals(card, hoverCard) || dragItem != null || actionsInProgress != 0 || args.Pointer.IsInContact ||
            args.Pointer.PointerDeviceType != PointerDeviceType.Mouse || menuOpen || composing) return;
        StopHover();
        hoverCard = card;
        RenderCard(card);
        hoverTimer.Start();
    }

    private void CardExited(object sender, PointerRoutedEventArgs args)
    {
        if (ReferenceEquals(sender, hoverCard)) StopHover();
    }

    private void StopHover()
    {
        hoverTimer.Stop();
        var previous = hoverCard;
        hoverCard = null;
        if (previous != null && cards.Contains(previous)) RenderCard(previous);
        if (hoverPreview != null) hoverPreview.IsOpen = false;
        hoverPreview = null;
    }

    private async void HoverTick(object? sender, object args)
    {
        hoverTimer.Stop();
        await PreviewHoverAsync();
    }

    private async Task PreviewHoverAsync()
    {
        var card = hoverCard;
        if (!IsVisible || EditingAnnotation || actionsInProgress > 0 || model.IsLoading || card?.DataContext is not ClipboardEntry entry || menuOpen || composing) return;
        await model.SelectAsync(entry);
        if (card != hoverCard || model.Detail is not { } detail || detail.Id != entry.Id ||
            DetailPane.Visibility == Visibility.Visible || PrivacyMaskingPolicy.ShouldMask(detail, currentSettings())) return;
        await RunAsync(async () =>
        {
            var preview = await CompactBodyAsync(detail);
            if (card != hoverCard || !IsVisible || model.Detail != detail || PrivacyMaskingPolicy.ShouldMask(detail, currentSettings())) return;
            preview.MaxWidth = 340;
            preview.MaxHeight = 240;
            hoverPreview = new ToolTip { Content = preview, PlacementTarget = card, XamlRoot = Root.XamlRoot };
            hoverPreview.IsOpen = true;
        });
    }

    private async Task MousePasteAsync(ClipboardEntry entry)
    {
        var settings = currentSettings();
        string? mode = settings.Get(SettingsViewModel.ClickMode);
        bool copy = !WinVPaste && (mode == "copy" || (mode == null && settings.Enabled("app.click_copy_only")));
        await paste(entry.Id, mode == "left_plain", copy);
        if (copy && !KeepOption.IsOn) HidePanel();
    }

    private HistoryCard? TappedCard(object source, bool includeActions = false)
    {
        for (var element = source as DependencyObject; element != null && element != Clips;
            element = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(element))
        {
            if (!includeActions && element is (Button or FrameworkElement { Name: "PinHandle" })) return null;
            if (element is HistoryCard card) return card;
            if (element is ListViewItem item) return item.ContentTemplateRoot as HistoryCard;
        }
        return null;
    }

    private async void CardTapped(object sender, TappedRoutedEventArgs args)
    {
        if (menuOpen || dragItem != null || TappedCard(args.OriginalSource)?.DataContext is not ClipboardEntry entry) return;
        args.Handled = true;
        StopHover();
        await RunAsync(() => MousePasteAsync(entry));
    }

    private async void QuickPaste(HistoryCard card)
    {
        if (card.DataContext is ClipboardEntry entry) await RunAsync(() => MousePasteAsync(entry));
    }

    private void OpenCardMenu(HistoryCard card) => ShowCardMenu(card, card.MenuAnchor, null);

    private void CardMenu(object sender, RightTappedRoutedEventArgs args)
    {
        if (TappedCard(args.OriginalSource, includeActions: true) is not { } card) return;
        args.Handled = true;
        ShowCardMenu(card, card, args.GetPosition(card));
    }

    private void ShowCardMenu(HistoryCard card, FrameworkElement anchor, global::Windows.Foundation.Point? point)
    {
        if (card.DataContext is not ClipboardEntry entry) return;
        StopHover();
        _ = model.SelectAsync(entry);
        var menu = new MenuFlyout();
        void Add(string key, Func<Task> action)
        {
            var item = new MenuFlyoutItem { Text = presentation.Text(key) };
            item.Click += async (_, _) => await RunAsync(action);
            menu.Items.Add(item);
        }
        Add("Paste", () => paste(entry.Id, false, false));
        Add("PlainPaste", () => paste(entry.Id, true, false));
        Add("Copy", () => paste(entry.Id, false, true));
        bool masked = PrivacyMaskingPolicy.ShouldMask(entry, currentSettings(), model.RevealedId == entry.Id);
        if (PrivacyMaskingPolicy.ShouldMask(entry, currentSettings()))
            Add(masked ? "Reveal" : "Hide", () => { model.ToggleReveal(entry); return Task.CompletedTask; });
        if (!masked)
        {
            Add("OpenDefault", async () => { if (await ReadVisibleAsync(entry) is { } full) await OpenEntryAsync(full); });
            Add("EditClip", () => EditEntryAsync(entry));
            Add("Note", () => EditAnnotationAsync(entry));
            Add("Tags", () => EditAnnotationAsync(entry));
            if (entry.ContentType.IsText() || entry.ContentType == ClipboardContentType.Image) Add("Sticker", () => OpenPreviewAsync(entry, true));
            if (entry.ContentType == ClipboardContentType.Image) Add("SaveEmojiFavorite", () => FavoriteAsync(entry));
        }
        Add(entry.IsPinned ? "Unpin" : "Pin", () => PinAsync(entry));
        Add("Enqueue", () => { queue.Enqueue(entry.Id); return Task.CompletedTask; });
        Add("Delete", () => DeleteAsync(entry));
        menuOpen = true;
        menu.Closed += (_, _) => menuOpen = false;
        if (point is { } at) menu.ShowAt(anchor, at); else menu.ShowAt(anchor);
    }

    private HistorySort CurrentSort() => SortOptions.FirstOrDefault(option =>
        option.Value == currentSettings().Get("app.clipboard_sort_mode"), (Mode: HistorySort.Manual, Value: "manual")).Mode;

    private void RefreshLayoutLabels()
    {
        selecting = true;
        SortBox.ItemsSource = SortOptions.Select(option => presentation.Text("Sort" + option.Mode)).ToArray();
        SortBox.SelectedIndex = Array.FindIndex(SortOptions, option => option.Mode == CurrentSort());
        selecting = false;
        AutomationProperties.SetName(SortBox, presentation.Text("SortHistory"));
        TopButton.Content = presentation.Text("ScrollToTop");
        SplitOption.OnContent = SplitOption.OffContent = presentation.Text("Preview");
        KeepOption.OnContent = KeepOption.OffContent = presentation.Text("KeepWindowOpen");
        AutomationProperties.SetName(SplitOption, presentation.Text("Preview"));
        AutomationProperties.SetName(KeepOption, presentation.Text("KeepWindowOpen"));
        PauseNotice.Text = presentation.Text("Paused");
        NextQueue.Text = presentation.Text("SequentialPaste");
        ResetQueue.Text = presentation.Text("ResetQueue");
        RefreshCards();
    }

    private async void SortChanged(object sender, SelectionChangedEventArgs args)
    {
        if (selecting || SortBox.SelectedIndex < 0) return;
        var option = SortOptions[SortBox.SelectedIndex];
        await RunAsync(async () =>
        {
            await saveOption("app.clipboard_sort_mode", option.Value);
            await model.SortAsync(option.Mode);
        });
    }

    private void ApplyLayout()
    {
        var settings = currentSettings();
        PauseNotice.Visibility = settings.Enabled(SettingsViewModel.Paused) ? Visibility.Visible : Visibility.Collapsed;
        applyingLayout = true;
        SplitOption.IsOn = settings.Enabled("app.split_view");
        KeepOption.IsOn = settings.Enabled("app.window_pinned");
        applyingLayout = false;
        ApplyPreviewVisibility();
        if (AppWindow.Presenter is OverlappedPresenter presenter) presenter.IsAlwaysOnTop = true;
        SearchRow.Visibility = WinVPaste || settings.Enabled("app.show_search_box") ? Visibility.Visible : Visibility.Collapsed;
        TopButton.Visibility = settings.Enabled("app.show_scroll_top_button") ? Visibility.Visible : Visibility.Collapsed;
        TagsButton.Visibility = settings.Enabled("app.tag_manager_enabled") ? Visibility.Visible : Visibility.Collapsed;
        EmojiButton.Visibility = settings.Enabled("app.emoji_panel_enabled") ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ApplyPreviewVisibility()
    {
        DetailPane.Visibility = SplitOption.IsOn ? Visibility.Visible : Visibility.Collapsed;
        DetailColumn.Width = new GridLength(SplitOption.IsOn ? 1 : 0, GridUnitType.Star);
        Panes.ColumnSpacing = SplitOption.IsOn ? 12 : 0;
    }

    private async void LayoutToggled(object sender, RoutedEventArgs args)
    {
        if (applyingLayout || savingLayout || closed || !IsVisible) return;
        var option = (ToggleSwitch)sender;
        string value = option.IsOn ? "true" : "false";
        bool previewChanged = option == SplitOption;
        savingLayout = true;
        SplitOption.IsEnabled = KeepOption.IsEnabled = false;
        try
        {
            if (previewChanged)
            {
                ApplyPreviewVisibility();
                if (!SplitOption.IsOn) SetPreview(null);
            }
            await RunAsync(() => saveOption(previewChanged ? "app.split_view" : "app.window_pinned", value));
        }
        finally
        {
            savingLayout = false;
            if (!closed)
            {
                ApplyLayout();
                SplitOption.IsEnabled = KeepOption.IsEnabled = true;
            }
        }
        if (previewChanged) await RefreshPreviewAsync();
    }

    private async void QueueNext(object sender, RoutedEventArgs args) => await RunAsync(() => paste(null, false, false));
    private void QueueReset(object sender, RoutedEventArgs args) => queue.Reset();

    private void ScrollTop(object sender, RoutedEventArgs args)
    {
        if (model.Items.Count != 0) Clips.ScrollIntoView(model.Items[0], ScrollIntoViewAlignment.Leading);
    }

    private void FocusSearch()
    {
        SearchRow.Visibility = Visibility.Visible;
        if (!SearchBox.IsLoaded)
        {
            SearchBox.Loaded -= FocusLoadedSearch;
            SearchBox.Loaded += FocusLoadedSearch;
            return;
        }
        SearchBox.Focus(FocusState.Programmatic);
        SearchBox.SelectAll();
    }

    private void FocusLoadedSearch(object sender, RoutedEventArgs args)
    {
        SearchBox.Loaded -= FocusLoadedSearch;
        if (IsVisible && SearchRow.Visibility == Visibility.Visible) FocusSearch();
    }

    private async void HandleKey(object sender, KeyRoutedEventArgs args)
    {
        if (composing || menuOpen || EditingAnnotation || ContentDialogOpen()) return;
        bool Down(VirtualKey key) => InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);
        bool ctrl = Down(VirtualKey.Control), shift = Down(VirtualKey.Shift), alt = Down(VirtualKey.Menu);
        bool plain = !ctrl && !shift && !alt;
        if ((args.Key == VirtualKey.F && ctrl && !shift && !alt) || (args.Key == VirtualKey.F3 && plain))
        {
            args.Handled = true;
            FocusSearch();
            return;
        }
        if (args.Key == VirtualKey.Escape && plain)
        {
            args.Handled = true;
            HidePanel();
            return;
        }
        var focus = FocusManager.GetFocusedElement(Root.XamlRoot);
        bool search = ReferenceEquals(focus, SearchBox);
        if (!search && focus is Button or ComboBox or TextBox or AppBarButton or ToggleSwitch) return;
        if (args.Key == VirtualKey.Tab && !ctrl && !alt)
        {
            args.Handled = true;
            TypeFilter.SelectedIndex = (TypeFilter.SelectedIndex + (shift ? -1 : 1) + TypeFilter.Items.Count) % TypeFilter.Items.Count;
        }
        if (args.Key is VirtualKey.Up or VirtualKey.Down && plain)
        {
            if (!currentSettings().Enabled("app.arrow_key_selection")) { args.Handled = !search; return; }
            args.Handled = true;
            int index = Clips.SelectedIndex + (args.Key == VirtualKey.Down ? 1 : -1);
            if (index >= model.Items.Count) await model.LoadMoreAsync();
            if (model.Items.Count > 0)
            {
                Clips.SelectedIndex = Math.Clamp(index, 0, model.Items.Count - 1);
                Clips.ScrollIntoView(Clips.SelectedItem);
            }
            return;
        }
        int slot = args.Key switch
        {
            >= VirtualKey.Number1 and <= VirtualKey.Number9 => args.Key - VirtualKey.Number1,
            >= VirtualKey.NumberPad1 and <= VirtualKey.NumberPad9 => args.Key - VirtualKey.NumberPad1,
            _ => -1
        };
        bool win = Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows);
        uint modifiers = (ctrl ? 2u : 0) | (alt ? 1u : 0) | (shift ? 4u : 0) | (win ? 8u : 0);
        if ((!search || modifiers != 0) && localShortcut(modifiers, (uint)args.Key, model.Selected?.Id, model.TagFilter) is { } local)
        {
            args.Handled = true;
            await RunAsync(() => local);
            return;
        }
        bool quick = currentSettings().Get(SettingsViewModel.QuickModifier) switch
        {
            "ctrl" => ctrl && !shift && !alt && !win, "shift" => shift && !alt && !ctrl && !win,
            "alt" => alt && !ctrl && !shift && !win, "win" => win && !ctrl && !shift && !alt, _ => false
        };
        if (slot >= 0 && quick)
        {
            args.Handled = true;
            var pinned = await workspace.BrowseAsync(new(PageSize: 9), CancellationToken.None);
            if (pinned.Entries.Where(item => item.IsPinned).ElementAtOrDefault(slot) is { } pin)
                await RunAsync(() => paste(pin.Id, false, false));
            return;
        }
        if (model.IsLoading || model.Selected is not { } entry) return;
        if (args.Key == VirtualKey.Enter && !ctrl && !alt)
        {
            args.Handled = true;
            await RunAsync(() => shift ? paste(entry.Id, false, true) : MousePasteAsync(entry));
        }
        if (args.Key == VirtualKey.C && ctrl && !alt && !shift && (!search || SearchBox.SelectionLength == 0))
        {
            args.Handled = true;
            await RunAsync(() => paste(entry.Id, false, true));
        }
        if (args.Key == VirtualKey.Delete && plain && (!search || SearchBox.Text.Length == 0))
        {
            args.Handled = true;
            await RunAsync(() => DeleteAsync(entry));
        }
    }

    private bool ContentDialogOpen() => historyDialog != null;
}
