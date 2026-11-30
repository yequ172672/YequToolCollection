using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using YequToolCollection.Features.Yanzi.Commands;
using YequToolCollection.Features.Yanzi.Settings;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed partial class YanziSettingsPage : Page
{
    private IReadOnlyList<CommandDescriptor> commands = [];
    private YanziSettings draft = null!;
    private YanziText text = null!;
    private nint ownerHandle;
    private Func<YanziSettings, Task>? save;
    private Func<Task>? openExtensions;
    private string? statusKey;
    private bool updating;
    private bool saving;

    public YanziSettingsPage() => InitializeComponent();

    public void SetRecordingHandler(Func<bool, bool> handler) =>
        LauncherHotkey.RecordingChanged = PanelHotkey.RecordingChanged = handler;

    internal void ShowInputError() => Report("InputError");

    internal void LoadSettings(YanziText text, Window owner, YanziSettings settings,
        IReadOnlyList<CommandDescriptor> commands, Func<YanziSettings, Task> save, Func<Task> openExtensions)
    {
        draft = settings.Normalize();
        this.text = text;
        this.commands = commands;
        this.save = save;
        this.openExtensions = openExtensions;
        ownerHandle = WinRT.Interop.WindowNative.GetWindowHandle(owner);
        updating = true;
        LauncherEnabled.IsChecked = draft.LauncherHotkeyEnabled;
        LauncherHotkey.Value = draft.LauncherHotkey;
        PanelEnabled.IsChecked = draft.QuickPanelHotkeyEnabled;
        PanelHotkey.Value = draft.QuickPanelHotkey;
        HoldEnabled.IsChecked = draft.RightHoldEnabled;
        HoldDelay.Value = draft.RightHoldMilliseconds;
        DragThreshold.Value = draft.RightHoldDragThresholdPixels;
        Fullscreen.IsChecked = draft.ExcludeFullscreen;
        Exclusions.Text = string.Join(", ", draft.ExcludedProcesses);
        Everything.IsChecked = draft.UseEverything;
        RefreshRoots(null);
        SelectHoldOwner(draft.RightHoldOwner switch { "panel" => 1, "none" => 2, _ => 0 });
        updating = false;
        RefreshLayouts(LayoutKind.Radial, draft.SelectedRadialPageId);
        UpdateInputState();
        text.Attach(this, Localize);
    }

    internal void SetCommands(IReadOnlyList<CommandDescriptor> commands)
    {
        this.commands = commands;
        RefreshAssignment();
    }

    private void Localize()
    {
        Heading.Text = text["YanziSettings"];
        LauncherEnabled.Content = text.Text("LauncherEnabled");
        LauncherHotkey.Localize(text.Text("LauncherHotkey"), key => text[key]);
        PanelEnabled.Content = text.Text("PanelEnabled");
        PanelHotkey.Localize(text.Text("PanelHotkey"), key => text[key]);
        HoldEnabled.Content = text.Text("HoldEnabled");
        HoldOwner.Header = text.Text("HoldOwner");
        SelectHoldOwner(HoldOwner.SelectedIndex);
        HoldDelay.Header = text.Text("HoldDelay");
        DragThreshold.Header = text.Text("DragTolerance");
        Fullscreen.Content = text.Text("IgnoreFullscreen");
        Exclusions.Header = text.Text("ExcludedProcesses");
        Exclusions.PlaceholderText = text.Text("ExclusionHint");
        SearchHeading.Text = text.Text("SearchFolders");
        AutomationProperties.SetName(SearchRoots, SearchHeading.Text);
        AddFolder.Content = text.Text("AddFolder");
        RemoveFolder.Content = text.Text("RemoveFolder");
        Everything.Content = text.Text("Everything");
        EverythingHint.Text = text.Text("EverythingHint");
        SaveButton.Content = text.Text("SaveSettings");
        ExtensionsButton.Content = text.Text("ManageExtensions");
        LocalizeLayouts();
        Report(statusKey);
    }

    private void SelectHoldOwner(int selected)
    {
        HoldOwner.ItemsSource = new[] { text.Text("Radial"), text.Text("Panel"), text.Text("Off") };
        HoldOwner.SelectedIndex = selected;
    }

    private void InputChanged(object sender, RoutedEventArgs e)
    {
        if (!updating && draft is not null)
            UpdateInputState();
    }

    private void UpdateInputState()
    {
        LauncherHotkey.IsEnabled = LauncherEnabled.IsChecked == true;
        PanelHotkey.IsEnabled = PanelEnabled.IsChecked == true;
        HoldOwner.IsEnabled = HoldEnabled.IsChecked == true;
        HoldDelay.IsEnabled = DragThreshold.IsEnabled = Fullscreen.IsEnabled = Exclusions.IsEnabled =
            HoldOwner.IsEnabled && HoldOwner.SelectedIndex != 2;
    }

    private async void AddFolderClicked(object sender, RoutedEventArgs e)
    {
        AddFolder.IsEnabled = false;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            WinRT.Interop.InitializeWithWindow.Initialize(picker, ownerHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
                return;

            var path = Path.TrimEndingDirectorySeparator(folder.Path);
            if (!draft.LocalSearchRoots.Contains(path, StringComparer.OrdinalIgnoreCase))
                draft.LocalSearchRoots.Add(path);
            RefreshRoots(path);
        }
        catch (Exception exception) { Report("PickerFailed", exception); }
        finally { AddFolder.IsEnabled = true; }
    }

    private void RemoveFolderClicked(object sender, RoutedEventArgs e)
    {
        if (SearchRoots.SelectedItem is string path)
        {
            draft.LocalSearchRoots.Remove(path);
            RefreshRoots(null);
        }
    }

    private void RefreshRoots(string? selection)
    {
        SearchRoots.ItemsSource = draft.LocalSearchRoots.ToArray();
        SearchRoots.SelectedItem = selection;
    }

    private void SearchRootChanged(object sender, SelectionChangedEventArgs e) =>
        RemoveFolder.IsEnabled = SearchRoots.SelectedItem is string;

    internal void UseHostApply() => SaveButton.Visibility = Visibility.Collapsed;

    private async void SaveClicked(object sender, RoutedEventArgs e)
    {
        try { await ApplyAsync(); }
        catch (InvalidOperationException) { /* ApplyAsync already reported the localized error on this page. */ }
    }

    public async Task ApplyAsync()
    {
        if (save is null || saving)
            return;

        saving = true;
        SaveButton.IsEnabled = false;
        try
        {
            await save(draft with
            {
                LauncherHotkeyEnabled = LauncherEnabled.IsChecked == true,
                LauncherHotkey = LauncherHotkey.Value,
                QuickPanelHotkeyEnabled = PanelEnabled.IsChecked == true,
                QuickPanelHotkey = PanelHotkey.Value,
                RightHoldEnabled = HoldEnabled.IsChecked == true,
                RightHoldOwner = HoldOwner.SelectedIndex switch { 1 => "panel", 2 => "none", _ => "radial" },
                RightHoldMilliseconds = double.IsFinite(HoldDelay.Value) ? (int)HoldDelay.Value : 350,
                RightHoldDragThresholdPixels = double.IsFinite(DragThreshold.Value) ? (int)DragThreshold.Value : 8,
                ExcludeFullscreen = Fullscreen.IsChecked == true,
                ExcludedProcesses = Exclusions.Text.Split(',', ';', '，', '；').ToList(),
                UseEverything = Everything.IsChecked == true
            });
            Report("SettingsSaved");
        }
        catch (Exception exception)
        {
            string key = exception switch
            {
                YanziInput.ShortcutException invalid => invalid.ResourceKey,
                YanziModule.InputRegistrationException => "InputError",
                _ => "SettingsFailed"
            };
            Report(key, exception);
            throw new InvalidOperationException(text.Text(key), exception);
        }
        finally { saving = false; SaveButton.IsEnabled = true; }
    }

    private async void ExtensionsClicked(object sender, RoutedEventArgs e)
    {
        if (openExtensions is null || saving)
            return;
        try { await openExtensions(); }
        catch (Exception exception) { Report("ExtensionsFailed", exception); }
    }

    private void Report(string? key, Exception? error = null)
    {
        if (error is not null) Trace.TraceError(error.ToString());
        statusKey = key;
        Status.Text = key is null ? "" : text.Text(key);
    }
}
