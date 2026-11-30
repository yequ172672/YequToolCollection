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
    private readonly ComboBox delay = new(), ocr = new(), provider = new(), concurrency = new();
    private readonly HotkeyRecorderControl key = new();
    private readonly ToggleSwitch snap = new(), magnifier = new(), copy = new(), pins = new();
    private readonly TextBox folder = new(), target = new(), endpoint = new(), model = new();
    private readonly PasswordBox apiKey = new();
    private readonly CheckBox clearKey = new();
    private readonly TextBlock conflict = new();
    private string invalidKey = "", invalidEndpoint = "", invalidLanguage = "";

    public ScreenshotSettingsPage(SettingsWindow host, ScreenshotSettings settings, bool shortcutUnavailable)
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
        Uri? uri = null;
        if (Provider != TranslationProviderKind.FreeHttp && !string.IsNullOrWhiteSpace(endpoint.Text) &&
            (!Uri.TryCreate(endpoint.Text.Trim(), UriKind.Absolute, out uri) || uri.Scheme is not ("http" or "https")))
            throw new ArgumentException(invalidEndpoint);
        if (string.IsNullOrWhiteSpace(target.Text)) throw new ArgumentException(invalidLanguage);
        return saved with
        {
            HotkeyModifiers = modifiers, HotkeyKey = vk, DelaySeconds = (int)delay.SelectedItem,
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
    }
}
