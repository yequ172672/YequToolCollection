using System.IO;

namespace YequToolCollection.Features.StartMenu.Applications;

internal static class StartMenuPaths
{
    internal static string ShortcutRoot { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), "YequToolCollection Start Menu Pins");
}

