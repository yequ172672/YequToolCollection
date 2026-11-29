using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using YequToolCollection.Contracts;
using ThemeMode = YequToolCollection.Contracts.ThemeMode;

namespace YequToolCollection.UI;

public sealed class ThemeAndLocalizationService : IThemeService, ILocalizationService, IDisposable
{
    private readonly ResourceDictionary root;
    private ResourceDictionary palette = new(), strings = new();
    private readonly ResourceDictionary controls;
    private readonly Func<(bool HighContrast, bool Dark)> readSystem;
    private readonly Dispatcher dispatcher = Dispatcher.CurrentDispatcher;
    private string? paletteName;
    private bool disposed;
    public ThemeMode Mode { get; private set; }
    public bool HighContrast => paletteName == "Contrast";
    public bool IsDark => paletteName == "Dark";
    public string Language { get; private set; } = "";
    public event Action? ThemeChanged;
    public event Action? LanguageChanged;

    public ThemeAndLocalizationService(ResourceDictionary root,
        Func<(bool HighContrast, bool Dark)>? readSystem = null)
    {
        this.root = root;
        this.readSystem = readSystem ?? (() => (SystemParameters.HighContrast, Personalization("AppsUseLightTheme") is 0));
        root.MergedDictionaries.Add(palette);
        root.MergedDictionaries.Add(strings);
        controls = new ResourceDictionary { Source = UriFor("Controls") };
        root.MergedDictionaries.Add(controls);
        Apply(ThemeMode.System, null);
        SystemEvents.UserPreferenceChanged += PreferencesChanged;
        SystemParameters.StaticPropertyChanged += ParametersChanged;
    }

    internal static object? Personalization(string name)
    {
        using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
        return key?.GetValue(name);
    }

    private static Uri UriFor(string name) =>
        new($"/YequToolCollection.UI;component/Resources/{name}.xaml", UriKind.Relative);

    private void Swap(ref ResourceDictionary current, string name)
    {
        var replacement = new ResourceDictionary { Source = UriFor(name) };
        var dictionaries = root.MergedDictionaries;
        dictionaries[dictionaries.IndexOf(current)] = replacement;
        current = replacement;
    }

    public static string ResolveLanguage(string cultureName)
    {
        var code = cultureName.ToLowerInvariant().Split('-');
        if (code[0] != "zh") return "en";
        return code.Any(part => part is "hant" or "tw" or "mo" or "hk") ? "tw" : "zh";
    }

    public void Apply(ThemeMode mode, string? language)
    {
        dispatcher.VerifyAccess();
        ObjectDisposedException.ThrowIf(disposed, this);
        Mode = mode;
        RefreshPalette(false);
        var next = language is "en" or "zh" or "tw" ? language : ResolveLanguage(CultureInfo.CurrentUICulture.Name);
        if (next == Language) return;
        Swap(ref strings, next);
        Language = next;
        LanguageChanged?.Invoke();
    }

    private void RefreshPalette(bool systemChanged)
    {
        var system = readSystem();
        var next = system.HighContrast ? "Contrast" :
            Mode == ThemeMode.Dark || Mode == ThemeMode.System && system.Dark ? "Dark" : "Light";
        if (next != paletteName)
        {
            Swap(ref palette, next);
            paletteName = next;
        }
        else if (!systemChanged) return;
        ThemeChanged?.Invoke();
    }

    public string Text(string key) => root[key] as string ?? key;

    private void PreferencesChanged(object sender, UserPreferenceChangedEventArgs e) => QueueRefresh();
    private void ParametersChanged(object? sender, PropertyChangedEventArgs e) => QueueRefresh();
    private void QueueRefresh() => dispatcher.InvokeAsync(() => { if (!disposed) RefreshPalette(true); });

    public void Dispose()
    {
        disposed = true;
        SystemEvents.UserPreferenceChanged -= PreferencesChanged;
        SystemParameters.StaticPropertyChanged -= ParametersChanged;
        root.MergedDictionaries.Remove(controls);
        root.MergedDictionaries.Remove(strings);
        root.MergedDictionaries.Remove(palette);
    }
}
