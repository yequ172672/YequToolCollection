using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

public sealed partial class ClipboardSettingsPage : Page
{
    private readonly SettingsViewModel model;
    private readonly Presentation presentation;
    private readonly Pivot groups = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly List<Action> refreshText = [];
    private readonly Action<bool> recordHotkeys;
    private readonly nint owner;

    internal ClipboardSettingsPage(SettingsViewModel model, Presentation presentation,
        ClipboardTransfers transfers, Func<Func<CancellationToken, Task>, Task> runTransfer,
        Func<string, CancellationToken, Task> copyPrivate, Action<bool> recordHotkeys,
        nint owner, TierStorage profile, Func<Task> historyChanged, Func<string, bool> isProtectedDirectory,
        Func<string, string?, Task> changeProfile, Func<YequToolCollection.Features.Clipboard.Core.HistoryClearFilter, Task<int>> clear, Win32UiSound sound)
    {
        this.model = model;
        this.owner = owner;
        this.presentation = presentation;
        this.recordHotkeys = recordHotkeys;
        var root = new StackPanel { Spacing = 10 };
        var heading = new TextBlock { Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] };
        Translate("Clipboard", value => heading.Text = value);
        root.Children.Add(heading);
        root.Children.Add(groups);
        root.Children.Add(status);
        Content = root;
        foreach (var group in model.Groups)
        {
            var fields = group.Value.Where(field => !SettingsViewModel.HostOwned(field.Definition.Key) &&
                field.Definition.Kind != SettingKind.Hidden).ToArray();
            if (fields.Length == 0) continue;
            var panel = new StackPanel { Spacing = 12, Padding = new Thickness(0, 12, 0, 10) };
            var tab = new PivotItem { Content = panel };
            Translate(group.Key, value => tab.Header = value);
            foreach (var field in fields)
            {
                panel.Children.Add(CreateField(field));
                switch (field.Definition.Key)
                {
                    case SettingsViewModel.SoundVolume:
                        var samples = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
                        foreach (var (label, kind) in new[] { ("CopySound", Core.UiSoundKind.Copy), ("PasteSound", Core.UiSoundKind.Paste) })
                            samples.Children.Add(ActionButton(label, () =>
                            {
                                if (double.TryParse(field.Value, out double percent)) sound.Play(kind, Math.Clamp(percent / 100, 0, 1));
                                return Task.CompletedTask;
                            }));
                        panel.Children.Add(samples);
                        break;
                    case "mqtt_notification_enabled":
                        panel.Children.Add(ServiceStatus(() => (transfers.ReadMqttStatus(), [])));
                        break;
                    case SettingsViewModel.E2eKey:
                        panel.Children.Add(ServiceStatus(transfers.ReadWebDavStatus));
                        panel.Children.Add(TransferButton("SyncNow", token => transfers.SyncWebDavAsync(forceSnapshot: true, token)));
                        break;
                    case GoogleOAuthClient.ClientSecretKey:
                        panel.Children.Add(ServiceStatus(transfers.ReadGoogleDriveStatus, transfers.GoogleEmail));
                        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                        actions.Children.Add(TransferButton("GoogleSignIn", token => transfers.ChangeGoogleSessionAsync(true, token)));
                        actions.Children.Add(TransferButton("GoogleSignOut", token => transfers.ChangeGoogleSessionAsync(false, token)));
                        actions.Children.Add(TransferButton("SyncNow", transfers.SyncGoogleDriveAsync));
                        panel.Children.Add(actions);
                        break;
                    case SettingsViewModel.LanPath:
                        AddLanActions(panel, transfers);
                        panel.Children.Add(ServiceStatus(() => (transfers.LanServer is null ? "LanDisabled" : "LanEnabled", []),
                            () => transfers.LanServer?.Pairing.Endpoint.AbsoluteUri));
                        panel.Children.Add(TransferButton("CopyPairing", token => transfers.LanServer is { } server
                            ? copyPrivate(server.Pairing.QrPayload.AbsoluteUri, token)
                            : throw new SettingsApplyException("LanDisabled")));
                        break;
                }
            }
            if (group.Key == "Clipboard") AddRules(panel);
            if (group.Key == "Hotkeys") AddShortcuts(panel, profile, historyChanged);
            if (group.Key == "General") panel.Children.Add(ActionButton("ResetDefaults", async () =>
            {
                if (await ConfirmAsync("ResetDefaults", "ResetConfirm")) model.ResetDefaults();
            }));
            if (group.Key == "Data")
            {
                var data = new ClipboardDataActions(owner, this, profile, presentation, historyChanged, isProtectedDirectory);
                var database = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                Translate("Profile", value => database.Text = value + "\n" + profile.DatabasePath);
                panel.Children.Add(database);
                var headingData = new TextBlock { Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] };
                Translate("DataImportExport", value => headingData.Text = value);
                panel.Children.Add(headingData);
                panel.Children.Add(TransferButton("BackupProfile", async token => ShowResult(await data.BackupAsync(token))));
                panel.Children.Add(ProfileButton("MoveProfile", restore: false));
                panel.Children.Add(ProfileButton("RestoreProfile", restore: true));
                panel.Children.Add(TransferButton("ImportDitto", async token => ShowResult(await data.ImportDittoAsync(token))));
                panel.Children.Add(TransferButton("ImportTiezx", async token => ShowResult(await data.TransferAsync(import: true, token))));
                panel.Children.Add(TransferButton("ExportTiezx", async token => ShowResult(await data.TransferAsync(import: false, token))));

                panel.Children.Add(ActionButton("OpenFolder", () =>
                {
                    HistoryWindow.OpenShell(profile.DirectoryPath);
                    return Task.CompletedTask;
                }));
                AddClearFilters(panel, clear, historyChanged);

                Button ProfileButton(string key, bool restore) => ActionButton(key, async () =>
                {
                    (string Destination, string? Backup)? request = null;
                    await runTransfer(async token => request = await data.PickProfileChangeAsync(restore, token));
                    if (request is { } selected) await changeProfile(selected.Destination, selected.Backup);
                });
            }
            groups.Items.Add(tab);
        }
        Loaded += (_, _) => { presentation.LanguageChanged += RefreshText; RefreshText(); };
        Unloaded += (_, _) => presentation.LanguageChanged -= RefreshText;

        void ShowResult((string Key, object[] Args)? result)
        {
            if (result is { } value) status.Text = string.Format(presentation.Text(value.Key), value.Args);
        }

        Button TransferButton(string label, Func<CancellationToken, Task> action) =>
            ActionButton(label, () => runTransfer(action));

        TextBlock ServiceStatus(Func<(string Key, object[] Args)> read, Func<string?>? detail = null)
        {
            var text = new TextBlock { TextWrapping = TextWrapping.Wrap };
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromSeconds(1);
            void Update()
            {
                var (key, arguments) = read();
                string translated = string.Format(presentation.Text(key), arguments);
                text.Text = detail?.Invoke() is { Length: > 0 } value ? translated + "\n" + value : translated;
            }
            timer.Tick += (_, _) => Update();
            refreshText.Add(Update);
            text.Loaded += (_, _) => { Update(); timer.Start(); };
            text.Unloaded += (_, _) => timer.Stop();
            return text;
        }
    }

    private Button ActionButton(string label, Func<Task> action)
    {
        var button = new Button();
        Translate(label, text => button.Content = text);
        button.Click += async (_, _) =>
        {
            button.IsEnabled = false;
            status.Text = "";
            try { await action(); }
            catch (OperationCanceledException) { }
            catch (SettingsApplyException error) { status.Text = presentation.Text(error.Message); }
            catch (Exception error) { status.Text = error.Message; }
            finally { button.IsEnabled = true; }
        };
        return button;
    }


    public async Task ApplyAsync(CancellationToken token)
    {
        if (!await model.ApplyAsync(token))
        {
            status.Text = presentation.Text(model.Error ?? "SettingsError");
            throw new InvalidOperationException(status.Text);
        }
        status.Text = "";
    }

    public void VerifyDataActions()
    {
        var data = groups.Items.OfType<PivotItem>().SingleOrDefault(item => Equals(item.Header, presentation.Text("Data")));
        if (data?.Content is not StackPanel panel)
            throw new InvalidOperationException("Clipboard settings did not include the data page.");
        var labels = panel.Children.OfType<Button>().Select(button => button.Content as string).ToHashSet();
        foreach (string key in new[] { "BackupProfile", "MoveProfile", "RestoreProfile", "ImportDitto", "ImportTiezx", "ExportTiezx" })
            if (!labels.Contains(presentation.Text(key)))
                throw new InvalidOperationException($"Clipboard settings did not include {key}.");
    }

    private FrameworkElement CreateField(SettingField field)
    {
        var definition = field.Definition;
        switch (definition.Kind)
        {
            case SettingKind.Folder:
            case SettingKind.Executable:
                return PathField(field);
            case SettingKind.Interface:
                var network = new ComboBox { IsEditable = true, ItemsSource = LanTransferServer.Interfaces().Select(address => address.ToString()).ToArray(), Text = field.Value };
                Translate(definition.Label, label => network.Header = label);
                network.TextSubmitted += (_, args) => field.Value = args.Text;
                network.LostFocus += (_, _) => field.Value = network.Text;
                network.SelectionChanged += (_, _) => { if (network.SelectedItem is string address) field.Value = address; };
                return network;
            case SettingKind.Section:
                var section = new TextBlock { Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] };
                Translate(definition.Label, value => section.Text = value);
                return section;
            case SettingKind.Toggle:
                var toggle = new ToggleSwitch { IsOn = field.Checked };
                Translate(definition.Label, value => toggle.Header = value);
                toggle.Toggled += (_, _) => field.Checked = toggle.IsOn;
                field.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(field.Checked)) toggle.IsOn = field.Checked;
                };
                return toggle;
            case SettingKind.Choice when definition.Key == SettingsViewModel.QuickModifier:
                return CreateRecorder(field);
            case SettingKind.Choice:
                var choice = new ComboBox { MinWidth = 220 };
                Translate(definition.Label, value => choice.Header = value);
                foreach (var option in definition.Choices!)
                {
                    var item = new ComboBoxItem { Tag = option.Value };
                    Translate(option.Label, value => item.Content = value);
                    choice.Items.Add(item);
                    if (option.Value == field.Value) choice.SelectedItem = item;
                }
                choice.SelectionChanged += (_, _) =>
                {
                    if (choice.SelectedItem is ComboBoxItem { Tag: string value }) field.Value = value;
                };
                field.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(field.Value))
                        choice.SelectedItem = choice.Items.OfType<ComboBoxItem>().FirstOrDefault(item => Equals(item.Tag, field.Value));
                };
                return choice;
            case SettingKind.Secret:
                var secret = new PasswordBox { Password = field.Value, MaxWidth = 520, HorizontalAlignment = HorizontalAlignment.Stretch };
                Translate(definition.Label, value => secret.Header = value);
                secret.PasswordChanged += (_, _) => field.Value = secret.Password;
                field.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(field.Value) && secret.Password != field.Value) secret.Password = field.Value;
                };
                return secret;
            case SettingKind.Chord:
                return CreateRecorder(field);
            default:
                var text = new TextBox
                {
                    Text = field.Value,
                    AcceptsReturn = definition.Kind == SettingKind.Multiline,
                    TextWrapping = definition.Kind == SettingKind.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                    MaxWidth = 520,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                if (definition.Kind == SettingKind.Number)
                    text.InputScope = new Microsoft.UI.Xaml.Input.InputScope
                    {
                        Names = { new Microsoft.UI.Xaml.Input.InputScopeName(Microsoft.UI.Xaml.Input.InputScopeNameValue.Number) }
                    };
                Translate(definition.Label, value => text.Header = value);
                text.TextChanged += (_, _) => field.Value = text.Text;
                field.PropertyChanged += (_, args) =>
                {
                    if (args.PropertyName == nameof(field.Value) && text.Text != field.Value) text.Text = field.Value;
                };
                return text;
        }
    }

    private FrameworkElement CreateRecorder(SettingField field)
    {
        bool modifierOnly = field.Definition.Key == SettingsViewModel.QuickModifier;
        string DisplayValue() => modifierOnly
            ? field.Definition.Choices!.FirstOrDefault(option => option.Value == field.Value && option.Value != "disabled")?.Label ?? ""
            : field.Value;
        var recorder = Recorder(field.Definition.Label, DisplayValue());
        recorder.ModifierOnly = modifierOnly;
        recorder.ValueCommitted = value => field.Value = modifierOnly
            ? (value.Length == 0 ? "disabled" : value.ToLowerInvariant()) : value;
        field.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(field.Value)) recorder.Value = DisplayValue();
        };
        Translate(field.Definition.Label, label => recorder.Localize(label, presentation.Text));
        if (field.Definition.Key == SettingsViewModel.Open)
        {
            var winV = model.Groups["Hotkeys"].Single(item => item.Definition.Key == SettingsViewModel.WinV);
            void UpdateEnabled() => recorder.IsEnabled = !winV.Checked;
            winV.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(winV.Checked)) UpdateEnabled(); };
            UpdateEnabled();
        }
        return recorder;
    }

    private HotkeyRecorderControl Recorder(string label, string value)
    {
        var recorder = new HotkeyRecorderControl { Value = value, RecordingChanged = SetRecording };
        recorder.Localize(presentation.Text(label), presentation.Text);
        return recorder;
    }

    private bool SetRecording(bool recording)
    {
        try { recordHotkeys(recording); return true; }
        catch (SettingsApplyException error) { status.Text = presentation.Text(error.Message); }
        catch (Exception error)
        {
            System.Diagnostics.Trace.TraceError(error.ToString());
            status.Text = presentation.Text("SettingsError");
        }
        return false;
    }

    private void Translate(string key, Action<string> set)
    {
        void Update() => set(presentation.Text(key));
        refreshText.Add(Update);
        Update();
    }

    private void RefreshText()
    {
        foreach (var refresh in refreshText) refresh();
    }
}
