using System.Windows;
using System.Windows.Input;
using WpfApplication = System.Windows.Application;

namespace YequToolCollection.Features.StartMenu.Windowing;

public enum TileStartMessageKind
{
    Information,
    Warning,
    Error,
    Question,
}

public partial class TileStartMessageDialog : YequToolCollection.UI.ShellWindow
{
    private TileStartMessageDialog(
        Window? owner,
        string title,
        string message,
        TileStartMessageKind kind,
        string? primaryText,
        string? secondaryText)
    {
        InitializeComponent();
        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;
        ApplyKind(kind);

        owner ??= ResolveActiveOwner();
        if (owner is not null) StartMenuPresentation.AttachToOwner(this, owner);
        if (primaryText is not null)
            PrimaryButton.Content = primaryText;
        else if (TryFindResource("StartMenu.OK") is string)
            PrimaryButton.SetResourceReference(System.Windows.Controls.Button.ContentProperty, "StartMenu.OK");
        else
            PrimaryButton.Content = "OK";
        if (secondaryText is not null)
            SecondaryButton.Content = secondaryText;
        else
            SecondaryButton.Visibility = Visibility.Collapsed;

        if (owner is { IsLoaded: true, IsVisible: true })
        {
            Owner = owner;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }
    }

    public static void Show(
        Window? owner,
        string title,
        string message,
        TileStartMessageKind kind = TileStartMessageKind.Information,
        string? primaryText = null)
    {
        _ = new TileStartMessageDialog(owner, title, message, kind, primaryText, secondaryText: null).ShowDialog();
    }

    public static bool Confirm(
        Window? owner,
        string title,
        string message,
        TileStartMessageKind kind = TileStartMessageKind.Question,
        string? primaryText = null,
        string? secondaryText = null)
    {
        return new TileStartMessageDialog(owner, title, message, kind,
            primaryText ?? (owner is null ? "Continue" : StartMenuPresentation.Text(owner, "Continue", "Continue")),
            secondaryText ?? (owner is null ? "Cancel" : StartMenuPresentation.Text(owner, "Cancel", "Cancel"))).ShowDialog() == true;
    }

    private static Window? ResolveActiveOwner()
    {
        if (WpfApplication.Current is not { } application)
        {
            return null;
        }

        return application.Windows.OfType<Window>().FirstOrDefault(window => window.IsActive)
               ?? (application.MainWindow?.IsVisible == true ? application.MainWindow : null);
    }

    private void ApplyKind(TileStartMessageKind kind)
    {
        KindIcon.Text = kind switch
        {
            TileStartMessageKind.Warning => "\uE7BA",
            TileStartMessageKind.Error => "\uEA39",
            TileStartMessageKind.Question => "\uE897",
            _ => "\uE946",
        };
        KindIcon.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty,
            kind is TileStartMessageKind.Warning or TileStartMessageKind.Error ? "Warning" : "Accent");
    }

    private void PrimaryButton_Click(object sender, RoutedEventArgs e) => DialogResult = true;

    private void SecondaryButton_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
        {
            DragMove();
        }
    }
}
