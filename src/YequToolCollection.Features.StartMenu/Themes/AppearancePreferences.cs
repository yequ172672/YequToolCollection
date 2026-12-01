namespace YequToolCollection.Features.StartMenu.Themes;

public enum AppThemeStyle
{
    Windows10,
    Windows11,
}

public sealed class AppearancePreferences
{
    public AppThemeStyle ThemeStyle { get; set; } = AppThemeStyle.Windows11;
    public bool TakeoverEnabled { get; set; } = true;
    public bool ShowRecentlyAdded { get; set; } = true;
    public bool ShowRecentlyUsed { get; set; } = true;
}
