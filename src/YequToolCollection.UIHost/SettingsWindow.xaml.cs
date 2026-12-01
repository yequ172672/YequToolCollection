using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using YequToolCollection.UI;
using YequToolCollection.Windows;

namespace YequToolCollection.UIHost;

internal sealed record SettingsSection(string Id, string TitleKey, Symbol Icon, Func<FrameworkElement> Create,
    Func<CancellationToken, Task>? Apply = null);

public sealed partial class SettingsWindow : Window
{
    private readonly HostUpdates updates;
    private readonly Presentation presentation;
    private readonly Dictionary<string, (SettingsSection Descriptor, NavigationViewItem Item, FrameworkElement? View)> sections = [];
    private readonly List<Action> translations = [];
    private readonly CancellationTokenSource lifetime = new();
    private readonly Func<HostPreferences, StartupMode?, Task> save;
    private readonly Func<string, bool, Task> setModulePaused;
    private readonly Dictionary<string, CheckBox> pauseBoxes = [];
    private readonly string licenses;
    private HostPreferences preferences;
    private SettingsSection? selected;
    private StartupMode? currentStartup;
    private ComboBox theme = null!, language = null!, startup = null!;
    private CheckBox prereleases = null!, idleUpdates = null!;
    private NumberBox updateInterval = null!;
    private bool applying;

    internal SettingsWindow(Presentation presentation, HostPreferences preferences,
        Func<HostPreferences, StartupMode?, Task> save, Func<string, bool, Task> setModulePaused,
        HostUpdates updates, string licenses, IEnumerable<SettingsSection> featureSections)
    {
        this.presentation = presentation;
        this.preferences = preferences;
        this.save = save;
        this.setModulePaused = setModulePaused;
        this.updates = updates;
        this.licenses = licenses;
        InitializeComponent();
        AppWindow.Resize(WindowChrome.ToPhysicalSize(this, 960, 680));
        Add(new("general", "General", Symbol.Setting, CreateGeneral, ApplyGeneralAsync));
        foreach (var section in featureSections) Add(section);
        Add(new("about", "AboutLicenses", Symbol.Help, CreateAbout));
        Localize("Apply", text => ApplyButton.Content = text);
        presentation.LanguageChanged += RefreshText;
        Closed += (_, _) =>
        {
            presentation.LanguageChanged -= RefreshText;
            lifetime.Cancel();
            lifetime.Dispose();
        };
        SelectSection("general");
        RefreshText();
    }

    private void Add(SettingsSection section)
    {
        var item = new NavigationViewItem { Tag = section.Id, Icon = new SymbolIcon(section.Icon) };
        Localize(section.TitleKey, text => item.Content = text);
        sections.Add(section.Id, (section, item, null));
        Pages.MenuItems.Add(item);
    }

    internal void SelectSection(string id) =>
        Pages.SelectedItem = (sections.TryGetValue(id, out var next) ? next : sections["general"]).Item;

    internal object? CurrentPage => Section.Content;

    private void SelectPage(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (args.SelectedItem is not NavigationViewItem { Tag: string id } || !sections.TryGetValue(id, out var entry)) return;
        selected = entry.Descriptor;
        if (entry.View is null)
        {
            entry.View = entry.Descriptor.Create();
            sections[id] = entry;
        }
        Section.Content = entry.View;
        Section.ChangeView(null, 0, null, true);
        ApplyButton.Visibility = selected.Apply is null ? Visibility.Collapsed : Visibility.Visible;
        Report("");
    }

    internal void Report(string message) => Status.Text = message;

    private async void ApplyPage(object sender, RoutedEventArgs args)
    {
        if (applying || selected?.Apply is not { } apply) return;
        applying = true;
        ApplyButton.IsEnabled = false;
        var token = lifetime.Token;
        try { await apply(token); Report(""); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) { Report(error.Message); }
        finally { applying = false; ApplyButton.IsEnabled = true; }
    }

    private FrameworkElement CreateGeneral()
    {
        var panel = new StackPanel { Spacing = 16 };
        panel.Children.Add(Heading("General"));
        theme = Choice("Theme", ["System", "Light", "Dark"], (int)preferences.Theme);
        language = Choice("Language", ["System", "English", "简体中文", "繁體中文"], preferences.Language switch
        { "en" => 1, "zh" => 2, "tw" => 3, _ => 0 });
        try { currentStartup = Autostart.Read(); }
        catch (Exception error) { Report(error.Message); }
        startup = Choice("Autostart", ["Disabled", "StartupRun", "StartupTask"], (int?)currentStartup ?? 0);
        startup.IsEnabled = currentStartup.HasValue;
        panel.Children.Add(theme);
        panel.Children.Add(language);
        panel.Children.Add(startup);
        foreach (var (id, title) in new[] { ("clipboard", "Clipboard"), ("screenshot", "Screenshot"),
                     ("startmenu", "StartMenu_Title"), ("yanzi", "Yanzi") })
        {
            var pause = new CheckBox { IsChecked = preferences.IsPaused(id) };
            Microsoft.UI.Xaml.Automation.AutomationProperties.SetAutomationId(pause, "PauseModule_" + id);
            Localize("PauseModule", format => pause.Content = string.Format(format, presentation.Text(title)));
            pauseBoxes.Add(id, pause);
            pause.Click += async (_, _) =>
            {
                pause.IsEnabled = false;
                try { await setModulePaused(id, pause.IsChecked == true); }
                catch (Exception error) { pause.IsChecked = preferences.IsPaused(id); Report(error.Message); }
                finally { pause.IsEnabled = true; }
            };
            panel.Children.Add(pause);
        }
        panel.Children.Add(Heading("HostUpdates"));
        prereleases = new CheckBox { IsChecked = preferences.IncludePrereleases };
        Localize("HostUpdatePrereleases", text => prereleases.Content = text);
        panel.Children.Add(prereleases);
        updateInterval = new NumberBox
        {
            Minimum = 1, Maximum = HostPreferences.MaximumUpdateIntervalHours,
            Value = preferences.EffectiveUpdateIntervalHours, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 180
        };
        Localize("HostUpdateInterval", text => updateInterval.Header = text);
        panel.Children.Add(updateInterval);
        idleUpdates = new CheckBox { IsChecked = preferences.IdleAutoUpdate, IsEnabled = updates.IsInstalled };
        Localize("IdleAutoUpdate", text => idleUpdates.Content = text);
        panel.Children.Add(idleUpdates);

        var row = new StackPanel { Spacing = 8, Orientation = Orientation.Horizontal };
        var check = new Button();
        Localize("HostUpdateCheck", text => check.Content = text);
        var install = new Button();
        Localize("HostUpdateInstall", text => install.Content = text);
        var open = new HyperlinkButton { Visibility = Visibility.Collapsed };
        Localize("HostUpdateOpen", text => open.Content = text);
        var result = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var notes = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        void Refresh()
        {
            var release = updates.Available;
            check.IsEnabled = install.IsEnabled = !updates.Busy;
            install.Visibility = updates.CanInstall ? Visibility.Visible : Visibility.Collapsed;
            open.Visibility = release is not null ? Visibility.Visible : Visibility.Collapsed;
            if (release is not null) open.NavigateUri = release.Url;
            result.Text = updates.StatusKey is { } key ? presentation.Text(key) : "";
            if (release is not null) result.Text = (result.Text + " " + release.Tag).Trim();
            notes.Text = release?.Notes ?? "";
            notes.Visibility = notes.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }
        check.Click += async (_, _) => await updates.CheckAsync();
        install.Click += async (_, _) => await updates.InstallAsync();
        updates.Changed += Refresh;
        Closed += (_, _) => updates.Changed -= Refresh;
        translations.Add(Refresh);
        Refresh();
        row.Children.Add(check);
        row.Children.Add(install);
        row.Children.Add(open);
        panel.Children.Add(row);
        panel.Children.Add(result);
        panel.Children.Add(notes);
        return panel;
    }

    private async Task ApplyGeneralAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        double hours = updateInterval.Value;
        if (double.IsNaN(hours) || hours < 1 || hours > HostPreferences.MaximumUpdateIntervalHours || hours != Math.Truncate(hours))
            throw new ArgumentException(presentation.Text("HostUpdateIntervalInvalid"));
        var next = preferences with
        {
            Theme = (ThemeMode)theme.SelectedIndex,
            Language = language.SelectedIndex switch { 1 => "en", 2 => "zh", 3 => "tw", _ => null },
            IncludePrereleases = prereleases.IsChecked == true,
            UpdateIntervalHours = (int)hours,
            IdleAutoUpdate = idleUpdates.IsChecked == true
        };
        var nextStartup = startup.IsEnabled ? (StartupMode?)startup.SelectedIndex : null;
        await save(next, nextStartup != currentStartup ? nextStartup : null);
        currentStartup = nextStartup;
        preferences = next with { PausedModules = preferences.PausedModules };
    }

    internal void UpdateModulePause(string id, bool paused)
    {
        preferences = preferences.WithPause(id, paused);
        if (pauseBoxes.TryGetValue(id, out var box)) box.IsChecked = paused;
    }

    private FrameworkElement CreateAbout()
    {
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Heading("AboutLicenses"));
        panel.Children.Add(new TextBlock { Text = $"{GitHubUpdateChecker.ProductName} {GitHubUpdateChecker.InstalledVersion}" });
        var project = new StackPanel { Spacing = 8 };
        project.Children.Add(Heading("HostProjectInfo"));
        project.Children.Add(LinkRow("HostProjectRepository", (GitHubUpdateChecker.Repository, GitHubUpdateChecker.RepositoryUrl)));
        project.Children.Add(LinkRow("HostProjectAuthor", ("Yequ (@yequ172672)", "https://github.com/" + GitHubUpdateChecker.Owner),
            ("夜曲_flac", "https://space.bilibili.com/93825767")));
        panel.Children.Add(project);
        panel.Children.Add(Heading("HostLicenses"));
        var files = Directory.Exists(licenses) ? Directory.EnumerateFiles(licenses).Select(Path.GetFileName).Order().ToArray() : [];
        var select = new ComboBox { ItemsSource = files };
        var contents = new TextBlock { TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
        select.SelectionChanged += (_, _) =>
        {
            if (select.SelectedItem is string file) contents.Text = File.ReadAllText(Path.Combine(licenses, file));
        };
        panel.Children.Add(select);
        panel.Children.Add(contents);
        select.SelectedItem = files.Contains("NOTICE") ? "NOTICE" : files.FirstOrDefault();
        return panel;

        StackPanel LinkRow(string key, params (string Label, string Url)[] links)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var title = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
            Localize(key, text => title.Text = text);
            row.Children.Add(title);
            foreach (var (label, url) in links)
                row.Children.Add(new HyperlinkButton { Content = label, NavigateUri = new Uri(url) });
            return row;
        }
    }

    internal Func<IDisposable?>? BeginRecording { private get; set; }
    private IDisposable? recording;

    internal bool SetRecording(bool active)
    {
        try
        {
            if (active) recording ??= BeginRecording?.Invoke();
            else { recording?.Dispose(); recording = null; }
            return true;
        }
        catch (Exception error) { Report(error.Message); return false; }
    }

    internal string Text(string key) => presentation.Text(key);

    internal TextBlock Heading(string key)
    {
        var title = new TextBlock { Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] };
        Localize(key, text => title.Text = text);
        return title;
    }

    private ComboBox Choice(string key, string[] options, int index)
    {
        var combo = new ComboBox { MinWidth = 200 };
        Localize(key, text => combo.Header = text);
        foreach (var option in options)
        {
            var item = new ComboBoxItem();
            Localize(option, text => item.Content = text);
            combo.Items.Add(item);
        }
        combo.SelectedIndex = index;
        return combo;
    }

    internal void Localize(string key, Action<string> set)
    {
        void Refresh() => set(presentation.Text(key));
        translations.Add(Refresh);
        Refresh();
    }

    private void RefreshText()
    {
        Title = presentation.Text("SettingsTitle");
        foreach (var refresh in translations) refresh();
    }
}
