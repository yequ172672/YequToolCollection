using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.App;

public partial class TagManagerWindow : Window
{
    private static readonly string[] Palette =
        ["#E75B8E", "#D74F53", "#E98637", "#E7B536", "#70A54C", "#3D9C93", "#4983D4", "#9565CE"];
    private const string ViewSetting = "app.tag_manager_view_mode";
    private readonly HistoryWorkspace workspace;
    private readonly ISettingsStore? settings;
    private readonly ObservableCollection<ClipboardEntry> clips = [];
    private TagRow[] tags = [];
    private HistoryCursor? next;
    private string? itemTag;
    private bool busy;
    private bool updatingTags;
    private bool refreshPending;
    private TagRow? Selection => Tags.SelectedItem as TagRow;
    internal bool Changed { get; private set; }
    internal long? PasteId { get; private set; }
    internal string? CopyText { get; private set; }

    internal TagManagerWindow(HistoryWorkspace workspace, string? initialTag, ISettingsStore? settings = null)
    {
        this.workspace = workspace;
        this.settings = settings;
        InitializeComponent();
        Items.ItemsSource = clips;
        Loaded += async (_, _) => await PerformAsync(async () =>
        {
            if (settings is not null)
                GridView.IsChecked = (await settings.LoadAsync()).Get(ViewSetting) != "list";
            ApplyItemLayout();
            await ReloadAsync(initialTag);
        });
        Closing += (_, args) => args.Cancel = busy;
        UpdateSelection();
    }

    private sealed record TagRow(string Name, string? Color, long Count, Brush Brush);

    private async Task ReloadAsync(string? select)
    {
        tags = (await workspace.TagUsagesAsync()).Select(tag =>
            new TagRow(tag.Name, tag.Color, tag.Count, HistoryWindow.ReadTagColor(tag.Color) ?? DefaultTagColor(tag.Name))).ToArray();
        FilterTags(select);
        await LoadItemsAsync();
    }

    private void FilterTags(string? select)
    {
        string query = TagSearch.Text.Trim();
        var visible = tags.Where(tag => tag.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToArray();
        updatingTags = true;
        Tags.ItemsSource = visible;
        Tags.SelectedItem = visible.FirstOrDefault(tag => tag.Name == select) ?? visible.FirstOrDefault();
        updatingTags = false;
        EmptyTags.Visibility = visible.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyTags.SetResourceReference(TextBlock.TextProperty, query.Length == 0 ? "NoTags" : "NoMatchingTags");
        UpdateSelection();
    }

    private async void TagSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (Tags is null || busy || updatingTags)
            return;
        var previous = Selection;
        bool focus = TagSearch.IsKeyboardFocusWithin;
        FilterTags(previous?.Name);
        if (previous != Selection)
        {
            await PerformAsync(() => LoadItemsAsync());
            if (focus && IsActive)
                TagSearch.Focus();
        }
    }

    private void ClearTagSearch(object sender, RoutedEventArgs e)
    {
        TagSearch.Clear();
        TagSearch.Focus();
    }

    internal async Task RefreshAsync()
    {
        if (busy || ManageItems.IsChecked == true)
        {
            refreshPending = true;
            return;
        }
        refreshPending = false;
        if (IsVisible)
            await PerformAsync(() => ReloadAsync(Selection?.Name));
    }

    private async void TagSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;
        e.Handled = true;
        string name = TagSearch.Text.Trim();
        if (tags.FirstOrDefault(tag => TagPolicy.EqualsAsciiIgnoreCase(tag.Name, name)) is { } existing)
            Tags.SelectedItem = existing;
        else if (name.Length > 0)
            await CreateAsync(name);
    }

    private async void Selected(object sender, SelectionChangedEventArgs e)
    {
        if (!updatingTags && !busy)
            await PerformAsync(() => LoadItemsAsync());
    }

    private void UpdateSelection()
    {
        var tag = Selection;
        if (tag is null)
            Heading.SetResourceReference(TextBlock.TextProperty, "Tags");
        else
            Heading.Text = $"#{tag.Name} · {tag.Count:N0}";
        TagActions.IsEnabled = tag is not null && !TagPolicy.IsSensitive([tag.Name]);
        ItemToolbar.Visibility = ItemActions.Visibility = Colors.Visibility = tag is null ? Visibility.Collapsed : Visibility.Visible;
        UpdateSwatches(tag);
        UpdateItemActions();
    }

    private async Task LoadItemsAsync(bool more = false)
    {
        string? selectedTag = Selection?.Name;
        if (selectedTag != itemTag)
        {
            itemTag = selectedTag;
            ManageItems.IsChecked = false;
            Items.SelectionMode = SelectionMode.Single;
        }
        if (!more)
        {
            next = null;
            clips.Clear();
        }
        if (Selection is { } tag)
        {
            var sort = UsageSort.IsChecked == true ? HistorySort.Usage : HistorySort.Activity;
            var page = await workspace.BrowseAsync(new(Tag: tag.Name, PageSize: 80, Sort: sort, After: next, PinsFirst: false),
                CancellationToken.None);
            foreach (var item in page.Entries.Where(item => item.Tags.Contains(tag.Name, StringComparer.Ordinal)))
                clips.Add(item);
            next = page.Next;
        }
        UpdateSelection();
    }

    private void UpdateSwatches(TagRow? tag)
    {
        Swatches.Children.Clear();
        if (tag is null)
            return;
        foreach (string color in Palette)
        {
            bool selected = string.Equals(tag.Color, color, StringComparison.OrdinalIgnoreCase);
            var swatch = new System.Windows.Controls.Button
            {
                Padding = new Thickness(4), Margin = new Thickness(0, 0, 4, 3), MinHeight = 23,
                Content = new System.Windows.Shapes.Ellipse { Width = 13, Height = 13, Fill = HistoryWindow.ReadTagColor(color) },
                ToolTip = $"{Presentation.Text("TagColor")} {color}"
            };
            System.Windows.Automation.AutomationProperties.SetName(swatch, $"{Presentation.Text("TagColor")} {color}");
            if (selected)
            {
                swatch.SetResourceReference(BackgroundProperty, "Active");
                swatch.SetResourceReference(BorderBrushProperty, "AccentBorder");
            }
            swatch.Click += async (_, _) => await SaveColorAsync(tag.Name, color);
            Swatches.Children.Add(swatch);
        }
        AddColorButton("TagCustomColor", () => PickColorAsync(tag));
        AddColorButton("TagResetColor", () => SaveColorAsync(tag.Name, null), tag.Color is not null);
    }

    private void AddColorButton(string key, Func<Task> action, bool enabled = true)
    {
        var button = new System.Windows.Controls.Button { Padding = new Thickness(7, 3, 7, 3), Margin = new Thickness(0, 0, 4, 3), IsEnabled = enabled };
        button.SetResourceReference(ContentControl.ContentProperty, key);
        button.Click += async (_, _) => await action();
        Swatches.Children.Add(button);
    }

    private Task SaveColorAsync(string name, string? color) =>
        ChangeAsync(() => workspace.SaveTagAsync(new(name, color)), name);

    private async Task PickColorAsync(TagRow tag)
    {
        var color = ((SolidColorBrush)tag.Brush).Color;
        using var picker = new System.Windows.Forms.ColorDialog
        {
            FullOpen = true,
            Color = System.Drawing.Color.FromArgb(color.R, color.G, color.B)
        };
        if (picker.ShowDialog(new ColorDialogOwner(new WindowInteropHelper(this).Handle)) == System.Windows.Forms.DialogResult.OK)
            await SaveColorAsync(tag.Name, $"#{picker.Color.R:X2}{picker.Color.G:X2}{picker.Color.B:X2}");
    }

    private sealed record ColorDialogOwner(nint Handle) : System.Windows.Forms.IWin32Window;

    private async void TagDotClick(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: TagRow tag })
            await PickColorAsync(tag);
    }

    private static Brush DefaultTagColor(string name)
    {
        int hash = 0;
        foreach (char character in name)
            hash = unchecked(31 * hash + character);
        double hue = Math.Abs((hash * 137.508 + (hash >> 3)) % 360);
        byte Channel(double offset)
        {
            double k = (offset + hue / 30) % 12;
            double value = 0.55 - 0.36 * Math.Max(-1, Math.Min(Math.Min(k - 3, 9 - k), 1));
            return (byte)Math.Round(255 * value);
        }
        var brush = new SolidColorBrush(Color.FromRgb(Channel(0), Channel(8), Channel(4)));
        brush.Freeze();
        return brush;
    }

    private async void CreateClick(object sender, RoutedEventArgs e)
    {
        if (TagValueDialog.Ask(this, "CreateTag", "TagName", TagSearch.Text.Trim()) is { } name)
            await CreateAsync(name);
    }

    private async Task CreateAsync(string name)
    {
        if (!AvailableName(name))
            return;
        updatingTags = true;
        TagSearch.Clear();
        updatingTags = false;
        await ChangeAsync(() => workspace.SaveTagAsync(new(name)), name);
    }

    private void TagActionsClick(object sender, RoutedEventArgs e)
    {
        if (Selection is not { } tag || TagPolicy.IsSensitive([tag.Name]))
            return;
        var menu = new ContextMenu { PlacementTarget = TagActions, Placement = PlacementMode.Bottom };
        Add("RenameTag", () => RenameAsync(tag.Name));
        Add("MergeTag", () => MergeAsync(tag.Name), tags.Length > 1);
        Add("DeleteTag", () => DeleteTagAsync(tag.Name));
        menu.IsOpen = true;

        void Add(string key, Func<Task> action, bool enabled = true)
        {
            var item = new System.Windows.Controls.MenuItem { IsEnabled = enabled };
            item.SetResourceReference(HeaderedItemsControl.HeaderProperty, key);
            item.Click += async (_, _) => await action();
            menu.Items.Add(item);
        }
    }

    private async Task RenameAsync(string name)
    {
        if (TagValueDialog.Ask(this, "RenameTag", "TagName", name) is not { } replacement ||
            replacement == name || !AvailableName(replacement, name))
            return;
        await ChangeAsync(() => workspace.ChangeTagAsync(name, replacement), replacement);
    }

    private async Task MergeAsync(string name)
    {
        string[] destinations = tags.Where(tag => tag.Name != name).Select(tag => tag.Name).ToArray();
        if (destinations.Length > 0 && TagValueDialog.Ask(this, "MergeTag", "MergeDestination", null, destinations) is { } target &&
            Confirm("MergeTag", "ConfirmMergeTag", $"{name} → {target}"))
            await ChangeAsync(() => workspace.ChangeTagAsync(name, target, merge: true), target);
    }

    private async Task DeleteTagAsync(string name)
    {
        if (Confirm("DeleteTag", "ConfirmDeleteTag", name))
            await ChangeAsync(() => workspace.ChangeTagAsync(name, null), null);
    }

    private bool Confirm(string title, string message, string? details = null) =>
        ChoiceDialog.Choose(this, title, message, details, ("Confirm", "yes")) == "yes";

    private bool AvailableName(string name, string? except = null)
    {
        if (name.Length > 0 && !tags.Any(tag => tag.Name != except && TagPolicy.EqualsAsciiIgnoreCase(tag.Name, name)))
            return true;
        Notice.SetResourceReference(TextBlock.TextProperty, "TagNameRequired");
        return false;
    }

    private async void AddItemClick(object sender, RoutedEventArgs e)
    {
        if (Selection is not { } tag)
            return;
        var dialog = new ManualClipWindow { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Draft is { } draft)
            await ChangeAsync(async () => { await workspace.AddTaggedClipAsync(draft, tag.Name); }, tag.Name);
    }

    private ClipboardEntry? SelectedClip => Items.SelectedItems.Count == 1 ? Items.SelectedItem as ClipboardEntry : null;
    private static bool CanRead(ClipboardEntry clip) => !clip.IsUnavailable && !TagPolicy.IsSensitive(clip.Tags);

    private async void EditItemClick(object sender, RoutedEventArgs e)
    {
        if (SelectedClip is not { } clip || await workspace.GetAsync(clip.Id) is not { } full || !CanRead(full))
            return;
        var dialog = new ManualClipWindow(full, textOnly: true) { Owner = this };
        if (dialog.ShowDialog() == true && dialog.Draft is { } draft)
            await ChangeAsync(() => workspace.EditClipAsync(clip.Id, draft), Selection?.Name);
    }

    private async void EditNoteClick(object sender, RoutedEventArgs e)
    {
        if (SelectedClip is { } clip && CanRead(clip) &&
            TagValueDialog.Ask(this, "Note", "Note", clip.Note, allowEmpty: true) is { } note)
            await ChangeAsync(() => workspace.SetNoteAsync(clip.Id, note), Selection?.Name);
    }

    private void ItemSelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateItemActions();

    private void UpdateItemActions()
    {
        if (PasteItem is null)
            return;
        var clip = SelectedClip;
        PasteItem.IsEnabled = EditNote.IsEnabled = clip is not null && CanRead(clip);
        EditItem.IsEnabled = clip?.ContentType.IsText() == true && CanRead(clip);
        DeleteItems.IsEnabled = Items.SelectedItems.Count > 0;
        CopyItems.Visibility = ManageItems.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        CopyItems.IsEnabled = Items.SelectedItems.Count > 0 && Items.SelectedItems.Cast<ClipboardEntry>().All(CanRead);
        MoreItems.Visibility = next is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyItems.Visibility = clips.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyItems.SetResourceReference(TextBlock.TextProperty, Selection is null ? "SelectTag" : "TagEmptyItems");
    }

    private void PasteClick(object sender, RoutedEventArgs e)
    {
        if (SelectedClip is not { } clip || !CanRead(clip))
            return;
        PasteId = clip.Id;
        DialogResult = true;
    }

    private void ItemDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ManageItems.IsChecked != true && e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Items, source) is ListBoxItem)
            PasteClick(sender, e);
    }

    private async void CopyClick(object sender, RoutedEventArgs e)
    {
        var entries = Items.SelectedItems.Cast<ClipboardEntry>().ToArray();
        await PerformAsync(async () =>
        {
            var payloads = new List<string>();
            foreach (var entry in entries)
            {
                if (await workspace.GetAsync(entry.Id) is { } full && CanRead(full))
                    payloads.Add(full.Content);
            }
            if (payloads.Count > 0)
                CopyText = string.Join(Environment.NewLine, payloads);
        });
        if (CopyText is not null)
            DialogResult = true;
    }

    private async void DeleteItemsClick(object sender, RoutedEventArgs e)
    {
        long[] ids = Items.SelectedItems.Cast<ClipboardEntry>().Select(clip => clip.Id).ToArray();
        if (ids.Length == 0 || !Confirm("Delete", "TagDeleteItemsConfirm", ids.Length.ToString("N0", CultureInfo.CurrentCulture)))
            return;
        await ChangeAsync(async () =>
        {
            foreach (long id in ids)
            {
                await workspace.DeleteAsync(id);
                Changed = true;
            }
        }, Selection?.Name);
    }

    private async void ManageClick(object sender, RoutedEventArgs e)
    {
        Items.UnselectAll();
        Items.SelectionMode = ManageItems.IsChecked == true ? SelectionMode.Extended : SelectionMode.Single;
        UpdateItemActions();
        if (refreshPending && ManageItems.IsChecked != true)
            await RefreshAsync();
    }

    private async void ItemLayoutChanged(object sender, RoutedEventArgs e)
    {
        if (ReferenceEquals(sender, UsageSort))
            await PerformAsync(() => LoadItemsAsync());
        else
        {
            ApplyItemLayout();
            if (settings is not null)
                await PerformAsync(() => settings.SaveAsync(new Dictionary<string, string>
                {
                    [ViewSetting] = GridView.IsChecked == true ? "grid" : "list"
                }));
        }
    }

    private void ApplyItemLayout()
    {
        bool grid = GridView.IsChecked == true;
        Items.ItemsPanel = (ItemsPanelTemplate)FindResource(grid ? "TagClipGrid" : "TagClipList");
        Items.ItemContainerStyle = (Style)FindResource(grid ? "TagGridRow" : "TagListRow");
    }

    private async void MoreClick(object sender, RoutedEventArgs e) => await PerformAsync(() => LoadItemsAsync(more: true));

    private Task ChangeAsync(Func<Task> change, string? select) => PerformAsync(async () =>
    {
        await change();
        Changed = true;
        if (select is not null && !select.Contains(TagSearch.Text.Trim(), StringComparison.CurrentCultureIgnoreCase))
        {
            updatingTags = true;
            TagSearch.Clear();
            updatingTags = false;
        }
        await ReloadAsync(select);
    });

    private async Task PerformAsync(Func<Task> operation)
    {
        if (busy)
            return;
        busy = true;
        Editor.IsEnabled = false;
        Notice.Text = "";
        try { await operation(); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError("Tag manager failed: {0}", error.GetType().Name);
            Notice.SetResourceReference(TextBlock.TextProperty, "ActionError");
        }
        finally
        {
            Editor.IsEnabled = true;
            busy = false;
            if (refreshPending && ManageItems.IsChecked != true)
                _ = Dispatcher.InvokeAsync(RefreshAsync);
        }
    }
}

internal sealed class TagValueDialog : Window
{
    private TagValueDialog(Window owner, string title, string label, string? initial,
        string[]? options, bool allowEmpty)
    {
        Owner = owner;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        ShowInTaskbar = false;
        Width = 380;
        SetResourceReference(StyleProperty, "ShellWindow");
        SetResourceReference(TitleProperty, title);
        var panel = new StackPanel { Margin = new Thickness(15) };
        var name = new System.Windows.Controls.Label { Padding = new Thickness(0, 0, 0, 5) };
        name.SetResourceReference(ContentControl.ContentProperty, label);
        panel.Children.Add(name);
        var text = new System.Windows.Controls.TextBox
        {
            Text = initial ?? "", AcceptsReturn = allowEmpty, TextWrapping = TextWrapping.Wrap,
            MinHeight = allowEmpty ? 75 : 29
        };
        var list = new System.Windows.Controls.ComboBox { ItemsSource = options, SelectedIndex = 0 };
        var input = options is null ? (System.Windows.Controls.Control)text : list;
        name.Target = input;
        panel.Children.Add(input);
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 10, 0, 0) };
        var cancel = new System.Windows.Controls.Button { IsCancel = true, Margin = new Thickness(0, 0, 6, 0) };
        cancel.SetResourceReference(ContentControl.ContentProperty, "Cancel");
        var save = new System.Windows.Controls.Button { IsDefault = true };
        save.SetResourceReference(ContentControl.ContentProperty, "Save");
        save.Click += (_, _) =>
        {
            string? value = options is null ? text.Text.Trim() : list.SelectedItem as string;
            if (allowEmpty || value is { Length: > 0 })
            {
                Value = value;
                DialogResult = true;
            }
        };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
        panel.Children.Add(buttons);
        Content = panel;
        Loaded += (_, _) => { input.Focus(); if (options is null) text.SelectAll(); };
    }

    private string? Value { get; set; }

    internal static string? Ask(Window owner, string title, string label, string? initial,
        string[]? options = null, bool allowEmpty = false)
    {
        var dialog = new TagValueDialog(owner, title, label, initial, options, allowEmpty);
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }
}
