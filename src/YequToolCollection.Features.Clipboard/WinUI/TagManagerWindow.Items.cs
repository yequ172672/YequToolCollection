using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal sealed partial class TagManagerWindow
{
    private readonly ObservableCollection<ClipboardEntry> entries = [];
    private readonly Button merge = new(), addItem = new(), editItem = new(), noteItem = new(), pasteItem = new(),
        deleteItems = new(), copyItems = new(), moreItems = new();
    private readonly CheckBox manage = new(), usage = new(), gridView = new();
    private readonly Grid itemHost = new();
    private ListViewBase list = null!;
    private Func<AppSettings> settings = null!;
    private Func<long, Task> paste = null!;
    private Func<string, Task> copyText = null!;
    private Func<Task> changed = null!;
    private HistoryCursor? cursor;
    private int loadVersion;

    private void BuildItemPane(Grid columns, Func<string, string, Task> saveOption)
    {
        var panel = new Grid { RowSpacing = 8 };
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        panel.RowDefinitions.Add(new());
        panel.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var options = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var control in new Control[] { addItem, manage, usage, gridView }) options.Children.Add(control);
        panel.Children.Add(options);
        Grid.SetRow(itemHost, 1);
        panel.Children.Add(itemHost);
        gridView.IsChecked = settings().Get("app.tag_manager_view_mode") != "list";
        MakeList();
        gridView.Click += async (_, _) => await RunAsync(async () =>
        {
            await saveOption("app.tag_manager_view_mode", gridView.IsChecked == true ? "grid" : "list");
            MakeList();
        });
        manage.Click += (_, _) => { list.SelectedItems.Clear(); list.SelectionMode = manage.IsChecked == true ?
            ListViewSelectionMode.Multiple : ListViewSelectionMode.Single; UpdateItemActions(); };
        usage.Click += async (_, _) => await LoadItemsAsync(false);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var button in new[] { pasteItem, editItem, noteItem, copyItems, deleteItems, moreItems }) actions.Children.Add(button);
        Grid.SetRow(actions, 2);
        panel.Children.Add(actions);
        Grid.SetColumn(panel, 1);
        columns.Children.Add(panel);
        addItem.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row ||
                await new ManualClipDialog(this, presentation).EditAsync() is not { } draft) return;
            await workspace.AddTaggedClipAsync(draft, row.Usage.Name);
            await ChangedItemsAsync(row);
        });
        editItem.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row || await ReadSelectedAsync() is not { } full ||
                await new ManualClipDialog(this, presentation, full).EditAsync() is not { } draft) return;
            await workspace.SaveManualEditAsync(full, draft);
            await ChangedItemsAsync(row);
        });
        noteItem.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row || await ReadSelectedAsync() is not { } full) return;
            var note = new TextBox { Text = full.Note, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap };
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = Text("Note"), Content = note,
                PrimaryButtonText = Text("Save"), CloseButtonText = Text("Cancel") };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await workspace.SetNoteAsync(full.Id, note.Text);
            await ChangedItemsAsync(row);
        });
        pasteItem.Click += async (_, _) => await RunAsync(PasteItemAsync);
        copyItems.Click += async (_, _) => await RunAsync(async () =>
        {
            var selected = list.SelectedItems.Cast<ClipboardEntry>().ToArray();
            var texts = new List<string>();
            foreach (var item in selected)
            {
                if (await workspace.GetAsync(item.Id) is not { } full || !CanRead(full)) return;
                texts.Add(full.Content);
            }
            if (texts.Count > 0) await copyText(string.Join(Environment.NewLine, texts));
        });
        deleteItems.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row) return;
            var selected = list.SelectedItems.Cast<ClipboardEntry>().ToArray();
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = Text("Delete"),
                Content = string.Format(Text("TagDeleteItemsConfirm"), selected.Length), PrimaryButtonText = Text("Delete"),
                CloseButtonText = Text("Cancel"), DefaultButton = ContentDialogButton.Close };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            foreach (var item in selected) await workspace.DeleteAsync(item.Id);
            await ChangedItemsAsync(row);
        });
        moreItems.Click += async (_, _) => await LoadItemsAsync(true);
    }

    private void MakeList()
    {
        itemHost.Children.Clear();
        list = gridView.IsChecked == true ? new GridView() : new ListView();
        list.SelectionMode = manage.IsChecked == true ? ListViewSelectionMode.Multiple : ListViewSelectionMode.Single;
        list.ItemsSource = entries;
        list.ContainerContentChanging += (sender, args) =>
        {
            if (args.InRecycleQueue || args.Item is not ClipboardEntry item) return;
            var card = args.ItemContainer.ContentTemplateRoot as HistoryCard;
            if (card == null)
            {
                card = new HistoryCard();
                args.ItemContainer.Content = card;
            }
            card.DataContext = item;
            card.Width = list is GridView ? 190 : double.NaN;
            _ = card.RenderAsync(item, presentation, settings(), false, 0, workspace.GetAsync);
            args.Handled = true;
        };
        list.SelectionChanged += (_, _) => UpdateItemActions();
        list.DoubleTapped += async (_, _) => { if (manage.IsChecked != true) await RunAsync(PasteItemAsync); };
        itemHost.Children.Add(list);
        UpdateItemActions();
    }

    private async Task LoadItemsAsync(bool append)
    {
        int version = ++loadVersion;
        if (!append) { entries.Clear(); cursor = null; }
        moreItems.IsEnabled = false;
        if (tags.SelectedItem is not TagRow row) { UpdateItemActions(); return; }
        try
        {
            var page = await workspace.BrowseAsync(new(Tag: row.Usage.Name, PageSize: 80,
                Sort: usage.IsChecked == true ? HistorySort.Usage : HistorySort.Recent, After: cursor, PinsFirst: false), CancellationToken.None);
            if (closed || version != loadVersion) return;
            foreach (var item in page.Entries) entries.Add(item);
            cursor = page.Next;
            UpdateItemActions();
        }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); status.Text = Text("ActionError"); }
    }

    private bool CanRead(ClipboardEntry item) => !PrivacyMaskingPolicy.ShouldMask(item, settings());
    private async Task<ClipboardEntry?> ReadSelectedAsync() => list.SelectedItems.Count == 1 &&
        list.SelectedItem is ClipboardEntry item && await workspace.GetAsync(item.Id) is { } full && CanRead(full) ? full : null;

    private async Task PasteItemAsync()
    {
        if (await ReadSelectedAsync() is not { } entry) return;
        Close();
        await paste(entry.Id);
    }

    private async Task ChangedItemsAsync(TagRow selected)
    {
        await changed();
        await RefreshAsync(selected.Usage.Name);
    }

    private void UpdateItemActions()
    {
        bool single = list.SelectedItems.Count == 1 && list.SelectedItem is ClipboardEntry entry && CanRead(entry);
        pasteItem.IsEnabled = editItem.IsEnabled = noteItem.IsEnabled = single;
        addItem.IsEnabled = tags.SelectedItem != null;
        deleteItems.IsEnabled = list.SelectedItems.Count > 0;
        copyItems.Visibility = manage.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        copyItems.IsEnabled = deleteItems.IsEnabled && list.SelectedItems.Cast<ClipboardEntry>().All(CanRead);
        moreItems.Visibility = cursor == null ? Visibility.Collapsed : Visibility.Visible;
        moreItems.IsEnabled = cursor != null;
    }

    private void RefreshItemLabels()
    {
        addItem.Content = Text("TagAddItem");
        pasteItem.Content = Text("Paste");
        editItem.Content = Text("EditClip");
        noteItem.Content = Text("Note");
        manage.Content = Text("TagManageItems");
        usage.Content = Text("TagSortUsage");
        gridView.Content = Text("TagGridView");
        copyItems.Content = Text("TagCopySelected");
        deleteItems.Content = Text("Delete");
        moreItems.Content = Text("LoadMore");
    }
}
