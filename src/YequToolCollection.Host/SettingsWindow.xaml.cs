using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using YequToolCollection.Contracts;
using ThemeMode = YequToolCollection.Contracts.ThemeMode;
using YequToolCollection.UI;

namespace YequToolCollection.Host;

internal partial class SettingsWindow : ShellWindow
{
    private readonly Action<HostPreferences, StartupMode?> save;
    private static readonly GitHubUpdateChecker Updates = new(new HttpClient());
    private readonly CancellationTokenSource updateLifetime = new();
    private Uri? updateUrl;
    private StartupMode? originalStartup;
    private readonly List<SettingsSectionDescriptor> sections = [];
    private readonly string licenseDirectory = Path.Combine(AppContext.BaseDirectory, "Licenses");

    public SettingsWindow(ThemeAndLocalizationService presentation, HostPreferences prefs, Action<HostPreferences, StartupMode?> save,
        IEnumerable<ISettingsPageProvider> providers)
    {
        InitializeComponent();
        UsePresentation(presentation);
        this.save = save;
        CurrentVersion.Text = GitHubUpdateChecker.ProductName + " " + GitHubUpdateChecker.InstalledVersion;
        if (prefs.UpdateRepository is { } repository)
        {
            UpdateRepository.Text = repository.Owner + "/" + repository.Repository;
            UpdatePrereleases.IsChecked = repository.IncludePrereleases;
        }
        Closed += (_, _) => { updateLifetime.Cancel(); updateLifetime.Dispose(); };
        UpdateRepository.TextChanged += (_, _) => ResetUpdate();
        UpdatePrereleases.Checked += (_, _) => ResetUpdate();
        UpdatePrereleases.Unchecked += (_, _) => ResetUpdate();
        ThemeChoice.SelectedIndex = (int)prefs.Theme;
        try
        {
            originalStartup = Autostart.Read();
            StartupChoice.SelectedIndex = (int)originalStartup.Value;
        }
        catch (Exception ex)
        {
            StartupChoice.IsEnabled = false;
            Report(ex.Message);
        }
        LanguageChoice.SelectedIndex = prefs.Language switch { "en" => 1, "zh" => 2, "tw" => 3, _ => 0 };
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "general", "about" };
        foreach (var section in providers.SelectMany(p => p.GetSettingsPages()))
        {
            if (!ids.Add(section.Id)) throw new InvalidOperationException($"Duplicate settings section {section.Id}.");
            var tab = new TabItem { Tag = section.Id, Header = section.Title, Content = section.CreateView() };
            if (section.TitleResourceKey is { } key) tab.SetResourceReference(HeaderedContentControl.HeaderProperty, key);
            Pages.Items.Insert(Pages.Items.Count - 1, tab);
            sections.Add(section);
        }
        LicenseList.ItemsSource = Directory.GetFiles(licenseDirectory).Select(Path.GetFileName).Order().ToArray();
        LicenseList.SelectedItem = "NOTICE";
    }

    private void ResetUpdate()
    {
        updateUrl = null;
        OpenUpdate.Visibility = Visibility.Collapsed;
        UpdateStatus.Text = ReleaseVersion.Text = "";
    }

    private GitHubUpdateRepository? ReadUpdateRepository()
    {
        string value = UpdateRepository.Text.Trim();
        if (value.Length == 0) return null;
        string[] parts = value.Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException((string)FindResource("HostUpdateRepositoryInvalid"));
        return new(parts[0].Trim(), parts[1].Trim(), UpdatePrereleases.IsChecked == true);
    }

    private async void CheckUpdateClick(object sender, RoutedEventArgs args)
    {
        ResetUpdate();
        var token = updateLifetime.Token;
        CheckUpdate.IsEnabled = UpdateRepository.IsEnabled = UpdatePrereleases.IsEnabled = false;
        UpdateStatus.SetResourceReference(TextBlock.TextProperty, "HostUpdateChecking");
        try
        {
            var result = await Updates.CheckAsync(GitHubUpdateChecker.InstalledVersion, ReadUpdateRepository(), token);
            if (token.IsCancellationRequested) return;
            UpdateStatus.SetResourceReference(TextBlock.TextProperty, "HostUpdate" + result.Status);
            if (result.Status == UpdateCheckStatus.Available && result.Release is { } release)
            {
                updateUrl = release.Url;
                ReleaseVersion.Text = release.Tag;
                OpenUpdate.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ArgumentException) { UpdateStatus.SetResourceReference(TextBlock.TextProperty, "HostUpdateRepositoryInvalid"); }
        catch (Exception) { UpdateStatus.SetResourceReference(TextBlock.TextProperty, "HostUpdateFailed"); }
        finally { CheckUpdate.IsEnabled = UpdateRepository.IsEnabled = UpdatePrereleases.IsEnabled = true; }
    }

    private void OpenUpdateClick(object sender, RoutedEventArgs args)
    {
        if (updateUrl is null) return;
        try { Process.Start(new ProcessStartInfo(updateUrl.AbsoluteUri) { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception)
        {
            UpdateStatus.SetResourceReference(TextBlock.TextProperty, "HostUpdateFailed");
        }
    }

    private void ShowLicense(object sender, SelectionChangedEventArgs args)
    {
        if (LicenseList.SelectedItem is string file)
            LicenseText.Text = File.ReadAllText(Path.Combine(licenseDirectory, file));
    }

    public void SelectSection(string id) =>
        Pages.SelectedItem = Pages.Items.Cast<TabItem>().FirstOrDefault(page =>
            string.Equals((string)page.Tag, id, StringComparison.OrdinalIgnoreCase)) ?? Pages.Items[0];

    internal void Report(string message) => ErrorText.Text = message;
    private void CloseClick(object sender, RoutedEventArgs args) => Close();

    private async void ApplyClick(object sender, RoutedEventArgs args)
    {
        ApplyButton.IsEnabled = false;
        try
        {
            foreach (var section in sections)
                if (section.ApplyAsync != null) await section.ApplyAsync(CancellationToken.None);
            var language = ((ComboBoxItem)LanguageChoice.SelectedItem).Tag as string;
            var startup = StartupChoice.IsEnabled ? (StartupMode?)StartupChoice.SelectedIndex : null;
            save(new((ThemeMode)ThemeChoice.SelectedIndex, language, ReadUpdateRepository()), startup != originalStartup ? startup : null);
            originalStartup = startup;
            Report("");
        }
        catch (Exception ex) { Report(ex.Message); }
        finally { ApplyButton.IsEnabled = true; }
    }
}
