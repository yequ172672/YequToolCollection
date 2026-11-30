using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal sealed partial class TagManagerWindow : Window
{
    private readonly Presentation presentation;
    private readonly HistoryWorkspace workspace;
    private readonly Grid root = new() { Padding = new Thickness(12), RowSpacing = 8 };
    private readonly ListView tags = new() { SelectionMode = ListViewSelectionMode.Single };
    private readonly TextBox name = new(), search = new();
    private TagRow[] rows = [];
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button create = new(), rename = new(), delete = new(), color = new(), close = new();
    private bool closed, busy;

    internal TagManagerWindow(Presentation presentation, HistoryWorkspace workspace, Func<Task> changed,
        Func<AppSettings> settings, Func<long, Task> paste, Func<string, Task> copyText, Func<string, string, Task> saveOption)
    {
        this.presentation = presentation;
        this.workspace = workspace;
        root.RowDefinitions.Add(new());
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        root.RowDefinitions.Add(new() { Height = GridLength.Auto });
        var columns = new Grid { ColumnSpacing = 12 };
        columns.ColumnDefinitions.Add(new() { Width = new GridLength(200) });
        columns.ColumnDefinitions.Add(new());
        var sidebar = new Grid { RowSpacing = 8 };
        sidebar.RowDefinitions.Add(new() { Height = GridLength.Auto });
        sidebar.RowDefinitions.Add(new());
        sidebar.Children.Add(search);
        Grid.SetRow(tags, 1);
        sidebar.Children.Add(tags);
        columns.Children.Add(sidebar);
        root.Children.Add(columns);
        this.settings = settings;
        this.paste = paste;
        this.copyText = copyText;
        this.changed = changed;
        BuildItemPane(columns, saveOption);
        search.TextChanged += (_, _) => FilterTags((tags.SelectedItem as TagRow)?.Usage.Name);
        search.KeyDown += async (_, e) =>
        {
            if (e.Key != global::Windows.System.VirtualKey.Enter || string.IsNullOrWhiteSpace(search.Text)) return;
            e.Handled = true;
            if (rows.FirstOrDefault(row => TagPolicy.EqualsAsciiIgnoreCase(row.Usage.Name, search.Text.Trim())) is { } match)
                tags.SelectedItem = match;
            else await RunAsync(async () =>
            {
                var value = TagPolicy.Normalize([search.Text]).FirstOrDefault();
                if (value == null || TagPolicy.IsSensitive([value])) return;
                await workspace.SaveTagAsync(new(value));
                await changed();
                await RefreshAsync(value);
            });
        };
        var edit = new StackPanel { Spacing = 8 };
        edit.Children.Add(name);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        foreach (var button in new[] { create, rename, merge, delete, color, close }) actions.Children.Add(button);
        edit.Children.Add(actions);
        Grid.SetRow(edit, 1);
        root.Children.Add(edit);
        Grid.SetRow(status, 2);
        root.Children.Add(status);
        create.Click += async (_, _) => await RunAsync(async () =>
        {
            string value = ReadName();
            if (TagPolicy.IsSensitive([value])) throw new InvalidOperationException();
            await workspace.SaveTagAsync(new(value, null));
            await changed();
            await RefreshAsync(value);
        });
        rename.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row) return;
            string value = ReadName();
            await workspace.ChangeTagAsync(row.Usage.Name, value);
            await changed();
            await RefreshAsync(value);
        });
        delete.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row) return;
            var confirm = new ContentDialog
            {
                XamlRoot = root.XamlRoot, Title = Text("DeleteTag"), Content = row.Usage.Name,
                PrimaryButtonText = Text("Delete"), CloseButtonText = Text("Cancel"), DefaultButton = ContentDialogButton.Close
            };
            if (await confirm.ShowAsync() != ContentDialogResult.Primary || closed) return;
            await workspace.ChangeTagAsync(row.Usage.Name, null);
            await changed();
            await RefreshAsync(null);
        });
        color.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row) return;
            var picker = new ColorPicker { IsAlphaEnabled = false, IsHexInputVisible = true };
            var content = new StackPanel { Spacing = 6 };
            var palette = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
            foreach (uint rgb in new uint[] { 0xE75B8E, 0xD74F53, 0xE98637, 0xE7B536, 0x70A54C, 0x3D9C93, 0x4983D4, 0x9565CE })
            {
                var shade = global::Windows.UI.Color.FromArgb(255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
                var swatch = new Button { Width = 26, Height = 26, MinWidth = 0, MinHeight = 0,
                    Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(shade) };
                Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(swatch, $"#{rgb:X6}");
                swatch.Click += (_, _) => picker.Color = shade;
                palette.Children.Add(swatch);
            }
            if (row.Usage.Color is { Length: 7 } hex && uint.TryParse(hex.AsSpan(1), System.Globalization.NumberStyles.HexNumber, null, out uint selected))
                picker.Color = global::Windows.UI.Color.FromArgb(255, (byte)(selected >> 16), (byte)(selected >> 8), (byte)selected);
            content.Children.Add(palette);
            content.Children.Add(picker);
            var dialog = new ContentDialog
            {
                XamlRoot = root.XamlRoot, Title = Text("TagColor"), Content = content,
                PrimaryButtonText = Text("Save"), SecondaryButtonText = Text("TagResetColor"), CloseButtonText = Text("Cancel")
            };
            var result = await dialog.ShowAsync();
            if (result == ContentDialogResult.None || closed) return;
            var value = picker.Color;
            await workspace.SaveTagAsync(new(row.Usage.Name,
                result == ContentDialogResult.Secondary ? null : $"#{value.R:X2}{value.G:X2}{value.B:X2}"));
            await changed();
            await RefreshAsync(row.Usage.Name);
        });
        merge.Click += async (_, _) => await RunAsync(async () =>
        {
            if (tags.SelectedItem is not TagRow row) return;
            string target = ReadName();
            if (!rows.Any(other => other.Usage.Name == target && other != row)) return;
            var dialog = new ContentDialog { XamlRoot = root.XamlRoot, Title = Text("MergeTag"),
                Content = row.Usage.Name + " → " + target, PrimaryButtonText = Text("MergeTag"), CloseButtonText = Text("Cancel") };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            await workspace.ChangeTagAsync(row.Usage.Name, target, merge: true);
            await changed();
            await RefreshAsync(target);
        });
        tags.SelectionChanged += async (_, _) =>
        {
            UpdateButtons();
            await LoadItemsAsync(false);
        };
        close.Click += (_, _) => Close();
        Content = root;
        WindowChrome.UsePanel(this, root);
        AppWindow.Resize(WindowChrome.ToPhysicalSize(this, 880, 570));
        presentation.LanguageChanged += RefreshPresentation;
        presentation.ThemeChanged += RefreshPresentation;
        Closed += (_, _) =>
        {
            closed = true;
            presentation.LanguageChanged -= RefreshPresentation;
            presentation.ThemeChanged -= RefreshPresentation;
        };
        RefreshPresentation();
        UpdateButtons();
    }

    internal Task RefreshCurrentAsync() => busy || manage.IsChecked == true || closed ? Task.CompletedTask :
        RefreshAsync((tags.SelectedItem as TagRow)?.Usage.Name);

    internal async Task RefreshAsync(string? selected)
    {
        rows = (await workspace.TagUsagesAsync()).Select(tag => new TagRow(tag)).ToArray();
        if (closed) return;
        FilterTags(selected);
    }

    private void FilterTags(string? selected)
    {
        var filtered = rows.Where(row => row.Usage.Name.Contains(search.Text.Trim(), StringComparison.OrdinalIgnoreCase)).ToArray();
        tags.ItemsSource = filtered;
        tags.SelectedItem = filtered.FirstOrDefault(row => row.Usage.Name == selected) ?? filtered.FirstOrDefault();
    }

    private string ReadName() => TagPolicy.Normalize([name.Text]).FirstOrDefault()
        ?? throw new InvalidDataException(Text("TagNameRequired"));

    private void UpdateButtons()
    {
        var row = tags.SelectedItem as TagRow;
        merge.IsEnabled = rename.IsEnabled = delete.IsEnabled = row != null && !TagPolicy.IsSensitive([row.Usage.Name]);
        color.IsEnabled = row != null;
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        status.Text = "";
        try { await action(); }
        catch (InvalidDataException error) { status.Text = error.Message; }
        catch (Exception error) { System.Diagnostics.Trace.TraceError(error.ToString()); status.Text = Text("ActionError"); }
        finally { busy = false; }
    }

    private void RefreshPresentation()
    {
        presentation.ApplyTo(root);
        Title = Text("TagManager");
        name.Header = Text("TagName");
        search.PlaceholderText = Text("FilterTag");
        merge.Content = Text("MergeTag");
        RefreshItemLabels();
        create.Content = Text("CreateTag");
        rename.Content = Text("RenameTag");
        delete.Content = Text("DeleteTag");
        color.Content = Text("TagColor");
        close.Content = Text("Close");
    }

    private string Text(string key) => presentation.Text(key);
    private sealed record TagRow(TagUsage Usage)
    {
        public override string ToString() => $"{Usage.Name} ({Usage.Count:N0})";
    }
}
