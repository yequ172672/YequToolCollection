using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.Windows.ApplicationModel.Resources;

namespace YequToolCollection.UI;

public enum ThemeMode { System, Light, Dark }

public sealed class Presentation
{
    private readonly ResourceManager resources;
    private ResourceContext context;

    public Presentation(string priPath)
    {
        resources = new(priPath);
        context = resources.CreateResourceContext();
        Apply(ThemeMode.System, null);
    }

    public ThemeMode Mode { get; private set; }
    public string Language { get; private set; } = "";
    public event Action? LanguageChanged;
    public event Action? ThemeChanged;

    public void Apply(ThemeMode mode, string? language)
    {
        if (Mode != mode)
        {
            Mode = mode;
            ThemeChanged?.Invoke();
        }

        var next = language is "en" or "zh" or "tw" ? language : ResolveLanguage(CultureInfo.CurrentUICulture.Name);
        if (next == Language) return;
        var updated = resources.CreateResourceContext();
        updated.QualifierValues["Language"] = LanguageTag(next);
        context = updated;
        Language = next;
        LanguageChanged?.Invoke();
    }

    public static string ResolveLanguage(string cultureName)
    {
        var parts = cultureName.ToLowerInvariant().Split('-');
        if (parts[0] != "zh") return "en";
        return parts.Any(part => part is "hant" or "tw" or "mo" or "hk") ? "tw" : "zh";
    }

    public static string LanguageTag(string key) => key switch
    {
        "zh" => "zh-CN",
        "tw" => "zh-TW",
        _ => "en-US"
    };

    public string Text(string key) => resources.MainResourceMap.TryGetValue($"Resources/{key}", context)?.ValueAsString ?? key;

    public void ApplyTo(FrameworkElement root)
    {
        root.RequestedTheme = Mode switch
        {
            ThemeMode.Light => ElementTheme.Light,
            ThemeMode.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default
        };
        root.Language = LanguageTag(Language);
    }
}
