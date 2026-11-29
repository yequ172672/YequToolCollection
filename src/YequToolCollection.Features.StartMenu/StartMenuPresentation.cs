using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using YequToolCollection.Features.StartMenu.Windowing;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using System.Windows.Threading;
using YequToolCollection.Contracts;
using YequToolCollection.UI;

namespace YequToolCollection.Features.StartMenu;

internal sealed class StartMenuPresentation : IDisposable
{
    private readonly IThemeService theme;
    private readonly ILocalizationService localization;
    private readonly IForegroundTargetService foreground;
    private readonly Dispatcher dispatcher;
    private readonly ResourceDictionary strings = new();

    private static readonly DependencyProperty PresentationProperty = DependencyProperty.RegisterAttached(
        "Presentation", typeof(StartMenuPresentation), typeof(StartMenuPresentation),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.Inherits));

    public StartMenuPresentation(ModuleContext context, Dispatcher dispatcher)
    {
        theme = context.Theme;
        localization = context.Localization;
        foreground = context.Foreground;
        this.dispatcher = dispatcher;
        RefreshLanguage();
        localization.LanguageChanged += RefreshLanguage;
        theme.ThemeChanged += RefreshTileBrushes;
        RefreshTileBrushes();
    }

    public string Text(string key) => strings["StartMenu." + key] as string ?? key;

    public void Attach(FrameworkElement element)
    {
        element.SetValue(PresentationProperty, this);
        element.Resources.MergedDictionaries.Add(strings);
        if (element is ShellWindow window)
        {
            window.UsePresentation(theme);
            if (window is not MainWindow) window.Loaded += DialogLoaded;
        }
    }

    public void AttachPage(UserControl page, string title)
    {
        Attach(page);
        void BindHeader()
        {
            if (LogicalTreeHelper.GetParent(page) is TabItem tab)
            {
                if (!tab.Resources.MergedDictionaries.Contains(strings))
                    tab.Resources.MergedDictionaries.Add(strings);
                tab.SetResourceReference(HeaderedContentControl.HeaderProperty, "StartMenu." + title);
            }
        }
        page.Loaded += (_, _) => BindHeader();
        page.Dispatcher.InvokeAsync(BindHeader, DispatcherPriority.Loaded);
    }

    private static void DialogLoaded(object sender, RoutedEventArgs args)
    {
        if (sender is Window window && ReferenceEquals(args.OriginalSource, window))
        {
            DialogWindowManager.Attach(window);
            DialogWindowMotion.Open(window);
        }
    }

    public static void AttachToOwner(Window dialog, FrameworkElement owner)
    {
        if (owner.GetValue(PresentationProperty) is StartMenuPresentation presentation)
            presentation.Attach(dialog);
    }

    public static void TrackEditors(FrameworkElement owner, params FrameworkElement[] editors)
    {
        foreach (var editor in editors)
        {
            IDisposable? registration = null;
            void Register()
            {
                if (owner.GetValue(PresentationProperty) is StartMenuPresentation presentation)
                    registration ??= presentation.foreground.RegisterInternalEditable(editor);
            }

            editor.Loaded += (_, _) => Register();
            editor.Unloaded += (_, _) =>
            {
                registration?.Dispose();
                registration = null;
            };
            if (editor.IsLoaded) Register();
        }
    }

    public static string Text(FrameworkElement owner, string key, string? fallback = null) =>
        (owner.GetValue(PresentationProperty) as StartMenuPresentation)?.Text(key) ?? fallback ?? key;

    private sealed record ErrorText(string Key, object[] Arguments);

    public static Exception WithMessage(Exception exception, string key, params object[] arguments)
    {
        exception.Data[typeof(ErrorText)] = new ErrorText(key, arguments);
        return exception;
    }

    public string DescribeError(Exception exception) =>
        exception.Data[typeof(ErrorText)] is ErrorText error
            ? string.Format(Text(error.Key), error.Arguments)
            : exception.Message;

    public static string DescribeError(FrameworkElement owner, Exception exception) =>
        (owner.GetValue(PresentationProperty) as StartMenuPresentation)?.DescribeError(exception) ?? exception.Message;

    private void RefreshLanguage()
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(RefreshLanguage);
            return;
        }

        var code = localization.Language is "zh" or "tw" ? localization.Language : "en";
        var path = $"/YequToolCollection.Features.StartMenu;component/Localization/{code}.xaml";
        var replacement = new ResourceDictionary { Source = new Uri(path, UriKind.Relative) };
        if (strings.MergedDictionaries.Count == 0)
            strings.MergedDictionaries.Add(replacement);
        else
            strings.MergedDictionaries[0] = replacement;
    }

    private void RefreshTileBrushes()
    {
        if (!dispatcher.CheckAccess())
        {
            dispatcher.InvokeAsync(RefreshTileBrushes);
            return;
        }

        if (System.Windows.Application.Current?.TryFindResource("Inset") is SolidColorBrush background &&
            System.Windows.Application.Current.TryFindResource("Ink") is SolidColorBrush foreground)
            TileItem.SetThemeDefaultBackgroundColor(background.Color.ToString(), background.Opacity, foreground);
    }

    public void Dispose()
    {
        localization.LanguageChanged -= RefreshLanguage;
        theme.ThemeChanged -= RefreshTileBrushes;
    }
}