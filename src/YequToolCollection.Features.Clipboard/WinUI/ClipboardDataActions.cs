using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage.Pickers;
using WinRT.Interop;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Infrastructure;
using YequToolCollection.UI;

namespace YequToolCollection.Features.Clipboard.WinUI;

internal sealed class ClipboardDataActions(nint owner, FrameworkElement view, TierStorage profile,
    Presentation presentation, Func<Task> historyChanged, Func<string, bool> isProtectedDirectory)
{
    internal async Task<(string Destination, string? Backup)?> PickProfileChangeAsync(bool restore, CancellationToken token)
    {
        string label = restore ? "RestoreProfile" : "MoveProfile";
        string? backup = restore ? await PickFolderAsync("SelectBackup", token) : null;
        if (restore && backup is null) return null;
        if (await PickFolderAsync("SelectRestoreTarget", token) is not { } destination || view.XamlRoot is not { } root)
            return null;
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = Text(label),
            Content = new TextBlock
            {
                Text = Text(restore ? "RestoreProfileHint" : "MoveProfileHint") + "\n\n" + destination,
                TextWrapping = TextWrapping.Wrap
            },
            CloseButtonText = Text("Cancel"), PrimaryButtonText = Text(label), DefaultButton = ContentDialogButton.Close
        };
        return await dialog.ShowAsync().AsTask(token) == ContentDialogResult.Primary ? (destination, backup) : null;
    }

    internal async Task<(string Key, object[] Args)?> BackupAsync(CancellationToken token)
    {
        if (await PickFolderAsync("BackupProfile", token) is not { } folder) return null;
        if (isProtectedDirectory(folder)) throw new SettingsApplyException("TierConflict");
        await profile.BackupAsync(folder, token);
        return ("BackupComplete", []);
    }

    internal async Task<(string Key, object[] Args)?> ImportDittoAsync(CancellationToken token)
    {
        if (await PickFileAsync([".db", ".db3", ".dto"], token) is not { } path) return null;
        var report = await new DittoImporter(profile).ImportAsync(path, token);
        if (!token.IsCancellationRequested) await historyChanged();
        return ("DittoComplete", [report.Imported, report.Duplicates, report.Unsupported]);
    }

    internal async Task<(string Key, object[] Args)?> TransferAsync(bool import, CancellationToken token)
    {
        string? path = import ? await PickFileAsync([".tiezx"], token) : await PickFolderAsync("ExportTiezx", token);
        if (path == null || view.XamlRoot is not { } root) return null;
        if (!import && isProtectedDirectory(path)) throw new SettingsApplyException("TierConflict");
        token.ThrowIfCancellationRequested();
        var fileName = new TextBox { Header = Text("ArchiveFileName"), Text = $"Clipboard-{DateTime.Now:yyyyMMdd-HHmmss}.tiezx" };
        var password = new PasswordBox { Header = Text("Password") };
        var confirmation = new PasswordBox { Header = Text("RepeatPassword") };
        var acknowledge = new CheckBox { Content = Text("AcknowledgePlaintext") };
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap };
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(password);
        if (import)
        {
            panel.Children.Add(new TextBlock { Text = Text("ImportPlaintextHint"), TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(acknowledge);
        }
        else
        {
            panel.Children.Insert(0, fileName);
            panel.Children.Add(confirmation);
        }
        panel.Children.Add(error);
        string title = Text(import ? "ImportTiezx" : "ExportTiezx");
        var dialog = new ContentDialog
        {
            XamlRoot = root, Title = title, Content = panel, PrimaryButtonText = title,
            CloseButtonText = Text("Cancel"), DefaultButton = ContentDialogButton.Close
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string? key = ValidateTransfer(import, password.Password, confirmation.Password,
                acknowledge.IsChecked == true, fileName.Text);
            args.Cancel = key is not null;
            error.Text = key is null ? "" : Text(key);
        };

        try
        {
            if (await dialog.ShowAsync().AsTask(token) != ContentDialogResult.Primary) return null;
            if (!import)
            {
                string name = fileName.Text.Trim();
                if (!name.EndsWith(".tiezx", StringComparison.OrdinalIgnoreCase)) name += ".tiezx";
                path = Path.Combine(path, name);
            }
            var transfer = new TiezxTransfer(profile);
            var report = import ? await transfer.ImportAsync(path, password.Password, acknowledge.IsChecked == true, token)
                : await transfer.ExportAsync(path, password.Password, token);
            if (import && !token.IsCancellationRequested) await historyChanged();
            return ("TransferComplete", [report.Transferred, report.Excluded]);
        }
        finally
        {
            password.Password = "";
            confirmation.Password = "";
        }
    }

    private async Task<string?> PickFileAsync(IEnumerable<string> extensions, CancellationToken token)
    {
        var picker = new FileOpenPicker();
        foreach (string extension in extensions) picker.FileTypeFilter.Add(extension);
        InitializeWithWindow.Initialize(picker, owner);
        return await picker.PickSingleFileAsync().AsTask(token) is { Path.Length: > 0 } file ? file.Path : null;
    }

    private async Task<string?> PickFolderAsync(string label, CancellationToken token)
    {
        var picker = new FolderPicker { CommitButtonText = Text(label) };
        picker.FileTypeFilter.Add("*");
        InitializeWithWindow.Initialize(picker, owner);
        return await picker.PickSingleFolderAsync().AsTask(token) is { Path.Length: > 0 } folder ? folder.Path : null;
    }

    private static string? ValidateTransfer(bool import, string password, string confirmation, bool acknowledge, string fileName)
    {
        if (password.Length == 0) return "PasswordRequired";
        if (System.Text.Encoding.UTF8.GetByteCount(password) is < 12 or > 1024) return "TransferPasswordLength";
        if (import) return acknowledge ? null : "PlaintextConfirmationRequired";
        if (!string.Equals(password, confirmation, StringComparison.Ordinal)) return "PasswordMismatch";
        string name = fileName.Trim();
        return name is "" or "." or ".." || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ? "InvalidValue" : null;
    }

    private string Text(string key) => presentation.Text(key);
}
