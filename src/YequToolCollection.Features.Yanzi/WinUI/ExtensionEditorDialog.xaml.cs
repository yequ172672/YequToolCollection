using System.Diagnostics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using YequToolCollection.Features.Yanzi.Extensions;

namespace YequToolCollection.Features.Yanzi.WinUI;

public sealed partial class ExtensionEditorDialog : ContentDialog
{
    private readonly YanziText text;
    private readonly ExtensionImporter importer;
    private readonly Func<Task<ExtensionCatalogSnapshot>> refresh;
    private readonly nint owner;
    private readonly CancellationToken token;
    private Action? showStatus;
    private int catalogErrorCount;
    private bool busy;
    private string savedJson = "";

    internal ExtensionEditorDialog(YanziText text, ExtensionImporter importer, ExtensionCatalogSnapshot catalog,
        Func<Task<ExtensionCatalogSnapshot>> refresh, nint owner, CancellationToken token)
    {
        (this.text, this.importer, this.refresh, this.owner, this.token) = (text, importer, refresh, owner, token);
        InitializeComponent();
        PrimaryButtonClick += SaveClicked;
        Closing += (_, args) => args.Cancel = busy && !token.IsCancellationRequested;
        SetCatalog(catalog);
        text.Attach(this, Localize);
    }

    private void Localize()
    {
        Title = text["YanziExtensions"];
        PrimaryButtonText = text.Text("Save");
        CloseButtonText = text.Text("Close");
        Installed.Header = text.Text("InstalledExtension");
        Installed.PlaceholderText = text.Text("SelectExtension");
        NewButton.Content = text.Text("NewJson");
        ImportButton.Content = text.Text("ImportFolder");
        DeleteButton.Content = ConfirmDelete.Content = text.Text("Delete");
        ManifestText.Header = text.Text("Manifest");
        DeleteOpening(DeleteFlyout, null);
        RefreshButtons();
        RefreshStatus();
    }

    private void SetCatalog(ExtensionCatalogSnapshot catalog, LocalExtension? selected = null)
    {
        Installed.ItemsSource = catalog.Extensions;
        Installed.SelectedItem = catalog.Extensions.FirstOrDefault(item => item.Manifest.Id == selected?.Manifest.Id);
        catalogErrorCount = catalog.Errors.Count;
        foreach (var error in catalog.Errors)
            Trace.TraceWarning(error);
        Report(null);
    }

    private void InstalledChanged(object sender, SelectionChangedEventArgs e)
    {
        ManifestText.Text = (Installed.SelectedItem as LocalExtension)?.Manifest.ToJson() ?? "";
        savedJson = ManifestText.Text;
        RefreshButtons();
    }

    private void ManifestChanged(object sender, TextChangedEventArgs e) => RefreshButtons();

    private void RefreshButtons()
    {
        if (ToggleButton is null || ManifestText is null)
            return;
        var extension = Installed.SelectedItem as LocalExtension;
        ToggleButton.Content = text.Text(extension?.Manifest.Enabled == true ? "Disable" : "Enable");
        ToggleButton.IsEnabled = !busy && extension is not null && ManifestText.Text == savedJson;
        DeleteButton.IsEnabled = !busy && extension is not null;
        NewButton.IsEnabled = ImportButton.IsEnabled = Installed.IsEnabled = !busy;
        ManifestText.IsReadOnly = busy;
        IsPrimaryButtonEnabled = !busy && !string.IsNullOrWhiteSpace(ManifestText.Text);
    }

    private void NewClicked(object sender, RoutedEventArgs e)
    {
        Installed.SelectedIndex = -1;
        ManifestText.Text = "";
        ManifestText.Focus(FocusState.Programmatic);
    }

    private async void SaveClicked(ContentDialog sender, ContentDialogButtonClickEventArgs e)
    {
        e.Cancel = true;
        var deferral = e.GetDeferral();
        try
        {
            await EditAsync(async () => Installed.SelectedItem is LocalExtension extension
                ? await importer.UpdateManifestAsync(extension.Manifest.Id, ManifestText.Text, token)
                : await importer.ImportJsonAsync(ManifestText.Text, token));
        }
        finally { deferral.Complete(); }
    }

    private async void ImportFolderClicked(object sender, RoutedEventArgs e) => await EditAsync(async () =>
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, owner);
        var directory = await picker.PickSingleFolderAsync();
        return directory is null ? null : await importer.ImportDirectoryAsync(directory.Path, token);
    });

    private async void ToggleClicked(object sender, RoutedEventArgs e)
    {
        if (Installed.SelectedItem is LocalExtension extension)
            await EditAsync(() => ToggleAsync(extension));
    }

    private async Task<LocalExtension?> ToggleAsync(LocalExtension extension) =>
        await importer.SetEnabledAsync(extension.Manifest.Id, !extension.Manifest.Enabled, token);

    private void DeleteOpening(object? sender, object? e)
    {
        if (Installed.SelectedItem is LocalExtension extension)
            DeletePrompt.Text = text.Text("DeleteExtensionPrompt", extension.Manifest.Name);
    }

    private async void DeleteClicked(object sender, RoutedEventArgs e)
    {
        DeleteFlyout.Hide();
        if (Installed.SelectedItem is LocalExtension extension)
            await EditAsync(async () =>
            {
                await importer.DeleteAsync(extension.Manifest.Id, token);
                return null;
            }, deleting: true);
    }

    private async Task EditAsync(Func<Task<LocalExtension?>> edit, bool deleting = false)
    {
        if (busy)
            return;
        busy = true;
        RefreshButtons();
        try
        {
            var extension = await edit();
            if (extension is null && !deleting)
                return;
            SetCatalog(await refresh(), extension);
            if (extension is null)
                Report("ExtensionDeleted");
            else
                Report("ExtensionSaved", extension.Manifest.Name);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception exception)
        {
            Trace.TraceError(exception.ToString());
            Report("ExtensionFailed");
        }
        finally
        {
            busy = false;
            RefreshButtons();
        }
    }

    private void Report(string? key, params object[] args)
    {
        showStatus = key is null ? null : () => Status.Text = text.Text(key, args);
        RefreshStatus();
    }

    private void RefreshStatus()
    {
        Status.Text = "";
        showStatus?.Invoke();
        if (catalogErrorCount > 0)
        {
            if (Status.Text.Length > 0)
                Status.Text += Environment.NewLine;
            Status.Text += text.Text("CatalogErrors", catalogErrorCount);
        }
    }
}
