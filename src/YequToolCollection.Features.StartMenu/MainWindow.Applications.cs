using System.Windows;
using Button = System.Windows.Controls.Button;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Shell;

namespace YequToolCollection.Features.StartMenu;

public partial class MainWindow
{
    public void HandleHostRequest(HostRequest request) =>
        _appController.HandleHostRequest(request);

    private void RecentExpandButton_Click(object sender, RoutedEventArgs e) =>
        _ = _tileWorkspaceController.ToggleRecentAppsAsync();

    private void AppButton_Click(object sender, RoutedEventArgs e)
    {
        if (Environment.TickCount64 < _suppressTileActivationUntil)
        {
            return;
        }

        if (sender is not Button { Tag: AppEntry app })
        {
            return;
        }

        _ = _appController.AppButtonClick(app);
    }
}