using YequToolCollection.Features.StartMenu.Tiles.Models;

namespace YequToolCollection.Features.StartMenu.Applications;

internal static class StartMenuSearch
{
    private sealed record SystemItem(string Target, string English, string Chinese, string Traditional, string Aliases = "")
    {
        public string Name(string language) => language switch { "zh" => Chinese, "tw" => Traditional, _ => English };
        public bool Matches(string query) =>
            StartMenuSearch.Matches(English, query) || StartMenuSearch.Matches(Chinese, query) ||
            StartMenuSearch.Matches(Traditional, query) || StartMenuSearch.Matches(Aliases, query);
    }

    private static readonly string ControlPanelTarget = SystemPath("control.exe");
    private static readonly SystemItem[] SystemItems =
    [
        new(ControlPanelTarget, "Control Panel", "控制面板", "控制台", "control"),
        new("ms-settings:", "Windows Settings", "Windows 设置", "Windows 設定", "系统设置 系統設定"),
        new(SystemPath("taskmgr.exe"), "Task Manager", "任务管理器", "工作管理員", "taskmgr"),
        new(SystemPath("cmd.exe"), "Command Prompt", "命令提示符", "命令提示字元", "cmd"),
        new(SystemPath("regedit.exe", Environment.GetFolderPath(Environment.SpecialFolder.Windows)),
            "Registry Editor", "注册表编辑器", "登錄編輯程式", "regedit"),
        new(SystemPath("devmgmt.msc"), "Device Manager", "设备管理器", "裝置管理員", "devmgmt"),
        new(SystemPath("services.msc"), "Services", "服务", "服務", "services.msc"),
        new(SystemPath("eventvwr.msc"), "Event Viewer", "事件查看器", "事件檢視器", "eventvwr"),
        new(SystemPath("diskmgmt.msc"), "Disk Management", "磁盘管理", "磁碟管理", "diskmgmt"),
        new(SystemPath("compmgmt.msc"), "Computer Management", "计算机管理", "電腦管理", "compmgmt"),
        new(SystemPath("msinfo32.exe"), "System Information", "系统信息", "系統資訊", "msinfo32"),
    ];

    internal static AppEntry[] FindApps(IReadOnlyList<AppEntry> apps, IEnumerable<TileItem> tiles, string query, string language)
    {
        using var resolver = LaunchTargetIdentity.CreateResolver();
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pinnedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var tile in tiles)
        {
            if (tile.IsTileFolder || !MatchesTile(tile, query) || tile.RunAsAdministrator ||
                tile.Arguments.Length != 0 || tile.WorkingDirectory.Length != 0 || tile.LaunchTarget.Length == 0) continue;
            pinnedTargets.Add(tile.LaunchTarget);
            shown.Add(CanonicalTarget(resolver.GetKey(tile.LaunchTarget)));
        }
        foreach (var app in apps.Where(app => pinnedTargets.Contains(app.LaunchTarget)))
            shown.Add(AppKey(app));

        var results = new List<AppEntry>();
        foreach (var app in apps)
        {
            string key = AppKey(app);
            if ((Matches(app.Name, query) ||
                MatchesTarget(app.LaunchTarget, query) || MatchesTarget(key, query) ||
                FindSystemItem(key)?.Matches(query) == true) && shown.Add(key))
                results.Add(app);
        }
        foreach (var item in SystemItems)
        {
            if (item.Matches(query) && shown.Add(item.Target) && (item.Target == "ms-settings:" || File.Exists(item.Target)))
                results.Add(AppEntry.Application(item.Name(language), item.Target, DateTime.MinValue));
        }
        return results.ToArray();
    }

    internal static bool MatchesTile(TileItem tile, string query) =>
        Matches(tile.Name, query) || Matches(tile.Subtitle, query) || MatchesTarget(tile.LaunchTarget, query) ||
        FindSystemItem(CanonicalTarget(tile.LaunchTarget))?.Matches(query) == true ||
        tile.FolderTiles.Any(child => MatchesTile(child, query));

    private static SystemItem? FindSystemItem(string target) =>
        SystemItems.FirstOrDefault(item => item.Target.Equals(target, StringComparison.OrdinalIgnoreCase));

    private static string AppKey(AppEntry app) => CanonicalTarget(
        app.CatalogIdentity.StartsWith("TARGET:", StringComparison.OrdinalIgnoreCase) ? app.CatalogIdentity["TARGET:".Length..]
        : app.AppUserModelId.Length > 0 ? @"shell:AppsFolder\" + app.AppUserModelId : app.LaunchTarget);

    private static bool MatchesTarget(string target, string query) =>
        Matches(Path.GetFileNameWithoutExtension(target), query);

    private static bool Matches(string value, string query) =>
        value.Contains(query, StringComparison.CurrentCultureIgnoreCase);

    private static string CanonicalTarget(string target)
    {
        const string settings = @"shell:AppsFolder\windows.immersivecontrolpanel_cw5n1h2txyewy!microsoft.windows.immersivecontrolpanel";
        const string controlPanel = @"shell:AppsFolder\Microsoft.Windows.ControlPanel";
        if (target.Equals(settings, StringComparison.OrdinalIgnoreCase)) return "ms-settings:";
        if (target.Equals(controlPanel, StringComparison.OrdinalIgnoreCase)) return ControlPanelTarget;
        return target;
    }

    private static string SystemPath(string name, string? directory = null) =>
        Path.Combine(directory ?? Environment.SystemDirectory, name);
}
