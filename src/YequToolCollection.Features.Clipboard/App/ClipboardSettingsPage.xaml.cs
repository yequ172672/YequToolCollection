using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Microsoft.Win32;
using Button = System.Windows.Controls.Button;
using CheckBox = System.Windows.Controls.CheckBox;
using ComboBox = System.Windows.Controls.ComboBox;
using TextBox = System.Windows.Controls.TextBox;
using ListBox = System.Windows.Controls.ListBox;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed record SettingsActions(TierStorage Profile, Func<HistoryClearFilter, Task<int>> Clear,
    Func<string, string?, Task> ChangeDirectory,
    Func<Task<WebDavSyncReport>> SyncNow,
    Func<string> MqttStatus, Func<(string Key, object[] Args)> WebDavStatus,
    Func<Task> GoogleSignIn, Func<Task> GoogleSignOut, Func<Task> GoogleSyncNow,
    Func<string?> GoogleEmail, Func<(string Key, object[] Args)> GoogleDriveStatus,
    Func<LanTransferServer?> LanServer, Action<UiSoundKind, double> PreviewSound,
    CancellationToken Lifetime, Func<string, Task> Copy, Action HistoryChanged);

public partial class ClipboardSettingsPage : UserControl
{
    private readonly SettingsViewModel model;
    private readonly string profile;
    private readonly Func<Task> clearHistory;
    private readonly Func<Task> applied;
    private readonly Presentation presentation;
    private readonly Action<bool>? setHotkeyRecording;
    private readonly SettingsActions? actions;
    private System.Windows.Threading.DispatcherTimer? syncRefresh;
    private Task? operation;
    public bool IsOperating => operation is { IsCompleted: false };

    internal ClipboardSettingsPage(SettingsViewModel model, string profile, Func<Task> clearHistory, Func<Task> applied,
        Presentation presentation, Action<bool>? setHotkeyRecording = null, SettingsActions? actions = null)
    {
        this.model = model;
        this.profile = profile;
        this.clearHistory = clearHistory;
        this.applied = applied;
        this.presentation = presentation;
        this.setHotkeyRecording = setHotkeyRecording;
        this.actions = actions;
        InitializeComponent();
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(RecorderFocusChanged), true);
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(RecorderFocusChanged), true);
        Loaded += PageLoaded;
        Unloaded += PageUnloaded;
        IsVisibleChanged += (_, _) => UpdateVisibleState();

        foreach (var (name, fields) in model.Groups)
        {
            var page = new TabItem { HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center, Padding = new Thickness(8, 6, 8, 6), Tag = name };
            page.SetResourceReference(HeaderedContentControl.HeaderProperty, name);
            page.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Ink");
            var form = new StackPanel { Margin = new Thickness(16, 13, 16, 13) };
            page.Content = new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            if (name == "Hotkeys")
            {
                form.Children.Add(LabelText("HotkeyHint", new Thickness(0, 0, 0, 5), "Muted"));
                form.Children.Add(LabelText("QuickPasteHint", new Thickness(0, 0, 0, 13), "Muted"));
            }
            if (name == "DefaultApps")
                form.Children.Add(LabelText("DefaultAppsHint", new Thickness(0, 0, 0, 12), "Muted"));
            foreach (var field in fields)
            {
                if (field.Definition.Kind == SettingKind.Section)
                    AddSection(form, field.Definition.Label);
                else if (field.Definition.Kind != SettingKind.Hidden && !SettingsViewModel.HostOwned(field.Definition.Key))
                    form.Children.Add(FieldRow(field));
                if (name == "SyncTransfer" && actions is not null)
                {
                    if (field.Definition.Label == "MqttSync")
                        AddLiveStatus(form, () => (actions.MqttStatus(), []));
                    else if (field.Definition.Label == "WebDav")
                        AddLiveStatus(form, actions.WebDavStatus);
                    else if (field.Definition.Key == SettingsViewModel.E2eKey)
                        AddSyncActions(form);
                    else if (field.Definition.Key == GoogleOAuthClient.ClientSecretKey)
                        AddGoogleDriveActions(form);
                }
            }
            switch (name)
            {
                case "General": AddGeneralActions(form); break;
                case "Clipboard": AddRuleActions(form); break;
                case "Data": AddDataActions(form); break;
                case "Hotkeys" when actions is not null: AddItemShortcuts(form); break;
                case "SyncTransfer" when actions is not null: AddLanActions(form); break;
            }
            Pages.Items.Add(page);
        }
        Pages.SelectedIndex = 0;
        ConfigureSoundPreview();
    }

    private FrameworkElement FieldRow(SettingField field)
    {
        var def = field.Definition;
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 9), MinHeight = 31 };
        var label = LabelText(def.Label, new Thickness(0, 0, 12, 0), "Ink");
        label.Width = 168;
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextWrapping = TextWrapping.Wrap;
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);

        FrameworkElement editor;
        switch (def.Kind)
        {
            case SettingKind.Toggle:
                var toggle = new System.Windows.Controls.CheckBox();
                toggle.SetBinding(ToggleButton.IsCheckedProperty, Bind(field, nameof(SettingField.Checked)));
                editor = toggle;
                break;
            case SettingKind.Choice:
                var combo = new System.Windows.Controls.ComboBox
                {
                    SelectedValuePath = "Tag", MinWidth = 128, MaxWidth = 270, MinHeight = 30,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Left
                };
                combo.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "Surface");
                combo.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "Ink");
                foreach (var choice in def.Choices!)
                {
                    var item = new ComboBoxItem { Tag = choice.Value };
                    if (choice.Label is "简体中文" or "English" or "繁體中文" or "Ctrl" or "Alt" or "Shift" or "Win" or "Ctrl+V" or "Shift+Insert" or "Ctrl+Shift+V"
                        or "MQTT" or "MQTTS" or "WS" or "WSS")
                        item.Content = choice.Label;
                    else
                        item.SetResourceReference(ContentControl.ContentProperty, choice.Label);
                    combo.Items.Add(item);
                }
                combo.SetBinding(Selector.SelectedValueProperty, Bind(field, nameof(SettingField.Value)));
                editor = combo;
                break;
            case SettingKind.Chord:
                editor = HotkeyRow(field);
                break;
            case SettingKind.Secret:
                var secret = new PasswordBox { MinHeight = 30, Password = field.Value };
                secret.PasswordChanged += (_, _) => field.Value = secret.Password;
                field.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(SettingField.Value) && secret.Password != field.Value)
                        secret.Password = field.Value;
                };
                editor = secret;
                break;
            case SettingKind.Interface:
                var interfaces = new ComboBox { MinHeight = 30, SelectedValuePath = "Tag" };
                var automatic = new ComboBoxItem { Tag = "" };
                automatic.SetResourceReference(ContentControl.ContentProperty, "Automatic");
                interfaces.Items.Add(automatic);
                var addresses = LanTransferServer.Interfaces().Select(address => address.ToString()).ToList();
                if (field.Value.Length > 0 && !addresses.Contains(field.Value))
                    addresses.Add(field.Value);
                foreach (string address in addresses)
                    interfaces.Items.Add(new ComboBoxItem { Content = address, Tag = address });
                interfaces.SetBinding(Selector.SelectedValueProperty, Bind(field, nameof(SettingField.Value)));
                editor = interfaces;
                break;
            default:
                var box = new TextBox { MinHeight = 30 };
                if (def.Kind == SettingKind.Multiline)
                {
                    box.AcceptsReturn = true;
                    box.TextWrapping = TextWrapping.Wrap;
                    box.MinHeight = 75;
                    box.MaxHeight = 160;
                    box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
                    box.SetResourceReference(ToolTipProperty, def.Label == "GlobalCleanup" ? "CleanupSyntax" : "SensitiveSyntax");
                }
                if (def.Kind == SettingKind.Number)
                {
                    box.Width = 125;
                    box.HorizontalAlignment = System.Windows.HorizontalAlignment.Left;
                    box.MaxLength = 10;
                }
                box.SetBinding(TextBox.TextProperty, Bind(field, nameof(SettingField.Value)));
                if (def.Kind is SettingKind.Executable or SettingKind.Folder)
                {
                    var picker = new DockPanel();
                    var browse = ActionButton("Browse", () =>
                    {
                        var chosen = def.Kind == SettingKind.Executable ? PickFile("ExecutableFilter", "*.exe") : PickFolder();
                        if (chosen is not null)
                            field.Value = chosen;
                        return Task.CompletedTask;
                    });
                    DockPanel.SetDock(browse, Dock.Right);
                    picker.Children.Add(browse);
                    picker.Children.Add(box);
                    editor = picker;
                }
                else
                    editor = box;
                break;
        }
        editor.SetResourceReference(AutomationProperties.NameProperty, def.Label);
        switch (def.Key)
        {
            case SettingsViewModel.Open:
                var openEditor = editor;
                var takeoverChord = new TextBlock { Text = "Win+V", VerticalAlignment = VerticalAlignment.Center };
                takeoverChord.SetResourceReference(AutomationProperties.NameProperty, "WinVTakeover");
                var chordHost = new Grid();
                chordHost.Children.Add(openEditor);
                chordHost.Children.Add(takeoverChord);
                Observe(SettingsViewModel.WinV, enabled =>
                {
                    openEditor.Visibility = enabled ? Visibility.Collapsed : Visibility.Visible;
                    takeoverChord.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
                });
                editor = chordHost;
                break;
            case SettingsViewModel.Sequential:
                Observe(SettingsViewModel.SequentialMode, enabled => editor.IsEnabled = enabled);
                break;
            case SettingsViewModel.PasteSound:
            case SettingsViewModel.SoundVolume:
                Observe(SettingsViewModel.CopySound, enabled => editor.IsEnabled = enabled);
                break;
            case SettingsViewModel.MqttSsl:
                editor.IsEnabled = false;
                break;
        }
        row.Children.Add(editor);
        return row;
    }

    private void Observe(string key, Action<bool> update)
    {
        var field = model.Field(key);
        field.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingField.Checked))
                update(field.Checked);
        };
        update(field.Checked);
    }

    private void ConfigureSoundPreview()
    {
        if (actions is null)
            return;
        var copy = model.Field(SettingsViewModel.CopySound);
        var volume = model.Field(SettingsViewModel.SoundVolume);
        var preview = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        void Play(UiSoundKind sound)
        {
            if (IsVisible && !IsOperating && copy.Checked &&
                int.TryParse(volume.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int percent))
                actions.PreviewSound(sound, Math.Clamp(percent, 0, 100) / 100d);
        }
        bool initialized = false;
        Observe(SettingsViewModel.CopySound, enabled =>
        {
            if (initialized && enabled)
                Play(UiSoundKind.Copy);
        });
        Observe(SettingsViewModel.PasteSound, enabled =>
        {
            if (initialized && enabled)
                Play(UiSoundKind.Paste);
        });
        initialized = true;
        volume.PropertyChanged += (_, args) =>
        {
            if (!IsOperating && args.PropertyName == nameof(SettingField.Value))
            {
                preview.Stop();
                preview.Start();
            }
        };
        preview.Tick += (_, _) =>
        {
            preview.Stop();
            Play(UiSoundKind.Copy);
        };
        Unloaded += (_, _) => preview.Stop();
    }

    private static StackPanel HotkeyRow(SettingField field)
    {
        var recorder = new HotkeyRecorder(field);
        recorder.SetResourceReference(AutomationProperties.NameProperty, field.Definition.Label);
        var clear = new Button { Content = "×", Width = 32, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(0) };
        clear.SetResourceReference(AutomationProperties.NameProperty, "ClearHotkey");
        clear.SetResourceReference(ToolTipProperty, "ClearHotkey");
        clear.Click += (_, _) => field.Value = "";
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(recorder);
        panel.Children.Add(clear);
        return panel;
    }

    private void RecorderFocusChanged(object sender, KeyboardFocusChangedEventArgs e) =>
        SetHotkeyRecording(IsVisible && e.NewFocus is HotkeyRecorder recorder && IsAncestorOf(recorder));

    private void SetHotkeyRecording(bool recording)
    {
        try { setHotkeyRecording?.Invoke(recording); }
        catch (Exception error)
        {
            Trace.TraceError("Changing hotkey capture state failed: {0}", error.GetType().Name);
            ErrorText.SetResourceReference(TextBlock.TextProperty, "HotkeyConflict");
        }
    }

    private const string PerAppRules = "app.app_cleanup_policies";

    private void AddRuleActions(StackPanel form)
    {
        form.Children.Add(LabelText("CleanupSyntax", new Thickness(0, 2, 0, 8), "Muted"));
        AddSection(form, "PerAppRules");
        var field = model.Field(PerAppRules);
        var list = new ListBox { MinHeight = 60, MaxHeight = 180 };
        list.SetResourceReference(AutomationProperties.NameProperty, "PerAppRules");
        form.Children.Add(list);
        var buttons = AddButtons(form);
        buttons.Children.Add(ActionButton("AddRule", () => EditRuleAsync(edit: false)));
        buttons.Children.Add(ActionButton("EditRule", () => EditRuleAsync(edit: true)));
        buttons.Children.Add(ActionButton("RemoveRule", () =>
        {
            if (list.SelectedIndex >= 0 && ReadRules() is { } rules)
            {
                rules.RemoveAt(list.SelectedIndex);
                field.Value = JsonSerializer.Serialize(rules);
            }
            return Task.CompletedTask;
        }));
        field.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingField.Value))
                Refresh();
        };
        RefreshLanguage += Refresh;
        Refresh();

        List<PerAppPolicy>? ReadRules()
        {
            try
            {
                var rules = JsonSerializer.Deserialize<List<PerAppPolicy>>(field.Value);
                return rules is not null && rules.All(rule => rule is not null && rule.ContentTypes is not null) ? rules : null;
            }
            catch (JsonException) { return null; }
        }

        void Refresh()
        {
            list.ItemsSource = ReadRules()?.Select(rule =>
                $"{Presentation.Text(rule.Action == "ignore" ? "Ignore" : "Replace")} · {rule.AppName} {rule.AppPath}".TrimEnd()).ToArray();
        }

        Task EditRuleAsync(bool edit)
        {
            var rules = ReadRules() ?? throw new SettingsApplyException("InvalidRules");
            int index = list.SelectedIndex;
            if (edit && index < 0)
                return Task.CompletedTask;
            var rule = edit ? rules[index] : new PerAppPolicy { Id = Guid.NewGuid().ToString("N") };
            var editor = new StackPanel();
            var enabled = new CheckBox { IsChecked = rule.Enabled };
            var name = Input("AppName", rule.AppName);
            var path = Input("AppPath", rule.AppPath);
            var action = Options("RuleAction", [("clean", "Replace"), ("ignore", "Ignore")],
                rule.Action == "ignore" ? "ignore" : "clean");
            var cleanup = Input("GlobalCleanup", rule.CleanupRules, multiline: true);
            AddInput(editor, "Enabled", enabled);
            AddInput(editor, "AppName", name);
            AddInput(editor, "AppPath", path);
            AddInput(editor, "RuleAction", action);
            var typeList = new WrapPanel();
            var types = SettingsViewModel.ContentTypes.Select(type =>
            {
                var option = new CheckBox { IsChecked = rule.ContentTypes.Contains(type.Type), Margin = new Thickness(0, 3, 8, 3) };
                option.SetResourceReference(ContentControl.ContentProperty, type.Label);
                typeList.Children.Add(option);
                return (type.Type, Option: option);
            }).ToArray();
            AddInput(editor, "ContentType", typeList);
            AddInput(editor, "GlobalCleanup", cleanup);
            editor.Children.Add(LabelText("CleanupSyntax", new Thickness(0, 2, 0, 4), "Muted"));
            if (!EditDialog(edit ? "EditRule" : "AddRule", editor, "Save", () =>
                string.IsNullOrWhiteSpace(name.Text) && string.IsNullOrWhiteSpace(path.Text) ? "AppRuleTargetRequired" :
                (string)action.SelectedValue == "clean" && !types.Any(type => type.Option.IsChecked == true) ? "SelectContentType" : null))
                return Task.CompletedTask;

            var next = rule with
            {
                AppName = name.Text.Trim(), AppPath = path.Text.Trim(), Enabled = enabled.IsChecked == true,
                Action = (string)action.SelectedValue, CleanupRules = cleanup.Text,
                ContentTypes = types.Where(type => type.Option.IsChecked == true).Select(type => type.Type).ToArray()
            };
            if (edit)
                rules[index] = next;
            else
                rules.Add(next);
            field.Value = JsonSerializer.Serialize(rules);
            return Task.CompletedTask;
        }
    }

    private void AddItemShortcuts(StackPanel form)
    {
        var context = actions!;
        AddSection(form, "ItemShortcuts");
        form.Children.Add(LabelText("ItemShortcutsHint", new Thickness(0, 0, 0, 8), "Muted"));
        var search = Input("Search");
        AddInput(form, "Search", search);
        var entries = new ListBox { MinHeight = 65, MaxHeight = 180, DisplayMemberPath = nameof(ShortcutRow.Label) };
        entries.SetResourceReference(AutomationProperties.NameProperty, "ItemShortcuts");
        form.Children.Add(entries);
        HistoryCursor? next = null;
        string searched = "";
        var buttons = AddButtons(form);
        buttons.Children.Add(ActionButton("FindClips", async () =>
        {
            entries.Items.Clear();
            await FindAsync(null);
        }));
        buttons.Children.Add(ActionButton("LoadMore", async () =>
        {
            if (!string.Equals(searched, search.Text.Trim(), StringComparison.Ordinal))
            {
                entries.Items.Clear();
                await FindAsync(null);
            }
            else if (next is not null)
                await FindAsync(next);
        }));
        buttons.Children.Add(ActionButton("AssignedShortcuts", async () =>
        {
            var assigned = await context.Profile.History.GetItemShortcutsAsync();
            entries.Items.Clear();
            next = null;
            foreach (var id in assigned.Select(binding => binding.ItemId).Distinct())
            {
                if (await context.Profile.History.GetAsync(id) is { } clip)
                    AddEntry(clip);
            }
            entries.SelectedIndex = 0;
        }));
        buttons.Children.Add(ActionButton("EditItemShortcuts", async () =>
        {
            if (entries.SelectedItem is not ShortcutRow selected ||
                await context.Profile.History.GetAsync(selected.Id) is not { IsUnavailable: false } item)
                throw new SettingsApplyException("SelectClip");
            var editor = new StackPanel();
            var paste = Input("ItemPasteShortcut", item.ItemHotkey);
            var group = Input("GroupShortcut", item.MoveToGroupHotkey);
            var globalPaste = new CheckBox { IsChecked = item.ItemHotkeyGlobal };
            var globalGroup = new CheckBox { IsChecked = item.MoveToGroupHotkeyGlobal };
            var tags = item.Tags.Where(tag => !TagPolicy.IsSensitive([tag])).ToArray();
            var destination = new ComboBox { ItemsSource = tags, SelectedIndex = 0, MinHeight = 30 };
            AddInput(editor, "ItemPasteShortcut", paste);
            AddInput(editor, "GlobalItemShortcut", globalPaste);
            AddInput(editor, "GroupShortcut", group);
            AddInput(editor, "GroupDestination", destination);
            AddInput(editor, "GlobalGroupShortcut", globalGroup);
            editor.Children.Add(LabelText("ItemChordHint", new Thickness(0, 2, 0, 8), "Muted"));
            if (!EditDialog("EditItemShortcuts", editor, "Save", () =>
                !string.IsNullOrWhiteSpace(group.Text) && destination.SelectedItem is null ? "GroupTagRequired" : null))
                return;
            string pasteChord = NormalizeChord(paste.Text), groupChord = NormalizeChord(group.Text);
            if (groupChord.Length > 0 && pasteChord.Equals(groupChord, StringComparison.OrdinalIgnoreCase))
                throw new SettingsApplyException("HotkeyConflict");

            var assigned = await context.Profile.History.GetItemShortcutsAsync();
            if (Conflicts(pasteChord, globalPaste.IsChecked == true) || Conflicts(groupChord, globalGroup.IsChecked == true))
                throw new SettingsApplyException("HotkeyConflict");
            try
            {
                await context.Profile.History.SetItemShortcutsAsync(item.Id, pasteChord, globalPaste.IsChecked == true,
                    groupChord, globalGroup.IsChecked == true);
            }
            catch (ArgumentException) { throw new SettingsApplyException("InvalidValue"); }
            if (groupChord.Length > 0 && destination.SelectedItem is string chosen && chosen != tags.FirstOrDefault())
                await context.Profile.History.SetTagsAsync(item.Id, new[] { chosen }.Concat(item.Tags.Where(tag => tag != chosen)).ToArray());
            context.HistoryChanged();
            Status("ShortcutsSaved");

            bool Conflicts(string chord, bool global) => chord.Length > 0 &&
                (assigned.Any(binding => binding.ItemId != item.Id && chord.Equals(NormalizeChord(binding.Chord), StringComparison.OrdinalIgnoreCase)) ||
                global && (SettingsViewModel.Hotkeys.Any(key => chord.Equals(NormalizeChord(model.Field(key).Value), StringComparison.OrdinalIgnoreCase)) ||
                    model.Field(SettingsViewModel.WinV).Checked && chord.Equals("Win+V", StringComparison.OrdinalIgnoreCase)));
        }));

        async Task FindAsync(HistoryCursor? cursor)
        {
            searched = search.Text.Trim();
            var page = await context.Profile.History.QueryAsync(new(Search: searched, After: cursor, PageSize: 50));
            foreach (var item in page.Entries)
                AddEntry(item);
            next = page.Next;
            if (entries.SelectedIndex < 0)
                entries.SelectedIndex = 0;
        }

        void AddEntry(ClipboardEntry item) => entries.Items.Add(new ShortcutRow(item.Id,
            $"#{item.Id} · {(TagPolicy.IsSensitive(item.Tags) ? Presentation.Text("Sensitive") : item.Preview)}"));
    }

    private static string NormalizeChord(string chord) =>
        SettingsViewModel.TryNormalizeChord(chord, out string normalized) ? normalized : chord.Trim();

    private sealed record ShortcutRow(long Id, string Label);

    private void AddDataActions(StackPanel form)
    {
        AddSection(form, "Profile");
        form.Children.Add(new TextBox
        {
            Text = Path.GetDirectoryName(profile), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10)
        });
        var buttons = AddButtons(form);
        buttons.Children.Add(ActionButton("OpenFolder", () =>
        {
            HistoryWindow.OpenShell(Path.GetDirectoryName(profile)!);
            return Task.CompletedTask;
        }));
        if (actions is not { } data)
        {
            buttons.Children.Add(ActionButton("ClearHistory", async () =>
            {
                if (Confirm("ClearHistory", "ClearConfirm"))
                    await clearHistory();
            }));
            return;
        }

        buttons.Children.Add(ActionButton("BackupProfile", async () =>
        {
            if (PickFolder() is not { } target)
                return;
            await data.Profile.BackupAsync(target);
            Status("BackupComplete");
        }));
        buttons.Children.Add(ActionButton("MoveProfile", async () =>
        {
            if (PickFolder() is { } target && Confirm("MoveProfile", "MoveProfileHint", target))
                await data.ChangeDirectory(target, null);
        }));
        buttons.Children.Add(ActionButton("RestoreProfile", async () =>
        {
            if (PickFolder("SelectBackup") is { } source && PickFolder("SelectRestoreTarget") is { } target &&
                Confirm("RestoreProfile", "RestoreProfileHint", target))
                await data.ChangeDirectory(target, source);
        }));

        AddSection(form, "DataImportExport");
        var transfers = AddButtons(form);
        transfers.Children.Add(ActionButton("ImportDitto", async () =>
        {
            var candidates = await Task.Run(() => DittoImporter.DiscoverPaths(), data.Lifetime);
            if (PickFile("DittoFilter", "*.db;*.db3;*.dto", candidates.FirstOrDefault()) is not { } file)
                return;
            var report = await new DittoImporter(data.Profile).ImportAsync(file);
            data.HistoryChanged();
            Status("DittoComplete", report.Imported, report.Duplicates, report.Unsupported);
        }));
        transfers.Children.Add(ActionButton("ImportTiezx", () => TransferAsync(import: true)));
        transfers.Children.Add(ActionButton("ExportTiezx", () => TransferAsync(import: false)));

        AddSection(form, "ClearHistory");
        var type = Options("ContentType", [("", "All"), .. SettingsViewModel.ContentTypes.Select(t => (t.Type.ToStorage(), t.Label))]);
        var tag = Input("FilterTag");
        var age = Input("FilterAge");
        AddInput(form, "ContentType", type);
        AddInput(form, "FilterTag", tag);
        AddInput(form, "FilterAge", age);
        form.Children.Add(LabelText("ClearFilterHint", new Thickness(0, 0, 0, 8), "Muted"));
        AddButtons(form).Children.Add(ActionButton("ClearHistory", async () =>
        {
            long? cutoff = null;
            if (!string.IsNullOrWhiteSpace(age.Text))
            {
                if (!int.TryParse(age.Text, out int days) || days is < 1 or > 36500)
                    throw new SettingsApplyException("InvalidValue");
                cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
            }
            var filter = new HistoryClearFilter(ClipboardContentTypes.FromStorage((string)type.SelectedValue),
                string.IsNullOrWhiteSpace(tag.Text) ? null : tag.Text.Trim(), cutoff);
            if (Confirm("ClearHistory", filter == new HistoryClearFilter() ? "ClearConfirm" : "ClearFilteredConfirm"))
                Status("ClearComplete", await data.Clear(filter));
        }));
    }

    private async Task TransferAsync(bool import)
    {
        string title = import ? "ImportTiezx" : "ExportTiezx";
        string? path = import ? PickFile("TiezxFilter", "*.tiezx") : PickSaveFile("TiezxFilter", "*.tiezx");
        if (path is null)
            return;
        var form = new StackPanel();
        var password = PasswordInput("Password");
        AddInput(form, "Password", password);
        PasswordBox? repeat = null;
        CheckBox? acknowledge = null;
        if (!import)
        {
            repeat = PasswordInput("RepeatPassword");
            AddInput(form, "RepeatPassword", repeat);
        }
        else
        {
            form.Children.Add(LabelText("ImportPlaintextHint", new Thickness(0, 4, 0, 5), "Muted"));
            acknowledge = new CheckBox { Margin = new Thickness(0, 3, 0, 8) };
            acknowledge.SetResourceReference(ContentControl.ContentProperty, "AcknowledgePlaintext");
            form.Children.Add(acknowledge);
        }
        if (!EditDialog(title, form, import ? "ImportTiezx" : "ExportTiezx",
            () => password.Password.Length == 0 ? "PasswordRequired" :
                repeat is not null && password.Password != repeat.Password ? "PasswordMismatch" :
                acknowledge is { IsChecked: not true } ? "PlaintextConfirmationRequired" : null))
            return;

        var transfer = new TiezxTransfer(actions!.Profile);
        TransferReport report;
        try
        {
            report = import ? await transfer.ImportAsync(path, password.Password, acknowledgePlaintext: acknowledge?.IsChecked == true) :
                await transfer.ExportAsync(path, password.Password);
        }
        finally
        {
            password.Clear();
            repeat?.Clear();
        }
        if (import)
            actions.HistoryChanged();
        Status("TransferComplete", report.Transferred, report.Excluded);
    }

    private void AddGeneralActions(StackPanel form)
    {
        var buttons = AddButtons(form);
        buttons.Children.Add(ActionButton("ResetDefaults", async () =>
        {
            if (!Confirm("ResetDefaults", "ResetConfirm"))
                return;
            model.ResetDefaults();
            if (await ApplySettingsAsync())
                Status("DefaultsRestored");
        }));
    }

    private event Action? RefreshSync;

    private void AddLiveStatus(StackPanel form, Func<(string Key, object[] Args)> read)
    {
        var text = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 8) };
        text.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        form.Children.Add(text);
        void Refresh()
        {
            var (key, args) = read();
            text.Text = Format(key, args);
        }
        RefreshSync += Refresh;
        Refresh();
    }

    private void AddSyncActions(StackPanel form)
    {
        var key = model.Field(SettingsViewModel.E2eKey);
        var fingerprint = new TextBlock { VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        AddInput(form, "E2eFingerprint", fingerprint);
        void UpdateFingerprint()
        {
            using var parsed = TierE2eKeys.Parse(key.Value.Trim());
            if (parsed is null)
                fingerprint.SetResourceReference(TextBlock.TextProperty, "E2eUnavailable");
            else
                fingerprint.Text = parsed.Fingerprint;
        }
        key.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingField.Value))
                UpdateFingerprint();
        };
        UpdateFingerprint();

        var buttons = AddButtons(form);
        buttons.Children.Add(ActionButton("GenerateE2e", () =>
        {
            if (key.Value.Length == 0 || Confirm("GenerateE2e", "ReplaceE2e"))
                key.Value = TierE2eKeys.GenerateKey();
            return Task.CompletedTask;
        }));
        buttons.Children.Add(ActionButton("DisableE2e", () =>
        {
            if (key.Value.Length != 0 && Confirm("DisableE2e", "DisableE2eConfirm"))
                key.Value = "";
            return Task.CompletedTask;
        }));
        buttons.Children.Add(ActionButton("CopyE2e", async () =>
        {
            if (key.Value.Length == 0)
                throw new SettingsApplyException("Unavailable");
            await actions!.Copy(key.Value);
            Status("Copied");
        }));
        buttons.Children.Add(ActionButton("SyncNow", async () =>
        {
            if (!await ApplySettingsAsync())
                return;
            var report = await actions!.SyncNow();
            if (report.Enabled)
                Status("SyncComplete", report.Uploaded, report.Applied, report.Unreadable);
            else
                Status("SyncDisabled");
        }));
    }

    private void AddGoogleDriveActions(StackPanel form)
    {
        var context = actions!;
        form.Children.Add(LabelText("GoogleDriveHint", new Thickness(0, 0, 0, 7), "Muted"));
        AddLiveStatus(form, () => context.GoogleEmail() is { } email
            ? ("GoogleSignedInEmail", [email]) : ("GoogleSignedOut", []));
        AddLiveStatus(form, context.GoogleDriveStatus);
        var buttons = AddButtons(form);
        buttons.Children.Add(ActionButton("GoogleSignIn", async () =>
        {
            if (await ApplySettingsAsync())
                await context.GoogleSignIn();
        }));
        buttons.Children.Add(ActionButton("GoogleSignOut", context.GoogleSignOut));
        buttons.Children.Add(ActionButton("SyncNow", async () =>
        {
            if (await ApplySettingsAsync())
                await context.GoogleSyncNow();
        }));
    }

    private void AddLanActions(StackPanel form)
    {
        var context = actions!;
        var pairing = Input("QrPayload");
        pairing.IsReadOnly = true;
        AddInput(form, "QrPayload", pairing);
        var qr = new System.Windows.Controls.Image
        {
            Width = 228, Height = 228, Stretch = Stretch.Uniform,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Left, Visibility = Visibility.Collapsed
        };
        RenderOptions.SetBitmapScalingMode(qr, BitmapScalingMode.NearestNeighbor);
        qr.SetResourceReference(AutomationProperties.NameProperty, "QrPayload");
        form.Children.Add(qr);

        var peers = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var messages = new ListBox { MaxHeight = 160, MinHeight = 60, DisplayMemberPath = nameof(LanChatRow.Label) };
        messages.SetResourceReference(AutomationProperties.NameProperty, "LanChat");
        form.Children.Add(peers);
        form.Children.Add(messages);
        var message = Input("LanMessage");
        AddInput(form, "LanMessage", message);

        var hostButtons = AddButtons(form);
        hostButtons.Children.Add(ActionButton("CopyPairing", async () =>
        {
            await context.Copy(RequireLan().Pairing.QrPayload.AbsoluteUri);
            Status("Copied");
        }));
        hostButtons.Children.Add(ActionButton("OpenWebChat", () =>
        {
            HistoryWindow.OpenShell(RequireLan().Pairing.QrPayload.AbsoluteUri);
            return Task.CompletedTask;
        }));

        LanTransferServer? previousServer = null;
        LanTransferClient? client = null;
        CancellationTokenSource? clientWork = null;
        var remoteMessages = new SortedDictionary<long, LanMessage>();
        IReadOnlyList<LanPeer> remotePeers = [];
        var deviceId = Guid.NewGuid().ToString("N");
        string deviceName = "";
        string clientStatus = "LanDisabled";
        long lastMessage = -1;
        bool polling = false;

        var buttons = AddButtons(form);
        var disconnect = ActionButton("LeaveLan");
        disconnect.IsEnabled = false;
        var join = ActionButton("JoinLan");
        buttons.Children.Add(join);
        buttons.Children.Add(disconnect);
        var download = ActionButton("DownloadLanFile", async () =>
        {
            if (client is not { } remote || messages.SelectedItem is not LanChatRow { Item: { MsgType: "file" } file })
                return;
            var picker = new Microsoft.Win32.SaveFileDialog { FileName = Path.GetFileName(file.FilePath) ?? "download" };
            if (ShowPicker(picker) != true)
                return;
            if (File.Exists(picker.FileName))
                throw new SettingsApplyException("ChooseNewFile");
            await remote.DownloadAsync(file.Content, picker.FileName, clientWork!.Token);
        });
        buttons.Children.Add(ActionButton("SendMessage", async () =>
        {
            if (string.IsNullOrWhiteSpace(message.Text))
                return;
            if (client is { } remote)
                await remote.SendTextAsync(message.Text, deviceId, deviceName, clientWork!.Token);
            else
                RequireLan().SendText(message.Text);
            message.Clear();
            Refresh();
        }));
        buttons.Children.Add(ActionButton("SendFiles", async () =>
        {
            if (client is null)
                RequireLan();
            var picker = new Microsoft.Win32.OpenFileDialog { Multiselect = true, CheckFileExists = true };
            if (ShowPicker(picker) != true)
                return;
            if (client is { } remote)
                await remote.UploadAsync(picker.FileNames, deviceId, deviceName, Presentation.Text("SharedFiles"), clientWork!.Token);
            else
                RequireLan().ShareFiles(picker.FileNames, Presentation.Text("SharedFiles"));
            Refresh();
        }));
        download.IsEnabled = false;
        messages.SelectionChanged += (_, _) => UpdateDownload();
        buttons.Children.Add(download);
        join.Click += async (_, _) => await ExecuteAsync(JoinAsync);
        disconnect.Click += (_, _) =>
        {
            Disconnect();
            Refresh();
        };

        syncRefresh = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        syncRefresh.Tick += async (_, _) =>
        {
            Refresh();
            if (client is not { } remote || clientWork is not { } work || polling || IsOperating)
                return;
            polling = true;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(work.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                var items = await remote.PollAsync(remoteMessages.Keys.LastOrDefault(), timeout.Token);
                if (client == remote)
                {
                    foreach (var item in items)
                        Remember(item);
                    if (clientStatus == "LanConnectionLost")
                        clientStatus = "LanJoined";
                    Refresh();
                }
            }
            catch (Exception error) when (error is IOException or System.Net.Http.HttpRequestException or
                OperationCanceledException or ObjectDisposedException or InvalidDataException)
            {
                if (client == remote)
                    clientStatus = "LanConnectionLost";
            }
            finally { polling = false; }
        };
        Pages.SelectionChanged += (_, args) =>
        {
            if (args.Source != Pages)
                return;
            if (IsVisible && Pages.SelectedItem is TabItem { Tag: "SyncTransfer" })
            {
                Refresh();
                syncRefresh.Start();
            }
            else
                syncRefresh.Stop();
        };
        Unloaded += (_, _) => Disconnect();
        ClosingPage += Disconnect;

        async Task JoinAsync()
        {
            var editor = new StackPanel();
            var url = Input("QrPayload");
            url.MaxLength = 2048;
            var name = Input("LanDeviceName", Environment.MachineName);
            name.MaxLength = 60;
            AddInput(editor, "QrPayload", url);
            AddInput(editor, "LanDeviceName", name);
            LanPairing? link = null;
            if (!EditDialog("JoinLan", editor, "JoinLan", () =>
            {
                try
                {
                    if (!Uri.TryCreate(url.Text.Trim(), UriKind.Absolute, out var uri))
                        return "LanInvalidPairing";
                    link = LanPairing.Parse(uri);
                    return string.IsNullOrWhiteSpace(name.Text) ? "InvalidValue" : null;
                }
                catch (ArgumentException) { return "LanInvalidPairing"; }
            }))
                return;

            var remote = new LanTransferClient(link!);
            IReadOnlyList<LanMessage> initial;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.Lifetime);
                timeout.CancelAfter(TimeSpan.FromSeconds(8));
                initial = await remote.PollAsync(cancellationToken: timeout.Token);
            }
            catch (Exception error)
            {
                remote.Dispose();
                Trace.TraceWarning("LAN client join failed: {0}", error.GetType().Name);
                throw new SettingsApplyException("LanJoinFailed");
            }

            var work = clientWork = CancellationTokenSource.CreateLinkedTokenSource(context.Lifetime);
            client = remote;
            deviceName = name.Text.Trim();
            foreach (var item in initial)
                Remember(item);
            clientStatus = "LanJoined";
            join.IsEnabled = false;
            disconnect.IsEnabled = true;
            lastMessage = -1;
            Refresh();
            _ = WatchAsync(remote, work.Token);
        }

        async Task WatchAsync(LanTransferClient remote, CancellationToken token)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        await remote.WatchAsync(deviceId, deviceName,
                            list => _ = Dispatcher.InvokeAsync(() =>
                            {
                                if (client == remote)
                                    remotePeers = list;
                            }),
                            item => _ = Dispatcher.InvokeAsync(() =>
                            {
                                if (client == remote)
                                    Remember(item);
                            }), token);
                    }
                    catch (Exception error) when (!token.IsCancellationRequested)
                    {
                        Trace.TraceWarning("LAN peer presence disconnected: {0}", error.GetType().Name);
                    }
                    await Task.Delay(TimeSpan.FromSeconds(5), token);
                }
            }
            catch (Exception error) when (token.IsCancellationRequested &&
                error is OperationCanceledException or ObjectDisposedException or System.Net.WebSockets.WebSocketException or IOException) { }
        }

        void Disconnect()
        {
            var remote = client;
            client = null;
            clientWork?.Cancel();
            clientWork?.Dispose();
            clientWork = null;
            remote?.Dispose();
            remoteMessages.Clear();
            remotePeers = [];
            lastMessage = -1;
            join.IsEnabled = true;
            disconnect.IsEnabled = false;
        }

        void Remember(LanMessage item)
        {
            remoteMessages[item.Id] = item;
            while (remoteMessages.Count > 100)
                remoteMessages.Remove(remoteMessages.Keys.First());
        }

        LanTransferServer RequireLan() => context.LanServer() ?? throw new SettingsApplyException("LanDisabled");
        void UpdateDownload() => download.IsEnabled = client is not null &&
            messages.SelectedItem is LanChatRow { Item: { MsgType: "file" } };
        void Refresh()
        {
            RefreshSync?.Invoke();
            var server = context.LanServer();
            string payload = server?.Pairing.QrPayload.AbsoluteUri ?? "";
            if (pairing.Text != payload)
            {
                pairing.Text = payload;
                qr.Source = server is null ? null : LoadQr(server.Pairing.CreateQrCode().Png);
                qr.Visibility = qr.Source is null ? Visibility.Collapsed : Visibility.Visible;
            }
            var connected = client is null ? server?.Peers ?? [] : remotePeers;
            string peerList = Format("LanPeers", connected.Count, string.Join(", ", connected.Select(peer => peer.Name)));
            peers.Text = client is null ? peerList : Presentation.Text(clientStatus) + " · " + peerList;
            IEnumerable<LanMessage> list = client is null ? server?.History ?? [] : remoteMessages.Values;
            long latest = list.LastOrDefault()?.Id ?? 0;
            if (server == previousServer && latest == lastMessage)
                return;
            previousServer = server;
            lastMessage = latest;
            long? selected = (messages.SelectedItem as LanChatRow)?.Item.Id;
            var visible = list.TakeLast(100).Select(item => new LanChatRow(item,
                $"{item.SenderName} · {(item.MsgType == "text" ? item.Content : Path.GetFileName(item.FilePath) ?? Presentation.Text("File"))}"))
                .ToArray();
            messages.ItemsSource = visible;
            messages.SelectedItem = visible.FirstOrDefault(row => row.Item.Id == selected);
            if (messages.SelectedItem is null && visible.Length > 0)
                messages.ScrollIntoView(visible[^1]);
            UpdateDownload();
        }
    }

    private static BitmapImage LoadQr(byte[] png)
    {
        using var stream = new MemoryStream(png);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = stream;
        image.EndInit();
        image.Freeze();
        return image;
    }

    private sealed record LanChatRow(LanMessage Item, string Label);

    private async Task<bool> ApplySettingsAsync(CancellationToken token = default)
    {
        bool saved = await model.ApplyAsync(token);
        if (saved)
            await applied();
        LocalizeError();
        return saved;
    }

    private static WrapPanel AddButtons(StackPanel form)
    {
        var buttons = new WrapPanel { Margin = new Thickness(0, 4, 0, 7) };
        form.Children.Add(buttons);
        return buttons;
    }

    private static void AddSection(StackPanel form, string title)
    {
        var heading = LabelText(title, new Thickness(0, 14, 0, 8), "Ink");
        heading.FontSize = 16;
        heading.FontWeight = FontWeights.SemiBold;
        form.Children.Add(heading);
    }

    private bool Confirm(string action, string prompt, string? details = null) =>
        ChoiceDialog.Choose(HostWindow, action, prompt, details, (action, "confirm")) == "confirm";

    private void Status(string key, params object[] values) => ErrorText.Text = Format(key, values);

    private static string Format(string key, params object[] values) =>
        string.Format(CultureInfo.CurrentCulture, Presentation.Text(key), values);

    private string? PickFolder(string title = "Browse")
    {
        var picker = new OpenFolderDialog { Title = Presentation.Text(title) };
        return ShowPicker(picker) == true ? picker.FolderName : null;
    }

    private string? PickFile(string label, string patterns, string? detected = null)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Filter = $"{Presentation.Text(label)}|{patterns}|{Presentation.Text("AllFiles")}|*.*", CheckFileExists = true,
            InitialDirectory = Path.GetDirectoryName(detected) ?? "", FileName = Path.GetFileName(detected) ?? ""
        };
        return ShowPicker(picker) == true ? picker.FileName : null;
    }

    private string? PickSaveFile(string label, string pattern)
    {
        var picker = new Microsoft.Win32.SaveFileDialog
        {
            Filter = $"{Presentation.Text(label)}|{pattern}", AddExtension = true, DefaultExt = pattern[1..]
        };
        if (ShowPicker(picker) != true)
            return null;
        if (File.Exists(picker.FileName))
            throw new SettingsApplyException("ChooseNewFile");
        return picker.FileName;
    }

    private static TextBox Input(string label, string value = "", bool multiline = false)
    {
        var box = new TextBox
        {
            Text = value, MinHeight = multiline ? 90 : 30, AcceptsReturn = multiline,
            TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
            VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled
        };
        box.SetResourceReference(AutomationProperties.NameProperty, label);
        return box;
    }

    private static PasswordBox PasswordInput(string label, string password = "")
    {
        var box = new PasswordBox { MinHeight = 30, Password = password };
        box.SetResourceReference(AutomationProperties.NameProperty, label);
        return box;
    }

    private static ComboBox Options(string label, IEnumerable<(string Value, string Label)> options, string? selection = null)
    {
        var box = new ComboBox { MinHeight = 30, SelectedValuePath = "Tag" };
        box.SetResourceReference(AutomationProperties.NameProperty, label);
        foreach (var option in options)
        {
            var item = new ComboBoxItem { Tag = option.Value };
            item.SetResourceReference(ContentControl.ContentProperty, option.Label);
            box.Items.Add(item);
        }
        box.SelectedIndex = 0;
        if (selection is not null)
            box.SelectedValue = selection;
        return box;
    }

    private static void AddInput(StackPanel form, string label, FrameworkElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };
        var caption = LabelText(label, new Thickness(0, 0, 10, 0), "Ink");
        caption.Width = 190;
        caption.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(caption, Dock.Left);
        row.Children.Add(caption);
        row.Children.Add(control);
        form.Children.Add(row);
    }

    private bool EditDialog(string title, StackPanel form, string accept, Func<string?>? validate = null)
    {
        var dialog = new Window
        {
            Owner = HostWindow, WindowStartupLocation = WindowStartupLocation.CenterOwner, Width = 590, MaxHeight = 620,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false, Style = (Style)FindResource("ShellWindow")
        };
        dialog.SetResourceReference(Window.TitleProperty, title);
        var panel = new DockPanel { Margin = new Thickness(18) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        DockPanel.SetDock(buttons, Dock.Bottom);
        panel.Children.Add(buttons);
        var error = LabelText("InvalidValue", new Thickness(0, 6, 0, 0), "Warning");
        error.Visibility = Visibility.Collapsed;
        DockPanel.SetDock(error, Dock.Bottom);
        panel.Children.Add(error);
        panel.Children.Add(new ScrollViewer { Content = form, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var apply = new Button { IsDefault = true, Margin = new Thickness(0, 0, 8, 0) };
        apply.SetResourceReference(ContentControl.ContentProperty, accept);
        apply.Click += (_, _) =>
        {
            if (validate?.Invoke() is { } key)
            {
                error.SetResourceReference(TextBlock.TextProperty, key);
                error.Visibility = Visibility.Visible;
            }
            else
                dialog.DialogResult = true;
        };
        var cancel = new Button { IsCancel = true };
        cancel.SetResourceReference(ContentControl.ContentProperty, "Cancel");
        buttons.Children.Add(apply);
        buttons.Children.Add(cancel);
        dialog.Content = panel;
        activeDialog = dialog;
        try { return dialog.ShowDialog() == true; }
        finally { activeDialog = null; }
    }

    private System.Windows.Controls.Button ActionButton(string key, Func<Task>? action = null)
    {
        var button = new System.Windows.Controls.Button { Margin = new Thickness(0, 0, 7, 5) };
        button.SetResourceReference(ContentControl.ContentProperty, key);
        if (action is not null)
            button.Click += async (_, _) => await ExecuteAsync(action);
        return button;
    }

    internal async Task ApplyAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (closed)
            return;
        if (IsOperating)
            throw new InvalidOperationException(Presentation.Text("Unavailable"));
        operation = ApplyForHostAsync(token);
        await operation;
    }

    private async Task ApplyForHostAsync(CancellationToken token)
    {
        await Task.Yield();
        token.ThrowIfCancellationRequested();
        SetHotkeyRecording(false);
        IsEnabled = false;
        try
        {
            if (!await ApplySettingsAsync(token))
                throw new InvalidOperationException(ErrorText.Text);
        }
        finally { IsEnabled = !closed; }
    }

    private Task ExecuteAsync(Func<Task> action) =>
        closed || IsOperating ? Task.CompletedTask : operation = ExecuteCoreAsync(action);

    internal void SyncCapturePaused(bool paused) =>
        model.SyncExternal(SettingsViewModel.Paused, paused ? "true" : "false");

    internal async Task FinishAsync()
    {
        closed = true;
        IsEnabled = false;
        activeDialog?.Close();
        ClosingPage?.Invoke();
        DetachFromHost();
        if (operation is { } pending)
            await pending;
    }

    private async Task ExecuteCoreAsync(Func<Task> action)
    {
        await Task.Yield();
        IsEnabled = false;
        ErrorText.Text = "";
        try
        {
            if (closed)
                return;
            SetHotkeyRecording(false);
            await action();
        }
        catch (Exception error)
        {
            Trace.TraceError("Settings action failed: {0}", error.GetType().Name);
            ErrorText.SetResourceReference(TextBlock.TextProperty, error is SettingsApplyException known ? known.Message : "ActionError");
        }
        finally { IsEnabled = !closed; }
    }

    private void LocalizeError()
    {
        ErrorText.Text = model.Error is { } error ? (model.ErrorField is { } field
            ? $"{Presentation.Text(field)} · {Presentation.Text(error)}" : Presentation.Text(error)) : "";
    }

    private bool closed;
    private Window? owner;
    private Window? activeDialog;
    private event Action? ClosingPage;
    private event Action? RefreshLanguage;

    private Window? HostWindow => Window.GetWindow(this);

    private bool? ShowPicker(CommonDialog picker) =>
        HostWindow is { } window ? picker.ShowDialog(window) : picker.ShowDialog();

    private void PageLoaded(object sender, RoutedEventArgs e)
    {
        if (closed)
            return;
        owner = HostWindow;
        if (owner is not null)
        {
            owner.Activated += HostActivated;
            owner.Deactivated += HostDeactivated;
        }
        presentation.Changed += OnLanguageChanged;
        OnLanguageChanged();
        UpdateVisibleState();
    }

    private void PageUnloaded(object sender, RoutedEventArgs e) => DetachFromHost();

    private void HostActivated(object? sender, EventArgs e) =>
        SetHotkeyRecording(IsVisible && Keyboard.FocusedElement is HotkeyRecorder recorder && IsAncestorOf(recorder));

    private void HostDeactivated(object? sender, EventArgs e) => SetHotkeyRecording(false);

    private void DetachFromHost()
    {
        if (owner is not null)
        {
            owner.Activated -= HostActivated;
            owner.Deactivated -= HostDeactivated;
        }
        owner = null;
        presentation.Changed -= OnLanguageChanged;
        syncRefresh?.Stop();
        SetHotkeyRecording(false);
    }

    private void OnLanguageChanged()
    {
        LocalizeError();
        RefreshLanguage?.Invoke();
    }

    private void UpdateVisibleState()
    {
        if (IsVisible && !closed && Pages.SelectedItem is TabItem { Tag: "SyncTransfer" })
            syncRefresh?.Start();
        else
            syncRefresh?.Stop();
        if (!IsVisible)
            SetHotkeyRecording(false);
    }

    private static System.Windows.Data.Binding Bind(SettingField field, string path) => new(path)
    {
        Source = field, Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged
    };

    private static TextBlock LabelText(string key, Thickness margin, string brush)
    {
        var text = new TextBlock { Margin = margin, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.TextProperty, key);
        text.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return text;
    }
}
