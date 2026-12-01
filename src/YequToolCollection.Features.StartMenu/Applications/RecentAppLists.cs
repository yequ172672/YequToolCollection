namespace YequToolCollection.Features.StartMenu.Applications;

internal static class RecentAppLists
{
    internal const int CollapsedCount = 3;
    internal const int ExpandedCount = 10;

    internal static AppEntry[] Added(IEnumerable<AppEntry> apps) => apps
        .Where(app => !app.IsFolder && app.AddedAt > DateTime.MinValue)
        .OrderByDescending(app => app.AddedAt)
        .ThenBy(app => app.Name, StringComparer.CurrentCultureIgnoreCase)
        .DistinctBy(Identity, StringComparer.OrdinalIgnoreCase)
        .Take(ExpandedCount)
        .ToArray();

    internal static AppEntry[] Used(IEnumerable<AppEntry> visibleApps, IEnumerable<RecentUsage> history)
    {
        var byIdentity = visibleApps.Where(app => !app.IsFolder)
            .DistinctBy(Identity, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(Identity, StringComparer.OrdinalIgnoreCase);
        return history
            .OrderByDescending(entry => entry.LastLaunchedUtc)
            .Where(entry => byIdentity.ContainsKey(entry.Identity))
            .DistinctBy(entry => entry.Identity, StringComparer.OrdinalIgnoreCase)
            .Take(ExpandedCount)
            .Select(entry => byIdentity[entry.Identity])
            .ToArray();
    }

    internal static string Identity(AppEntry app) => string.IsNullOrWhiteSpace(app.CatalogIdentity)
        ? LaunchTargetIdentity.GetKey(app.LaunchTarget)
        : app.CatalogIdentity;

    internal static AppEntry? FindTarget(IEnumerable<AppEntry> apps, string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        var exact = apps.FirstOrDefault(app => app.LaunchTarget.Equals(target, StringComparison.OrdinalIgnoreCase));
        if (exact != null) return exact;

        const string appsFolder = "shell:AppsFolder\\";
        using var resolver = LaunchTargetIdentity.CreateResolver();
        string targetKey = resolver.GetKey(target);
        return apps.FirstOrDefault(app =>
            (target.StartsWith(appsFolder, StringComparison.OrdinalIgnoreCase) &&
             app.CatalogIdentity.Equals("AUMID:" + target[appsFolder.Length..], StringComparison.OrdinalIgnoreCase)) ||
            app.CatalogIdentity.Equals("TARGET:" + targetKey, StringComparison.OrdinalIgnoreCase) ||
            resolver.GetKey(app.LaunchTarget).Equals(targetKey, StringComparison.OrdinalIgnoreCase));
    }
}
