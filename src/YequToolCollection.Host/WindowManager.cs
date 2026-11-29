using System.Windows;
using YequToolCollection.Contracts;

namespace YequToolCollection.Host;

internal sealed class WindowManager : IWindowManager
{
    private readonly Dictionary<string, Window> windows = new(StringComparer.OrdinalIgnoreCase);

    public Window Show(string id, Func<Window> create)
    {
        if (!windows.TryGetValue(id, out var window))
        {
            window = create();
            windows.Add(id, window);
            window.Closed += (_, _) => windows.Remove(id);
        }
        if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
        window.Show();
        window.Activate();
        return window;
    }
}
