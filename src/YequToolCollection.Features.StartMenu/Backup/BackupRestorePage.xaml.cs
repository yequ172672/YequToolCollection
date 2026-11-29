using System.Windows;
using System.Windows.Controls;
using YequToolCollection.Features.StartMenu.Windowing;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace YequToolCollection.Features.StartMenu.Backup;

public partial class BackupRestorePage : System.Windows.Controls.UserControl
{
    private readonly StartMenuModule module;
    private readonly StartMenuPresentation presentation;
    private readonly TileStartBackupService service;

    internal BackupRestorePage(StartMenuModule module, StartMenuPresentation presentation, TileStartBackupService service)
    {
        this.module = module;
        this.presentation = presentation;
        this.service = service;
        InitializeComponent();
        presentation.AttachPage(this, "BackupTitle");
    }

    private async void QuickBackup_Click(object sender, RoutedEventArgs args) => await CreateAsync(BackupComponents.Default);
    private async void CustomBackup_Click(object sender, RoutedEventArgs args) => await CreateAsync(Selection());
    private async void QuickRestore_Click(object sender, RoutedEventArgs args) => await RestoreAsync(BackupComponents.All);
    private async void CustomRestore_Click(object sender, RoutedEventArgs args) => await RestoreAsync(Selection());

    private async Task CreateAsync(BackupComponents components)
    {
        if (components == BackupComponents.None)
        {
            SetStatus("SelectComponents");
            return;
        }

        var dialog = new SaveFileDialog
        {
            Title = presentation.Text("CreateBackup"),
            Filter = presentation.Text("BackupFilter"),
            DefaultExt = ".tilestartbackup",
            FileName = $"TileStart-backup-{DateTime.Now:yyyyMMdd-HHmm}.tilestartbackup",
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;

        await RunAsync("BackingUp", "BackupSucceeded", "BackupFailed",
            async () =>
            {
                await module.CreateBackupAsync(service, dialog.FileName, components);
                return true;
            });
    }

    private async Task RestoreAsync(BackupComponents components)
    {
        if (components == BackupComponents.None)
        {
            SetStatus("SelectComponents");
            return;
        }

        var owner = Window.GetWindow(this);
        var dialog = new OpenFileDialog
        {
            Title = presentation.Text("RestoreBackup"),
            Filter = presentation.Text("BackupFilter"),
        };
        if (dialog.ShowDialog(owner) != true) return;

        await RunAsync("Restoring", "RestoreSucceeded", "RestoreFailed", async () =>
        {
            var archive = await Task.Run(() => service.Inspect(dialog.FileName));
            var selected = components & archive.Components;
            if (selected == BackupComponents.None)
            {
                SetStatus("NoMatchingComponents");
                return false;
            }

            var prompt = string.Format(presentation.Text("RestorePrompt"), archive.CreatedAt.ToLocalTime());
            if (!TileStartMessageDialog.Confirm(owner, presentation.Text("RestoreBackup"), prompt,
                TileStartMessageKind.Warning, presentation.Text("Restore"), presentation.Text("Cancel"))) 
            {
                Status.Text = string.Empty;
                return false;
            }

            await module.RestoreAsync(service, new(dialog.FileName, selected));
            return true;
        });
    }

    private async Task RunAsync(string pending, string completed, string failed, Func<Task<bool>> action)
    {
        Actions.IsEnabled = false;
        SetStatus(pending);
        try
        {
            if (await action()) SetStatus(completed);
        }
        catch (Exception exception)
        {
            Status.Text = presentation.Text(failed) + " " + presentation.DescribeError(exception);
        }
        finally { Actions.IsEnabled = true; }
    }

    private void SetStatus(string key) => Status.SetResourceReference(TextBlock.TextProperty, "StartMenu." + key);

    private BackupComponents Selection() =>
        Selected(LayoutBox, BackupComponents.Layout) |
        Selected(CustomAppsBox, BackupComponents.CustomApplications) |
        Selected(VisibilityBox, BackupComponents.ApplicationVisibility) |
        Selected(PreferencesBox, BackupComponents.Preferences) |
        Selected(ManagedIconsBox, BackupComponents.ManagedIcons) |
        Selected(ExternalVisualsBox, BackupComponents.ExternalVisuals) |
        Selected(TaskbarShortcutsBox, BackupComponents.TaskbarShortcuts);

    private static BackupComponents Selected(System.Windows.Controls.CheckBox checkBox, BackupComponents component) =>
        checkBox.IsChecked == true ? component : BackupComponents.None;
}