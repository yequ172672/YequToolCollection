using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Backup;
using YequToolCollection.Features.StartMenu.Themes;
using YequToolCollection.UI;

namespace YequToolCollection.Features.StartMenu.WinUI;

public sealed class StartMenuPages
{
    private readonly Window owner;
    private readonly Presentation presentation;
    private readonly AppearancePreferencesStore preferences;
    private readonly TileStartBackupService backup;
    private readonly SemaphoreSlim operations;
    private readonly StartMenuSession session;
    private readonly Func<Task> settingsChanged;
    private readonly List<Action> labels = [];
    private readonly ToggleSwitch takeover = new();
    private readonly ToggleSwitch showRecentlyAdded = new();
    private readonly ToggleSwitch showRecentlyUsed = new();
    private readonly ComboBox corners = new() { MinWidth = 220 };
    private readonly Dictionary<string, CheckBox> railChoices = [];
    private TextBlock? backupStatus;
    private string? statusKey;
    private object[] statusArguments = [];
    private StackPanel? settingsPage;
    private StackPanel? backupPage;
    private bool closed;

    public StartMenuPages(Window owner, Presentation presentation, StartMenuSession session, Func<Task> settingsChanged)
    {
        this.owner = owner;
        this.presentation = presentation;
        this.session = session;
        this.settingsChanged = settingsChanged;
        operations = session.Operations;
        var data = session.DataRoot;
        preferences = new(data);
        backup = new(data, StartMenuPaths.ShortcutRoot);
        presentation.LanguageChanged += RefreshLanguage;
        owner.Closed += (_, _) => { closed = true; presentation.LanguageChanged -= RefreshLanguage; };
    }

    public FrameworkElement CreateSettings()
    {
        if (settingsPage != null) return settingsPage;
        var panel = settingsPage = new StackPanel { Spacing = 14 };
        panel.Children.Add(Heading("Title"));
        Translate("EnableTakeover", text => takeover.Header = text);
        panel.Children.Add(takeover);
        var description = new TextBlock { TextWrapping = TextWrapping.Wrap };
        Translate("TakeoverDescription", text => description.Text = text);
        panel.Children.Add(description);
        Translate("ShowRecentlyAdded", text => showRecentlyAdded.Header = text);
        Translate("ShowRecentlyUsed", text => showRecentlyUsed.Header = text);
        panel.Children.Add(showRecentlyAdded);
        panel.Children.Add(showRecentlyUsed);
        var clearUsage = new Button();
        Translate("ClearRecentlyUsed", text => clearUsage.Content = text);
        panel.Children.Add(clearUsage);
        var usageStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(usageStatus);
        clearUsage.Click += (_, _) =>
        {
            try
            {
                session.ClearRecentlyUsed();
                usageStatus.Text = Text("RecentlyUsedCleared");
            }
            catch (Exception error)
            {
                usageStatus.Text = StartMenuErrors.Describe(error, Text);
            }
        };
        Translate("TileCorners", text => corners.Header = text);
        foreach (string key in new[] { "SquareCorners", "RoundedCorners" })
        {
            var item = new ComboBoxItem();
            Translate(key, text => item.Content = text);
            corners.Items.Add(item);
        }
        panel.Children.Add(corners);
        var railSettings = new StackPanel();
        var navigation = new Navigation.NavigationPreferencesStore(session.DataRoot).Load();
        foreach (var (name, _, _) in StartMenuWindow.NavigationItems.Where(item => item.Name != "Power"))
        {
            var key = "Show" + name;
            var choice = new CheckBox { IsChecked = navigation.IsVisible(key) };
            Translate(name, text => choice.Content = text);
            railChoices.Add(key, choice);
            railSettings.Children.Add(choice);
        }
        var rail = new Expander { Content = railSettings };
        Translate("Start", text => rail.Header = text);
        panel.Children.Add(rail);
        var import = new Button();
        Translate("ImportPins", text => import.Content = text);
        panel.Children.Add(import);
        var importStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(importStatus);
        import.Click += async (_, _) =>
        {
            import.IsEnabled = false;
            importStatus.Text = Text("Importing");
            try
            {
                var result = await session.ImportPinsAsync(CancellationToken.None);
                importStatus.Text = string.Format(Text("ImportResult"), result.Added, result.Existing, result.Unavailable);
            }
            catch (OperationCanceledException) when (closed) { }
            catch (Exception error) { importStatus.Text = Text("ImportFailed") + " " + StartMenuErrors.Describe(error, Text); }
            finally { if (!closed) import.IsEnabled = true; }
        };
        ReadAppearance();
        return panel;
    }

    public async Task ApplySettingsAsync(CancellationToken token)
    {
        if (closed || settingsPage == null) return;
        await operations.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            var navigation = new Navigation.NavigationPreferences();
            foreach (var (key, choice) in railChoices) navigation.SetVisible(key, choice.IsChecked == true);
            new Navigation.NavigationPreferencesStore(session.DataRoot).Save(navigation);
            preferences.Save(new AppearancePreferences
            {
                TakeoverEnabled = takeover.IsOn,
                ShowRecentlyAdded = showRecentlyAdded.IsOn,
                ShowRecentlyUsed = showRecentlyUsed.IsOn,
                ThemeStyle = corners.SelectedIndex == 0 ? AppThemeStyle.Windows10 : AppThemeStyle.Windows11
            });
            await settingsChanged();
            session.RefreshStyle();
        }
        finally { operations.Release(); }
    }

    public FrameworkElement CreateBackup()
    {
        if (backupPage != null) return backupPage;
        var panel = backupPage = new StackPanel { Spacing = 14 };
        panel.Children.Add(Heading("BackupTitle"));
        var quickActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        quickActions.Children.Add(ActionButton("CreateBackup", () => CreateAsync(BackupComponents.Default)));
        quickActions.Children.Add(ActionButton("RestoreBackup", () => RestoreAsync(BackupComponents.All)));
        panel.Children.Add(quickActions);
        var fields = new StackPanel { Spacing = 6 };
        var components = new Dictionary<BackupComponents, CheckBox>();
        foreach (var (component, key) in new (BackupComponents, string)[]
        {
            (BackupComponents.Layout, "BackupLayout"), (BackupComponents.CustomApplications, "BackupApps"),
            (BackupComponents.ApplicationVisibility, "BackupVisibility"), (BackupComponents.Preferences, "BackupPreferences"),
            (BackupComponents.ManagedIcons, "BackupIcons"), (BackupComponents.ExternalVisuals, "BackupVisuals"),
            (BackupComponents.TaskbarShortcuts, "BackupShortcuts")
        })
        {
            var check = new CheckBox { IsChecked = BackupComponents.Default.HasFlag(component) };
            Translate(key, text => check.Content = text);
            components.Add(component, check);
            fields.Children.Add(check);
        }
        BackupComponents Selection() => components.Where(pair => pair.Value.IsChecked == true)
            .Aggregate(BackupComponents.None, (value, pair) => value | pair.Key);
        var customActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        customActions.Children.Add(ActionButton("BackupSelected", () => CreateAsync(Selection())));
        customActions.Children.Add(ActionButton("RestoreSelected", () => RestoreAsync(Selection())));
        fields.Children.Add(customActions);
        var expander = new Expander { Content = fields, HorizontalAlignment = HorizontalAlignment.Stretch };
        Translate("CustomBackup", text => expander.Header = text);
        panel.Children.Add(expander);
        backupStatus = new TextBlock { TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(backupStatus);
        return panel;
    }

    private async Task CreateAsync(BackupComponents components)
    {
        if (components == BackupComponents.None) { SetStatus("SelectComponents"); return; }
        var picker = new FileSavePicker { SuggestedFileName = $"TileStart-backup-{DateTime.Now:yyyyMMdd-HHmm}" };
        picker.FileTypeChoices.Add(Text("BackupTitle"), [".tilestartbackup"]);
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
        if (await picker.PickSaveFileAsync() is not { } file || closed) return;
        SetStatus("BackingUp");
        await Task.Run(() => backup.Create(file.Path, components));
        SetStatus("BackupSucceeded");
    }

    private async Task RestoreAsync(BackupComponents components)
    {
        if (components == BackupComponents.None) { SetStatus("SelectComponents"); return; }
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add(".tilestartbackup");
        InitializeWithWindow.Initialize(picker, WindowNative.GetWindowHandle(owner));
        if (await picker.PickSingleFileAsync() is not { } file || closed) return;
        var archive = await Task.Run(() => backup.Inspect(file.Path));
        var selected = components & archive.Components;
        if (selected == BackupComponents.None) { SetStatus("NoMatchingComponents"); return; }
        if (closed || backupPage?.XamlRoot is not { } root) return;
        var confirm = new ContentDialog
        {
            XamlRoot = root,
            Title = Text("RestoreBackup"),
            Content = string.Format(Text("RestorePrompt"), archive.CreatedAt.ToLocalTime()),
            PrimaryButtonText = Text("Restore"),
            CloseButtonText = Text("Cancel"),
            DefaultButton = ContentDialogButton.Close
        };
        if (await confirm.ShowAsync() != ContentDialogResult.Primary || closed) return;
        SetStatus("Restoring");
        await Task.Run(() => backup.Restore(file.Path, selected));
        if (selected.HasFlag(BackupComponents.Preferences))
        {
            if (settingsPage != null) ReadAppearance();
            if (!closed) await settingsChanged();
        }
        session.ReloadAfterRestore();
        SetStatus("RestoreSucceeded");
    }

    private void ReadAppearance()
    {
        var saved = preferences.Load();
        var navigation = new Navigation.NavigationPreferencesStore(session.DataRoot).Load();
        foreach (var (key, choice) in railChoices) choice.IsChecked = navigation.IsVisible(key);
        takeover.IsOn = saved.TakeoverEnabled;
        showRecentlyAdded.IsOn = saved.ShowRecentlyAdded;
        showRecentlyUsed.IsOn = saved.ShowRecentlyUsed;
        corners.SelectedIndex = saved.ThemeStyle == AppThemeStyle.Windows10 ? 0 : 1;
    }

    private Button ActionButton(string key, Func<Task> action)
    {
        var button = new Button();
        Translate(key, text => button.Content = text);
        button.Click += async (_, _) =>
        {
            if (closed || !await operations.WaitAsync(0)) return;
            backupPage!.IsHitTestVisible = false;
            button.IsEnabled = false;
            try { await action(); }
            catch (Exception error)
            {
                SetStatus(key is "RestoreBackup" or "RestoreSelected" ? "RestoreFailed" : "BackupFailed",
                    StartMenuErrors.Describe(error, Text));
            }
            finally
            {
                button.IsEnabled = true;
                backupPage.IsHitTestVisible = true;
                operations.Release();
            }
        };
        return button;
    }

    private TextBlock Heading(string key)
    {
        var title = new TextBlock { Style = (Style)Application.Current.Resources["TitleTextBlockStyle"] };
        Translate(key, text => title.Text = text);
        return title;
    }

    private void SetStatus(string key, params object[] arguments)
    {
        statusKey = key;
        statusArguments = arguments;
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        if (backupStatus == null || statusKey == null) return;
        string text = Text(statusKey);
        backupStatus.Text = statusArguments.Length == 0 ? text : text + " " + statusArguments[0];
    }

    private string Text(string key) => presentation.Text("StartMenu_" + key);

    private void Translate(string key, Action<string> apply)
    {
        void Update() => apply(Text(key));
        labels.Add(Update);
        Update();
    }

    private void RefreshLanguage()
    {
        foreach (var update in labels) update();
        RefreshStatus();
    }
}
