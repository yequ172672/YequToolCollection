using System.Windows;
using YequToolCollection.Features.StartMenu.Themes;

namespace YequToolCollection.Features.StartMenu.Settings;

public partial class StartMenuSettingsPage : System.Windows.Controls.UserControl
{
    private readonly StartMenuModule module;
    private readonly StartMenuPresentation presentation;
    private bool originalTakeover;
    private AppThemeStyle originalStyle;

    internal StartMenuSettingsPage(StartMenuModule module, StartMenuPresentation presentation)
    {
        this.module = module;
        this.presentation = presentation;
        InitializeComponent();
        presentation.AttachPage(this, "Title");
        originalTakeover = module.TakeoverEnabled;
        TakeoverBox.IsChecked = originalTakeover;
        originalStyle = module.TileStyle;
        TileCorners.SelectedIndex = (int)originalStyle;
    }

    internal async Task ApplyAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var enabled = TakeoverBox.IsChecked == true;
        var style = (AppThemeStyle)TileCorners.SelectedIndex;
        await module.ApplySettingsAsync(enabled == originalTakeover ? null : enabled,
            style == originalStyle ? null : style);
        originalTakeover = module.TakeoverEnabled;
        originalStyle = module.TileStyle;
        TakeoverBox.IsChecked = originalTakeover;
        TileCorners.SelectedIndex = (int)originalStyle;
    }

    private async void Import_Click(object sender, RoutedEventArgs args)
    {
        ImportButton.IsEnabled = false;
        Status.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, "StartMenu.Importing");
        try
        {
            var result = await module.ImportPinsAsync(CancellationToken.None);
            Status.Text = string.Format(presentation.Text("ImportResult"), result.Added, result.Existing, result.Unavailable);
        }
        catch (Exception exception)
        {
            Status.Text = presentation.Text("ImportFailed") + " " + presentation.DescribeError(exception);
        }
        finally { ImportButton.IsEnabled = true; }
    }
}