using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using YequToolCollection.UI;

namespace YequToolCollection.UIHost;

internal sealed class WindowManager(Presentation presentation)
{
    private readonly Dictionary<string, Window> windows = new(StringComparer.OrdinalIgnoreCase);

    public T Show<T>(string id, Func<T> create) where T : Window
    {
        if (!windows.TryGetValue(id, out var window))
        {
            window = create();
            windows.Add(id, window);
            var root = window.Content as FrameworkElement;
            void Refresh() { if (root != null) presentation.ApplyTo(root); }
            presentation.ThemeChanged += Refresh;
            presentation.LanguageChanged += Refresh;
            Refresh();
            window.Closed += (_, _) =>
            {
                windows.Remove(id);
                presentation.ThemeChanged -= Refresh;
                presentation.LanguageChanged -= Refresh;
            };
        }
        if (window.AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } presenter)
            presenter.Restore();
        window.Activate();
        return (T)window;
    }

    public void CloseAll()
    {
        foreach (var window in windows.Values.ToArray()) window.Close();
    }
}
