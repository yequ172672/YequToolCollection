using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using YequToolCollection.Features.StartMenu.Navigation;
using YequToolCollection.Features.StartMenu.Shell;
using YequToolCollection.Features.StartMenu.Applications;

namespace YequToolCollection.Features.StartMenu.WinUI;

public sealed partial class StartMenuWindow
{
    private Task<bool>? updateCheck;
    private DateTime checkedAt;
    private readonly Lazy<ImageSource?> accountPicture = new(UserAccountPictureLoader.Load);
    internal static readonly (string Name, string Glyph, string Target)[] NavigationItems =
    [
        ("User", "\uE77B", ""), ("Documents", "\uE8A5", "shell:Personal"),
        ("Downloads", "\uE896", "shell:Downloads"), ("Pictures", "\uE91B", "shell:My Pictures"),
        ("Music", "\uE8D6", "shell:My Music"), ("Videos", "\uE714", "shell:My Video"),
        ("FileExplorer", "\uE838", "shell:MyComputerFolder"), ("Network", "\uE968", "shell:NetworkPlacesFolder"),
        ("Settings", "\uE713", ""), ("Power", "\uE7E8", "")
    ];

    private void OpenIndex(object sender, RoutedEventArgs args) => AppZoom.IsZoomedInViewActive = false;

    private void ToggleRail(object sender, RoutedEventArgs args)
    {
        Rail.Width = Rail.Width == 48 ? 256 : 48;
        UpdateRailExpansion();
    }

    internal async Task VerifyRailExpansionAsync()
    {
        RailScroll.MaxHeight = 100;
        try
        {
            Root.UpdateLayout();
            var anchor = RailItems.Children.Last();
            RailScroll.ChangeView(null, RailScroll.ScrollableHeight, null, disableAnimation: true);
            for (int retry = 0; RailScroll.VerticalOffset == 0 && retry < 50; retry++)
                await Task.Delay(20);
            double offset = RailScroll.VerticalOffset;
            if (offset == 0) throw new InvalidOperationException("The Start Menu rail fixture did not scroll.");
            ToggleRail(RailToggle, new());
            Root.UpdateLayout();
            await Task.Delay(50);
            if (Math.Abs(RailScroll.VerticalOffset - offset) > 1 ||
                !ReferenceEquals(anchor, RailItems.Children.Last()))
                throw new InvalidOperationException("Expanding the Start Menu rail moved its scroll anchor.");
            ToggleRail(RailToggle, new());
        }
        finally { RailScroll.MaxHeight = double.PositiveInfinity; }
    }

    private void UpdateRailExpansion()
    {
        bool expanded = Rail.Width > 48;
        Rail.Background = expanded ? (Brush)Application.Current.Resources["LayerFillColorDefaultBrush"] : null;
        foreach (var button in RailItems.Children.OfType<Button>())
        {
            var row = (StackPanel)button.Content;
            row.Children[1].Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void RefreshRail()
    {
        var preferences = new NavigationPreferencesStore(session.DataRoot).Load();
        AutomationProperties.SetName(RailToggle, Text("Start"));
        RailItems.Children.Clear();
        foreach (var (name, glyph, target) in NavigationItems)
        {
            if (name != "Power" && !preferences.IsVisible("Show" + name)) continue;
            string title = name == "User" ? Environment.UserName : Text(name);
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14 };
            var icon = new Grid { Width = 48, Height = 48 };
            if (name == "User" && accountPicture.Value is { } picture)
                icon.Children.Add(new PersonPicture { ProfilePicture = picture, Width = 20, Height = 20 });
            else icon.Children.Add(new FontIcon { Glyph = glyph, FontSize = 16 });
            row.Children.Add(icon);
            row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            var button = new Button
            {
                Content = row, Height = 48, Padding = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch, Style = (Style)Application.Current.Resources["SubtleButtonStyle"]
            };
            ToolTipService.SetToolTip(button, title);
            AutomationProperties.SetName(button, title);
            if (name == "User") button.Flyout = AccountMenu();
            else if (name == "Settings") button.Click += OpenSettings;
            else if (name == "Power") ConfigurePower(button, icon);
            else button.Click += (_, _) => Launch(() => AppLauncher.LaunchShellTarget(title, target), title);
            RailItems.Children.Add(button);
        }
        UpdateRailExpansion();
    }

    private MenuFlyout AccountMenu()
    {
        var menu = new MenuFlyout();
        AddAction(menu, "AccountSettings", () => AppLauncher.LaunchShellTarget(Text("AccountSettings"), "ms-settings:yourinfo"));
        AddAction(menu, "Lock", LockWorkStation);
        AddAction(menu, "SignOut", () => AppLauncher.LaunchProcess(Text("SignOut"), "shutdown.exe", "/l"));
        return menu;
    }

    private async void ConfigurePower(Button button, Grid glyph)
    {
        var menu = new MenuFlyout();
        AddAction(menu, "Sleep", () => SetSuspendState(false, false, false));
        AddAction(menu, "ShutDown", () => AppLauncher.LaunchProcess(Text("ShutDown"), "shutdown.exe", "/s /t 0"));
        AddAction(menu, "Restart", () => AppLauncher.LaunchProcess(Text("Restart"), "shutdown.exe", "/r /t 0"));
        button.Flyout = menu;
        if (updateCheck == null || DateTime.UtcNow - checkedAt > TimeSpan.FromMinutes(5))
        {
            checkedAt = DateTime.UtcNow;
            updateCheck = Task.Run(WindowsUpdatePower.IsRestartRequired);
        }
        try
        {
            if (!await updateCheck) return;
            glyph.Children.Add(new InfoBadge { Width = 8, Height = 8, MinWidth = 8, MinHeight = 8,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 9, 10, 0) });
            AutomationProperties.SetName(button, Text("PowerWindowsUpdateRequiresARestart"));
            AddAction(menu, "UpdateAndShutDown", () => UpdatePower(false));
            AddAction(menu, "UpdateAndRestart", () => UpdatePower(true));
        }
        catch (Exception error) { Utilities.DiagnosticLog.Write(error.Message); }
    }

    private bool UpdatePower(bool restart) => WindowsUpdatePower.TryInstallUpdatesAndShutDown(restart)
        || AppLauncher.LaunchShellTarget(Text("WindowsUpdate"), "ms-settings:windowsupdate");

    private void AddAction(MenuFlyout menu, string key, Func<bool> action)
    {
        var item = new MenuFlyoutItem { Text = Text(key) };
        item.Click += (_, _) => Launch(action, item.Text);
        menu.Items.Add(item);
    }

    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool SetSuspendState([MarshalAs(UnmanagedType.U1)] bool hibernate,
        [MarshalAs(UnmanagedType.U1)] bool force, [MarshalAs(UnmanagedType.U1)] bool disableWake);
}
