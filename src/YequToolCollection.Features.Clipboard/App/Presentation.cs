using YequToolCollection.Features.Clipboard.Core;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using YequToolCollection.Contracts;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class Presentation(IThemeService theme, ILocalizationService localization)
{
    public IThemeService Theme { get; } = theme;
    public event Action? Changed
    {
        add => localization.LanguageChanged += value;
        remove => localization.LanguageChanged -= value;
    }
    public event Action? ThemeChanged
    {
        add => Theme.ThemeChanged += value;
        remove => Theme.ThemeChanged -= value;
    }

    public static string WindowsLanguage => CultureInfo.CurrentUICulture.Name switch
    {
        var code when code.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase) ||
            code is "zh-TW" or "zh-HK" or "zh-MO" => "tw",
        var code when code.StartsWith("zh", StringComparison.OrdinalIgnoreCase) => "zh",
        _ => "en"
    };

    public static string Text(string key, string? fallback = null) =>
        Application.Current?.TryFindResource(key) as string ?? fallback ?? key;
}

public sealed record HistoryListLayout(bool Borders = true, bool SourceIcons = true,
    bool HideActions = false, bool ShowTime = true, double BodySize = 13, double TagSize = 11);

public sealed class ClipSourceIconConverter : IValueConverter
{
    private readonly Dictionary<string, ImageSource?> icons = new(StringComparer.OrdinalIgnoreCase);

    public object? Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        if (value is not string path || !System.IO.Path.IsPathFullyQualified(path))
            return null;
        if (icons.TryGetValue(path, out var cached))
            return cached;
        ImageSource? source = null;
        try
        {
            if (System.IO.File.Exists(path))
            {
                using var icon = System.Drawing.Icon.ExtractAssociatedIcon(path);
                if (icon is not null)
                {
                    source = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty,
                        System.Windows.Media.Imaging.BitmapSizeOptions.FromWidthAndHeight(16, 16));
                    source.Freeze();
                }
            }
        }
        catch (Exception error) when (error is ArgumentException or System.IO.IOException or System.ComponentModel.Win32Exception or
            UnauthorizedAccessException or System.Runtime.InteropServices.ExternalException) { }
        if (icons.Count >= 128)
            icons.Remove(icons.Keys.First());
        icons[path] = source;
        return source;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ClipTagColorConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values is [string name, IReadOnlyDictionary<string, Brush> colors] && colors.TryGetValue(name, out var brush)
            ? brush : DependencyProperty.UnsetValue;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class HalfWidthConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width && width > 0 ? width * 0.58 : double.PositiveInfinity;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class ClipPrivacyStateConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length != 3 || values[0] is not YequToolCollection.Features.Clipboard.Core.ClipboardEntry entry ||
            values[2] is not YequToolCollection.Features.Clipboard.Core.AppSettings settings)
            return parameter switch { "masked" => true, "toggle" => Visibility.Collapsed, _ => "" };

        bool sensitive = YequToolCollection.Features.Clipboard.Core.PrivacyMaskingPolicy.ShouldMask(entry, settings);
        bool masked = sensitive && (values[1] is not long id || id != entry.Id);
        return parameter switch
        {
            "toggle" => sensitive ? Visibility.Visible : Visibility.Collapsed,
            "note" => masked ? "" : entry.Note.Trim().ReplaceLineEndings(" "),
            "preview" when masked && entry.ContentType.IsText() =>
                YequToolCollection.Features.Clipboard.Core.PrivacyMaskingPolicy.FormatPreview(entry.Preview, entry.ContentType,
                    YequToolCollection.Features.Clipboard.Core.PrivacyMaskingOptions.FromSettings(settings)),
            "preview" when masked => Presentation.Text("Sensitive"),
            "preview" => entry.Preview,
            _ => masked
        };
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class QuickSlotConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length == 2 && values[0] is long id && values[1] is IReadOnlyDictionary<long, int> slots &&
        slots.TryGetValue(id, out int slot) ? slot.ToString(CultureInfo.InvariantCulture) : "";

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
