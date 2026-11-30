using HotkeyChord = YequToolCollection.Contracts.Ipc.HotkeyChord;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class ClipboardSettingsPage
{
    private TextBox Input(string key, string value = "", bool multiline = false)
    {
        var box = new TextBox { Text = value, AcceptsReturn = multiline, TextWrapping = TextWrapping.Wrap };
        box.Header = presentation.Text(key);
        return box;
    }

    private Task<ContentDialogResult> AskAsync(string title, object content, string primary) =>
        new ContentDialog { XamlRoot = XamlRoot, Title = presentation.Text(title), Content = content,
            PrimaryButtonText = presentation.Text(primary), CloseButtonText = presentation.Text("Cancel"),
            DefaultButton = ContentDialogButton.Close }.ShowAsync().AsTask();

    private async Task<bool> ConfirmAsync(string title, string message) =>
        await AskAsync(title, presentation.Text(message), title) == ContentDialogResult.Primary;

    private FrameworkElement PathField(SettingField field)
    {
        var row = new StackPanel { Spacing = 4 };
        var text = Input(field.Definition.Label, field.Value);
        Translate(field.Definition.Label, value => text.Header = value);
        text.TextChanged += (_, _) => field.Value = text.Text;
        field.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(field.Value) && text.Text != field.Value) text.Text = field.Value; };
        row.Children.Add(text);
        row.Children.Add(ActionButton("Browse", async () =>
        {
            if (field.Definition.Kind == SettingKind.Folder)
            {
                var picker = new FolderPicker();
                picker.FileTypeFilter.Add("*");
                InitializeWithWindow.Initialize(picker, owner);
                if (await picker.PickSingleFolderAsync() is { } folder) text.Text = folder.Path;
            }
            else
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".exe");
                InitializeWithWindow.Initialize(picker, owner);
                if (await picker.PickSingleFileAsync() is { } file) text.Text = file.Path;
            }
        }));
        return row;
    }

    private void AddClearFilters(StackPanel panel, Func<HistoryClearFilter, Task<int>> clear, Func<Task> changed)
    {
        var types = new ComboBox { Header = presentation.Text("ContentType") };
        types.Items.Add(new ComboBoxItem { Content = presentation.Text("All") });
        foreach (var kind in Enum.GetValues<ClipboardContentType>())
            types.Items.Add(new ComboBoxItem { Content = presentation.Text(kind.ToString()), Tag = kind });
        types.SelectedIndex = 0;
        var tag = Input("FilterTag");
        var age = Input("FilterAge");
        panel.Children.Add(types);
        panel.Children.Add(tag);
        panel.Children.Add(age);
        panel.Children.Add(ActionButton("ClearHistory", async () =>
        {
            long? cutoff = null;
            if (!string.IsNullOrWhiteSpace(age.Text))
            {
                if (!int.TryParse(age.Text, out int days) || days is < 1 or > 36500) throw new SettingsApplyException("InvalidValue");
                cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
            }
            var filter = new HistoryClearFilter(((ComboBoxItem)types.SelectedItem).Tag as ClipboardContentType?,
                string.IsNullOrWhiteSpace(tag.Text) ? null : tag.Text.Trim(), cutoff);
            if (!await ConfirmAsync("ClearHistory", filter == new HistoryClearFilter() ? "ClearConfirm" : "ClearFilteredConfirm")) return;
            int removed = await clear(filter);
            await changed();
            status.Text = string.Format(presentation.Text("ClearComplete"), removed);
        }));
    }

    private void AddRules(StackPanel panel)
    {
        var field = model.Field("app.app_cleanup_policies");
        var list = new ListView { MaxHeight = 180, Header = presentation.Text("PerAppRules") };
        List<PerAppPolicy> Rules() => JsonSerializer.Deserialize<List<PerAppPolicy>>(field.Value) ?? [];
        void Refresh()
        {
            try { list.ItemsSource = Rules().Select(rule => $"{presentation.Text(rule.Action == "ignore" ? "Ignore" : "Replace")}  {rule.AppName}  {rule.AppPath}").ToArray(); }
            catch (JsonException) { list.ItemsSource = null; }
        }
        field.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(field.Value)) Refresh(); };
        Refresh();
        panel.Children.Add(list);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(buttons);
        buttons.Children.Add(ActionButton("AddRule", () => EditAsync(-1)));
        buttons.Children.Add(ActionButton("EditRule", () => list.SelectedIndex < 0 ? Task.CompletedTask : EditAsync(list.SelectedIndex)));
        buttons.Children.Add(ActionButton("RemoveRule", () =>
        {
            if (list.SelectedIndex >= 0)
            {
                var rules = Rules();
                rules.RemoveAt(list.SelectedIndex);
                field.Value = JsonSerializer.Serialize(rules);
            }
            return Task.CompletedTask;
        }));
        async Task EditAsync(int index)
        {
            var rules = Rules();
            var rule = index < 0 ? new PerAppPolicy { Id = Guid.NewGuid().ToString("N") } : rules[index];
            var content = new StackPanel { Spacing = 5 };
            var enabled = new CheckBox { Content = presentation.Text("Enabled"), IsChecked = rule.Enabled };
            var name = Input("AppName", rule.AppName);
            var path = Input("AppPath", rule.AppPath);
            var action = new ComboBox { ItemsSource = new[] { presentation.Text("Replace"), presentation.Text("Ignore") },
                Header = presentation.Text("RuleAction"), SelectedIndex = rule.Action == "ignore" ? 1 : 0 };
            var cleanup = Input("GlobalCleanup", rule.CleanupRules, true);
            foreach (var control in new Control[] { enabled, name, path, action, cleanup }) content.Children.Add(control);
            var checks = Enum.GetValues<ClipboardContentType>().Select(type => new CheckBox { Content = presentation.Text(type.ToString()),
                Tag = type, IsChecked = rule.ContentTypes.Contains(type) }).ToArray();
            foreach (var check in checks) content.Children.Add(check);
            if (await AskAsync(index < 0 ? "AddRule" : "EditRule", new ScrollViewer { Content = content, MaxHeight = 430 }, "Save") != ContentDialogResult.Primary) return;
            if (string.IsNullOrWhiteSpace(name.Text) && string.IsNullOrWhiteSpace(path.Text)) throw new SettingsApplyException("AppRuleTargetRequired");
            var kinds = checks.Where(check => check.IsChecked == true).Select(check => (ClipboardContentType)check.Tag).ToArray();
            if (kinds.Length == 0 && action.SelectedIndex == 0) throw new SettingsApplyException("SelectContentType");
            var modified = rule with { Enabled = enabled.IsChecked == true, AppName = name.Text.Trim(), AppPath = path.Text.Trim(),
                Action = action.SelectedIndex == 1 ? "ignore" : "clean", CleanupRules = cleanup.Text, ContentTypes = kinds };
            if (index < 0) rules.Add(modified); else rules[index] = modified;
            field.Value = JsonSerializer.Serialize(rules);
        }
    }

    private sealed record ShortcutRow(ClipboardEntry Entry, string Label)
    {
        public override string ToString() => Label;
    }

    private void AddShortcuts(StackPanel panel, TierStorage profile, Func<Task> changed)
    {
        var query = Input("Search");
        var entries = new ListView { Header = presentation.Text("ItemShortcuts"), MaxHeight = 200 };
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(query);
        panel.Children.Add(entries);
        panel.Children.Add(actions);
        HistoryCursor? next = null;
        string previous = "";
        void Add(ClipboardEntry entry)
        {
            var label = TagPolicy.IsSensitive(entry.Tags) ? presentation.Text("Sensitive") : entry.Preview;
            entries.Items.Add(new ShortcutRow(entry, $"#{entry.Id} · {label}   {entry.ItemHotkey}  {entry.MoveToGroupHotkey}"));
        }
        async Task SearchAsync(bool append)
        {
            if (!append || previous != query.Text.Trim()) { entries.Items.Clear(); next = null; }
            else if (next == null) return;
            previous = query.Text.Trim();
            var page = await profile.History.QueryAsync(new(Search: previous, After: next, PageSize: 50));
            foreach (var entry in page.Entries) Add(entry);
            next = page.Next;
            if (entries.SelectedIndex < 0 && entries.Items.Count > 0) entries.SelectedIndex = 0;
        }
        actions.Children.Add(ActionButton("FindClips", () => SearchAsync(false)));
        actions.Children.Add(ActionButton("LoadMore", () => SearchAsync(true)));
        actions.Children.Add(ActionButton("AssignedShortcuts", async () =>
        {
            next = null;
            entries.Items.Clear();
            foreach (long id in (await profile.History.GetItemShortcutsAsync()).Select(binding => binding.ItemId).Distinct())
                if (await profile.History.GetAsync(id) is { } entry) Add(entry);
            if (entries.Items.Count != 0) entries.SelectedIndex = 0;
        }));
        actions.Children.Add(ActionButton("EditItemShortcuts", async () =>
        {
            if (entries.SelectedItem is not ShortcutRow row || await profile.History.GetAsync(row.Entry.Id) is not { } entry)
                throw new SettingsApplyException("SelectClip");
            var paste = Recorder("ItemPasteShortcut", entry.ItemHotkey);
            var group = Recorder("GroupShortcut", entry.MoveToGroupHotkey);
            var global = new CheckBox { Content = presentation.Text("GlobalItemShortcut"), IsChecked = entry.ItemHotkeyGlobal };
            var globalGroup = new CheckBox { Content = presentation.Text("GlobalGroupShortcut"), IsChecked = entry.MoveToGroupHotkeyGlobal };
            var tags = entry.Tags.Where(tag => !TagPolicy.IsSensitive([tag])).ToArray();
            var destination = new ComboBox { Header = presentation.Text("GroupDestination"), ItemsSource = tags, SelectedIndex = tags.Length == 0 ? -1 : 0 };
            var content = new StackPanel { Spacing = 4 };
            foreach (var control in new Control[] { paste, global, group, destination, globalGroup }) content.Children.Add(control);
            if (await AskAsync("EditItemShortcuts", content, "Save") != ContentDialogResult.Primary) return;
            var assigned = await profile.History.GetItemShortcutsAsync();
            HashSet<(uint, uint)> chords = [];
            foreach (var (chord, system) in new[] { (paste.Value.Trim(), global.IsChecked == true), (group.Value.Trim(), globalGroup.IsChecked == true) })
            {
                if (chord.Length == 0) continue;
                if (!HotkeyChord.TryParse(chord, out uint mods, out uint key)) throw new SettingsApplyException("InvalidValue");
                bool Same(string other) => HotkeyChord.TryParse(other, out uint m, out uint k) && m == mods && k == key;
                if (!chords.Add((mods, key)) || assigned.Any(binding => binding.ItemId != entry.Id && Same(binding.Chord)) ||
                    system && (SettingsViewModel.Hotkeys.Any(option => Same(model.Field(option).Value)) || model.Field(SettingsViewModel.WinV).Checked && Same("Win+V")))
                    throw new SettingsApplyException("HotkeyConflict");
            }
            if (!string.IsNullOrWhiteSpace(group.Value) && destination.SelectedItem == null) throw new SettingsApplyException("GroupTagRequired");
            await profile.History.SetItemShortcutsAsync(entry.Id, paste.Value, global.IsChecked == true, group.Value, globalGroup.IsChecked == true);
            if (!string.IsNullOrWhiteSpace(group.Value) && destination.SelectedItem is string chosen && chosen != tags.FirstOrDefault())
                await profile.History.SetTagsAsync(entry.Id, [chosen, .. entry.Tags.Where(tag => tag != chosen)]);
            await changed();
            await SearchAsync(false);
        }));
    }
}
