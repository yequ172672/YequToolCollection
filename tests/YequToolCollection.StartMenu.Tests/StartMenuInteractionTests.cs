using YequToolCollection.Features.StartMenu.Windowing;

namespace YequToolCollection.StartMenu.Tests;

public sealed class StartMenuInteractionTests
{
    [Fact]
    public void SearchMatchesShortcutAndPackagedAppEvenWithCollapsedCatalogFolders()
    {
        var shortcut = AppEntry.Application("Local Editor", @"C:\Start Menu\LocalEditor.lnk", DateTime.MinValue);
        var packaged = AppEntry.Application("Packaged Calendar", @"shell:AppsFolder\Calendar!App", DateTime.MinValue);
        var catalog = AppEntry.FlattenApplications([AppEntry.Folder("Tools", [shortcut]), packaged]).ToArray();

        Assert.Same(shortcut, Assert.Single(StartMenuSearch.FindApps(catalog, [], "LocalEditor", "en")));
        Assert.Same(packaged, Assert.Single(StartMenuSearch.FindApps(catalog, [], "calendar", "zh")));
    }

    [Theory]
    [InlineData("Control Panel", "zh", "控制面板", "control.exe")]
    [InlineData("控制面板", "en", "Control Panel", "control.exe")]
    [InlineData("控制台", "en", "Control Panel", "control.exe")]
    [InlineData("Windows 设置", "en", "Windows Settings", "ms-settings:")]
    [InlineData("Task Manager", "zh", "任务管理器", "taskmgr.exe")]
    public void SearchMatchesBuiltInsInEitherLanguage(string query, string language, string name, string executable)
    {
        var result = Assert.Single(StartMenuSearch.FindApps([], [], query, language));
        Assert.Equal(name, result.Name);
        Assert.EndsWith(executable, result.LaunchTarget, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SearchDeduplicatesEquivalentLaunchersWithoutHidingAnAlternateLaunch()
    {
        var target = Path.Combine(Environment.SystemDirectory, "control.exe");
        var shortcut = AppEntry.Application("Windows Control", @"C:\Start Menu\Control Panel.lnk",
            DateTime.MinValue, catalogIdentity: "TARGET:" + target);
        var pinned = new TileItem { Name = "Control Panel", LaunchTarget = target };

        Assert.True(StartMenuSearch.MatchesTile(pinned, "control"));
        Assert.Empty(StartMenuSearch.FindApps([shortcut], [pinned], "control", "en"));
        Assert.True(StartMenuSearch.MatchesTile(pinned, "控制面板"));
        Assert.Empty(StartMenuSearch.FindApps([shortcut], [pinned], "控制面板", "en"));

        pinned.Arguments = "/name Microsoft.Mouse";
        Assert.Same(shortcut, Assert.Single(StartMenuSearch.FindApps([shortcut], [pinned], "control", "en")));
    }

    [Fact]
    public void SearchPrefersTheLocalizedControlPanelShortcutOverTheBuiltInFallback()
    {
        var shortcut = AppEntry.Application("控制面板", @"C:\Start Menu\Control Panel.lnk",
            DateTime.MinValue, appUserModelId: "Microsoft.Windows.ControlPanel",
            catalogIdentity: "AUMID:Microsoft.Windows.ControlPanel");

        Assert.Same(shortcut, Assert.Single(StartMenuSearch.FindApps([shortcut], [], "Control Panel", "en")));
        Assert.Same(shortcut, Assert.Single(StartMenuSearch.FindApps([shortcut], [], "控制面板", "en")));
    }

    [Fact]
    public void DismissalRequiresForegroundOwnershipAfterReveal()
    {
        var activation = new MenuActivation();
        activation.Begin();
        activation.ObserveActivation(foreground: true);
        Assert.Null(activation.QueueDismissal());

        activation.Reveal(foreground: false);
        Assert.Null(activation.QueueDismissal());
        activation.ObserveActivation(foreground: true);
        var request = Assert.IsType<long>(activation.QueueDismissal());

        Assert.False(activation.ShouldDismiss(request, true, true, false));
        Assert.False(activation.ShouldDismiss(request, true, false, true));
        Assert.True(activation.ShouldDismiss(request, true, false, false));
    }

    [Fact]
    public void DismissalQueuedByPreviousOpeningCannotCloseReopenedMenu()
    {
        var activation = new MenuActivation();
        activation.Begin();
        activation.Reveal(foreground: true);
        var request = Assert.IsType<long>(activation.QueueDismissal());
        activation.End();
        activation.Begin();
        activation.Reveal(foreground: true);

        Assert.False(activation.ShouldDismiss(request, true, false, false));
    }
}
