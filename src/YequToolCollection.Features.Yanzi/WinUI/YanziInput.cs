using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Features.Yanzi.Settings;

namespace YequToolCollection.Features.Yanzi.WinUI;

internal static class YanziInput
{
    internal const string LauncherId = "yanzi.open";
    internal const string PanelId = "yanzi.panel";

    internal static InputConfiguration Create(YanziSettings settings)
    {
        settings = settings.Normalize();
        List<HotkeyRegistration> hotkeys = [];
        if (settings.LauncherHotkeyEnabled && settings.LauncherHotkey.Length != 0)
            hotkeys.Add(Parse(LauncherId, settings.LauncherHotkey));
        if (settings.QuickPanelHotkeyEnabled && settings.QuickPanelHotkey.Length != 0)
            hotkeys.Add(Parse(PanelId, settings.QuickPanelHotkey));
        if (hotkeys.Count == 2 && hotkeys[0].Modifiers == hotkeys[1].Modifiers &&
            hotkeys[0].VirtualKey == hotkeys[1].VirtualKey)
            throw new ShortcutException("ShortcutConflict");

        return new(hotkeys, [], MouseHold: new(settings.RightHoldEnabled && settings.RightHoldOwner != "none",
            settings.RightHoldMilliseconds, settings.RightHoldDragThresholdPixels, settings.ExcludeFullscreen,
            settings.ExcludedProcesses));
    }

    private static HotkeyRegistration Parse(string id, string chord)
    {
        if (!HotkeyChord.TryParse(chord, out var modifiers, out var key))
            throw new ShortcutException("ShortcutHint");
        return new(id, (HotkeyModifiers)modifiers, key);
    }

    internal sealed class ShortcutException(string resourceKey) : Exception(resourceKey)
    {
        internal string ResourceKey => Message;
    }
}
