using YequToolCollection.Features.Yanzi.Menus;

namespace YequToolCollection.Features.Yanzi.Settings;

public sealed record YanziSettings
{
    public bool LauncherHotkeyEnabled { get; init; } = true;
    public string LauncherHotkey { get; init; } = "Alt+Space";
    public bool QuickPanelHotkeyEnabled { get; init; }
    public string QuickPanelHotkey { get; init; } = "Alt+Shift+Space";
    public bool RightHoldEnabled { get; init; } = true;
    public string RightHoldOwner { get; init; } = "radial";
    public int RightHoldMilliseconds { get; init; } = 350;
    public int RightHoldDragThresholdPixels { get; init; } = 8;
    public bool ExcludeFullscreen { get; init; } = true;
    public List<string> ExcludedProcesses { get; init; } = [];
    public List<string> LocalSearchRoots { get; init; } = DefaultSearchRoots();
    public bool UseEverything { get; init; }
    public string? SelectedRadialPageId { get; init; }
    public string? SelectedQuickPanelGlobalGroupId { get; init; }
    public string? SelectedQuickPanelContextGroupId { get; init; }
    public List<RadialPage> RadialPages { get; init; } = [];
    public List<QuickPanelGroup> QuickPanelGlobalGroups { get; init; } = [];
    public List<QuickPanelGroup> QuickPanelContextGroups { get; init; } = [];
    public List<string?>? QuickPanelSlots { get; init; }

    public YanziSettings Normalize()
    {
        var radial = (RadialPages ?? []).OfType<RadialPage>().Select(page => page.Normalize()).ToList();
        if (radial.Count == 0)
            radial.Add(new RadialPage().Normalize());

        var global = (QuickPanelGlobalGroups ?? []).OfType<QuickPanelGroup>().Select(group => group.Normalize()).ToList();
        if (global.Count == 0)
            global.Add(new QuickPanelGroup { Slots = QuickPanelSlots ?? [] }.Normalize());

        var context = (QuickPanelContextGroups ?? []).OfType<QuickPanelGroup>().Select(group => group.Normalize()).ToList();
        var holdOwner = RightHoldOwner?.Trim().ToLowerInvariant();
        return this with
        {
            LauncherHotkey = LauncherHotkey?.Trim() ?? "Alt+Space",
            QuickPanelHotkey = QuickPanelHotkey?.Trim() ?? "Alt+Shift+Space",
            RightHoldOwner = holdOwner is "panel" or "none" ? holdOwner : "radial",
            RightHoldMilliseconds = Math.Clamp(RightHoldMilliseconds, 100, 2000),
            RightHoldDragThresholdPixels = Math.Clamp(RightHoldDragThresholdPixels, 1, 120),
            ExcludedProcesses = (ExcludedProcesses ?? []).Where(value => !string.IsNullOrWhiteSpace(value))
                .Select(value => value.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            LocalSearchRoots = (LocalSearchRoots ?? DefaultSearchRoots()).Where(path => !string.IsNullOrWhiteSpace(path))
                .Select(path => Path.TrimEndingDirectorySeparator(path.Trim()))
                .Where(Path.IsPathFullyQualified).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            RadialPages = radial,
            QuickPanelGlobalGroups = global,
            QuickPanelContextGroups = context,
            QuickPanelSlots = null,
            SelectedRadialPageId = SelectId(radial.Select(page => page.Id), SelectedRadialPageId),
            SelectedQuickPanelGlobalGroupId = SelectId(global.Select(group => group.Id), SelectedQuickPanelGlobalGroupId),
            SelectedQuickPanelContextGroupId = SelectId(context.Select(group => group.Id), SelectedQuickPanelContextGroupId)
        };
    }

    private static string? SelectId(IEnumerable<string> ids, string? wanted) =>
        ids.FirstOrDefault(id => string.Equals(id, wanted, StringComparison.OrdinalIgnoreCase)) ?? ids.FirstOrDefault();

    private static List<string> DefaultSearchRoots() =>
    [
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
    ];
}
