using System.Windows;

namespace YequToolCollection.Contracts;

public interface IUtilityModule : IAsyncDisposable
{
    string Id { get; }
    string DisplayName { get; }
    Task InitializeAsync(ModuleContext context, CancellationToken cancellationToken);
    Task StartAsync(CancellationToken cancellationToken);
    Task ActivateAsync(string command, CancellationToken cancellationToken);
    Task StopAsync(CancellationToken cancellationToken);
}

public sealed record ModuleContext(string ProfileDirectory, IThemeService Theme,
    ILocalizationService Localization, IHotkeyService Hotkeys, IKeyboardArbitrator Keyboard,
    IForegroundTargetService Foreground, IWindowManager Windows, ISettingsNavigator Settings,
    IHostLifecycle Host, IClipboardNotifications ClipboardNotifications);

public sealed record ModuleCommand(string ModuleId, string Command);
public sealed record SettingsSectionDescriptor(string Id, string Title, Func<FrameworkElement> CreateView,
    Func<CancellationToken, Task>? ApplyAsync = null)
{
    public string? TitleResourceKey { get; init; }
}

public interface ISettingsPageProvider
{
    IEnumerable<SettingsSectionDescriptor> GetSettingsPages();
}

public sealed record TrayAction(string Label, ModuleCommand Command, bool Enabled = true, bool Checked = false);
public interface ITrayMenuContribution
{
    IEnumerable<TrayAction> GetTrayActions();
}
