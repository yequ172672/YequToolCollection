using System.IO;

namespace YequToolCollection.Maintenance;

internal static class PayloadLayout
{
    internal const string Product = "YequToolCollection";
    internal const string Executable = Product + ".exe";
    internal const string Uninstaller = "Uninstall.exe";
    internal const string OwnerMarker = @".install\owner";
    internal const string LegacyMarker = ".yequ-install";

    internal static bool IsInstalled(string directory) =>
        File.Exists(Path.Combine(directory, OwnerMarker)) || File.Exists(Path.Combine(directory, LegacyMarker));

    internal static void Validate(string directory)
    {
        var files = Directory.EnumerateFiles(directory).Select(Path.GetFileName);
        if (!new HashSet<string?>(files, StringComparer.OrdinalIgnoreCase).SetEquals([Executable, Uninstaller]))
            throw new IOException("Install from the distribution directory produced by publish.ps1.");
        foreach (var relativePath in new[] { "UI/YequToolCollection.UIHost.exe", "UI/YequToolCollection.UIHost.pri",
            "UI/Screenshot/native/Screenshot.Native.dll", "Maintenance/YequToolCollection.Maintenance.exe",
            "StartMenu/native/TileStart.ShellHook.dll", "StartMenu/native/TileStart.Injector.exe", "Licenses/NOTICE" })
        {
            if (!File.Exists(Path.Combine(directory, relativePath)))
                throw new IOException($"The distribution is missing {relativePath}.");
        }
    }
}
