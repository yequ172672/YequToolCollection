using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.UI;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Ocr;

namespace YequToolCollection.UIHost;

internal sealed class ScreenshotSettingsPage : StackPanel
{
    private readonly SettingsWindow host;
    private ScreenshotSettings saved;
    private readonly ComboBox delay = new(), recordFps = new(), recordCodec = new(), recordQuality = new(),
        ocr = new(), provider = new(), concurrency = new();
    private readonly NumberBox recordBitrate = new();
    private readonly HotkeyRecorderControl key = new(), silentKey = new(), recordKey = new();
    private readonly ToggleSwitch snap = new(), magnifier = new(), copy = new(), pins = new(),
        silentCopy = new(), silentIndicator = new(),
        recordCursor = new(), recordSystemAudio = new(), recordMicrophone = new(), recordIndicator = new();
    private readonly TextBox folder = new(), silentFolder = new(), target = new(), endpoint = new(), model = new();
    private readonly PasswordBox apiKey = new();
    private readonly CheckBox clearKey = new();
    private readonly TextBlock conflict = new(), silentConflict = new(), recordConflict = new(),
        recordQualityHint = new() { Opacity = 0.75, TextWrapping = TextWrapping.Wrap };
    private string invalidKey = "", invalidEndpoint = "", invalidLanguage = "";

    public ScreenshotSettingsPage(SettingsWindow host, ScreenshotSettings settings,
        bool shortcutUnavailable, bool silentShortcutUnavailable = false, bool recordShortcutUnavailable = false)
    {
        this.host = host;
        saved = settings;
        Spacing = 12;
        Children.Add(host.Heading("Screenshot"));
        if (settings.HotkeyKey != 0 && HotkeyChord.TryFormat(settings.HotkeyKey, settings.HotkeyModifiers, out var currentKey))
            key.Value = currentKey;
        key.RecordingChanged = host.SetRecording;
        Label("Hotkey", label => key.Localize(label, host.Text));
        Children.Add(key);
        Label("HotkeyBusy", value => conflict.Text = value);
        conflict.Visibility = shortcutUnavailable ? Visibility.Visible : Visibility.Collapsed;
        Children.Add(conflict);
        Label("InvalidHotkey", value => invalidKey = value);
        Label("InvalidEndpoint", value => invalidEndpoint = value);
        Label("InvalidLanguage", value => invalidLanguage = value);

        Numbers(delay, "DelaySeconds", 0, 61, settings.DelaySeconds);
        Switch(snap, "SnapElements", settings.SnapToElements);
        Switch(magnifier, "Magnifier", settings.ShowMagnifier);
        Switch(copy, "Copy", settings.CopyToClipboard);
        Field(folder, "SaveFolder", settings.SaveFolder);
        var browse = new Button();
        Label("Browse", value => browse.Content = value);
        browse.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(host));
                picker.FileTypeFilter.Add("*");
                if (await picker.PickSingleFolderAsync() is { } selected) folder.Text = selected.Path;
            }
            catch (Exception error) { host.Report(error.Message); }
        };
        Children.Add(browse);
        Switch(pins, "RestorePins", settings.RestorePins);

        Children.Add(host.Heading("ScreenshotSilentFullscreen"));
        if (settings.SilentFullscreenHotkeyKey != 0 &&
            HotkeyChord.TryFormat(settings.SilentFullscreenHotkeyKey, settings.SilentFullscreenHotkeyModifiers, out var currentSilentKey))
            silentKey.Value = currentSilentKey;
        silentKey.RecordingChanged = host.SetRecording;
        Label("SilentFullscreenHotkey", label => silentKey.Localize(label, host.Text));
        Children.Add(silentKey);
        Label("HotkeyBusy", value => silentConflict.Text = value);
        silentConflict.Visibility = silentShortcutUnavailable ? Visibility.Visible : Visibility.Collapsed;
        Children.Add(silentConflict);
        Field(silentFolder, "SilentFullscreenSaveFolder", settings.SilentFullscreenSaveFolder);
        silentFolder.PlaceholderText = ScreenshotSettings.GetDefaultSilentFullscreenSaveFolder();
        var browseSilent = new Button();
        Label("Browse", value => browseSilent.Content = value);
        browseSilent.Click += async (_, _) =>
        {
            try
            {
                var picker = new FolderPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(host));
                picker.FileTypeFilter.Add("*");
                if (await picker.PickSingleFolderAsync() is { } selected) silentFolder.Text = selected.Path;
            }
            catch (Exception error) { host.Report(error.Message); }
        };
        Children.Add(browseSilent);
        Switch(silentCopy, "SilentFullscreenCopy", settings.SilentFullscreenCopyToClipboard);
        Switch(silentIndicator, "SilentFullscreenIndicator", settings.SilentFullscreenShowIndicator);

        Children.Add(host.Heading("ScreenshotRecording"));
        if (settings.RecordFullscreenHotkeyKey != 0 &&
            HotkeyChord.TryFormat(settings.RecordFullscreenHotkeyKey, settings.RecordFullscreenHotkeyModifiers, out var currentRecordKey))
            recordKey.Value = currentRecordKey;
        recordKey.RecordingChanged = host.SetRecording;
        Label("RecordHotkey", label => recordKey.Localize(label, host.Text));
        Children.Add(recordKey);
        Label("HotkeyBusy", value => recordConflict.Text = value);
        recordConflict.Visibility = recordShortcutUnavailable ? Visibility.Visible : Visibility.Collapsed;
        Children.Add(recordConflict);
        Label("RecordFrameRate", value => recordFps.Header = value);
        int[] fpsChoices = new[] { 15, 24, 30, 60 }.Append(settings.RecordFrameRate).Distinct().Order().ToArray();
        recordFps.ItemsSource = fpsChoices;
        recordFps.SelectedItem = settings.RecordFrameRate;
        Children.Add(recordFps);
        Label("RecordCodec", value => recordCodec.Header = value);
        foreach (var codecKind in Enum.GetValues<RecordingVideoCodec>())
        {
            var item = new ComboBoxItem { Tag = codecKind };
            Label("RecordCodec" + codecKind, value => item.Content = value);
            recordCodec.Items.Add(item);
            if (codecKind == settings.RecordVideoCodec) recordCodec.SelectedItem = item;
        }
        Children.Add(recordCodec);
        Label("RecordQuality", value => recordQuality.Header = value);
        foreach (var presetKind in Enum.GetValues<RecordingQualityPreset>())
        {
            var item = new ComboBoxItem { Tag = presetKind };
            Label("RecordQuality" + presetKind, value => item.Content = value);
            recordQuality.Items.Add(item);
            if (presetKind == settings.RecordQualityPreset) recordQuality.SelectedItem = item;
        }
        Children.Add(recordQuality);
        Children.Add(recordQualityHint);
        Label("RecordBitrate", value => recordBitrate.Header = value);
        recordBitrate.Minimum = RecordingEncoding.MinBitrateMbps;
        recordBitrate.Maximum = RecordingEncoding.MaxBitrateMbps;
        recordBitrate.SmallChange = 1;
        recordBitrate.LargeChange = 5;
        recordBitrate.SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Compact;
        recordBitrate.Value = Math.Clamp(settings.RecordBitrateMbps,
            RecordingEncoding.MinBitrateMbps, RecordingEncoding.MaxBitrateMbps);
        Children.Add(recordBitrate);
        recordQuality.SelectionChanged += (_, _) => RefreshRecordingQuality();
        RefreshRecordingQuality();
        Switch(recordCursor, "RecordCursor", settings.RecordCaptureCursor);
        Switch(recordSystemAudio, "RecordSystemAudio", settings.RecordSystemAudio);
        Switch(recordMicrophone, "RecordMicrophone", settings.RecordMicrophone);
        Switch(recordIndicator, "RecordIndicator", settings.RecordShowIndicator);

        Children.Add(host.Heading("ScreenshotTextTools"));
        Label("OcrLanguage", value => ocr.Header = value);
        var automatic = new ComboBoxItem();
        Label("Automatic", value => automatic.Content = value);
        ocr.Items.Add(automatic);
        var languages = new WindowsOcrService().GetAvailability().Languages.ToList();
        if (settings.OcrLanguage is { Length: > 0 } current && !languages.Contains(current)) languages.Add(current);
        foreach (var language in languages) ocr.Items.Add(language);
        ocr.SelectedItem = (object?)settings.OcrLanguage ?? automatic;
        Children.Add(ocr);
        Field(target, "TargetLanguage", settings.TargetLanguage);
        Label("Provider", value => provider.Header = value);
        foreach (var kind in Enum.GetValues<TranslationProviderKind>())
        {
            var item = new ComboBoxItem { Tag = kind };
            Label(kind.ToString(), value => item.Content = value);
            provider.Items.Add(item);
            if (kind == settings.Provider) provider.SelectedItem = item;
        }
        Children.Add(provider);
        Field(endpoint, "Endpoint", settings.TranslationEndpoint?.AbsoluteUri);
        Field(model, "Model", settings.TranslationModel);
        Label("ApiKey", value => apiKey.Header = value);
        Children.Add(apiKey);
        Label("ClearKey", value => clearKey.Content = value);
        Children.Add(clearKey);
        Numbers(concurrency, "Batches", 1, 16, settings.MaxConcurrentBatches);
        provider.SelectionChanged += (_, _) => RefreshProvider();
        RefreshProvider();
    }

    private RecordingVideoCodec SelectedCodec =>
        (RecordingVideoCodec)((ComboBoxItem)(recordCodec.SelectedItem ?? recordCodec.Items[0])).Tag;
    private RecordingQualityPreset SelectedQuality =>
        (RecordingQualityPreset)((ComboBoxItem)(recordQuality.SelectedItem ?? recordQuality.Items[0])).Tag;
    private void RefreshRecordingQuality()
    {
        var preset = SelectedQuality;
        recordBitrate.Visibility = preset == RecordingQualityPreset.Custom ? Visibility.Visible : Visibility.Collapsed;
        recordQualityHint.Text = host.Text("ScreenshotRecordQualityHint" + preset);
    }

    private TranslationProviderKind Provider => (TranslationProviderKind)((ComboBoxItem)provider.SelectedItem).Tag;
    private void RefreshProvider()
    {
        model.Visibility = Provider == TranslationProviderKind.OpenAiCompatible ? Visibility.Visible : Visibility.Collapsed;
        endpoint.Visibility = apiKey.Visibility = clearKey.Visibility = Provider == TranslationProviderKind.FreeHttp
            ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Label(string keyName, Action<string> set) => host.Localize("Screenshot" + keyName, set);

    private void Numbers(ComboBox box, string label, int first, int count, int selected)
    {
        Label(label, value => box.Header = value);
        box.ItemsSource = Enumerable.Range(first, count).ToArray();
        box.SelectedItem = selected;
        Children.Add(box);
    }

    private void Switch(ToggleSwitch control, string label, bool enabled)
    {
        Label(label, value => control.Header = value);
        Label("On", value => control.OnContent = value);
        Label("Off", value => control.OffContent = value);
        control.IsOn = enabled;
        Children.Add(control);
    }

    private void Field(TextBox box, string label, string? initial)
    {
        Label(label, value => box.Header = value);
        box.Text = initial ?? "";
        Children.Add(box);
    }

    public ScreenshotSettings ReadSettings()
    {
        uint modifiers = 0, vk = 0;
        if (key.Value.Length != 0 && !HotkeyChord.TryParse(key.Value, out modifiers, out vk))
            throw new ArgumentException(invalidKey);
        uint silentModifiers = 0, silentVk = 0;
        if (silentKey.Value.Length != 0 && !HotkeyChord.TryParse(silentKey.Value, out silentModifiers, out silentVk))
            throw new ArgumentException(invalidKey);
        uint recordModifiers = 0, recordVk = 0;
        if (recordKey.Value.Length != 0 && !HotkeyChord.TryParse(recordKey.Value, out recordModifiers, out recordVk))
            throw new ArgumentException(invalidKey);
        Uri? uri = null;
        if (Provider != TranslationProviderKind.FreeHttp && !string.IsNullOrWhiteSpace(endpoint.Text) &&
            (!Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out uri) || uri.Scheme is not ("http" or "https")))
            throw new ArgumentException(invalidEndpoint);
        if (string.IsNullOrWhiteSpace(target.Text)) throw new ArgumentException(invalidLanguage);
        return saved with
        {
            HotkeyModifiers = modifiers, HotkeyKey = vk,
            SilentFullscreenHotkeyModifiers = silentModifiers, SilentFullscreenHotkeyKey = silentVk,
            SilentFullscreenSaveFolder = string.IsNullOrWhiteSpace(silentFolder.Text) ? null : Path.GetFullPath(silentFolder.Text.Trim()),
            SilentFullscreenCopyToClipboard = silentCopy.IsOn,
            SilentFullscreenShowIndicator = silentIndicator.IsOn,
            RecordFullscreenHotkeyModifiers = recordModifiers, RecordFullscreenHotkeyKey = recordVk,
            RecordFrameRate = (int)recordFps.SelectedItem,
            RecordCaptureCursor = recordCursor.IsOn,
            RecordSystemAudio = recordSystemAudio.IsOn,
            RecordMicrophone = recordMicrophone.IsOn,
            RecordShowIndicator = recordIndicator.IsOn,
            RecordVideoCodec = SelectedCodec,
            RecordQualityPreset = SelectedQuality,
            RecordBitrateMbps = double.IsFinite(recordBitrate.Value)
                ? Math.Clamp((int)Math.Round(recordBitrate.Value), RecordingEncoding.MinBitrateMbps, RecordingEncoding.MaxBitrateMbps)
                : saved.RecordBitrateMbps,
            DelaySeconds = (int)delay.SelectedItem,
            SnapToElements = snap.IsOn, ShowMagnifier = magnifier.IsOn, CopyToClipboard = copy.IsOn,
            SaveFolder = string.IsNullOrWhiteSpace(folder.Text) ? null : Path.GetFullPath(folder.Text.Trim()),
            RestorePins = pins.IsOn, OcrLanguage = ocr.SelectedItem as string, TargetLanguage = target.Text.Trim(),
            Provider = Provider, TranslationEndpoint = uri, TranslationModel = string.IsNullOrWhiteSpace(model.Text) ? null : model.Text.Trim(),
            MaxConcurrentBatches = (int)concurrency.SelectedItem,
            ProtectedApiKey = Provider == saved.Provider && uri == saved.TranslationEndpoint && clearKey.IsChecked != true
                ? saved.ProtectedApiKey : null
        };
    }

    public async Task<ScreenshotSettings> PrepareAsync()
    {
        var settings = ReadSettings();
        if (Provider != TranslationProviderKind.FreeHttp && clearKey.IsChecked != true && apiKey.Password.Length > 0)
            settings = settings with { ProtectedApiKey = await ScreenshotCredential.ProtectAsync(apiKey.Password) };
        return settings;
    }

    public void Applied(ScreenshotSettings settings)
    {
        saved = settings;
        apiKey.Password = "";
        clearKey.IsChecked = false;
        conflict.Visibility = Visibility.Collapsed;
        silentConflict.Visibility = Visibility.Collapsed;
        recordConflict.Visibility = Visibility.Collapsed;
    }
}
