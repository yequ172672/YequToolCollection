using System.IO;
using YequToolCollection.Features.StartMenu.Themes;

namespace YequToolCollection.StartMenu.Tests;

public sealed class RecentAppListsTests
{
    [Fact]
    public void RecentlyAddedIncludesNestedAndOldAppsAndKeepsNewestPerIdentity()
    {
        var addedAt = new DateTime(2000, 1, 1);
        var apps = Enumerable.Range(0, 12).Select(index => App(index, addedAt.AddDays(index))).ToArray();
        var duplicate = App(11, addedAt);
        var undated = App(12, DateTime.MinValue);
        var catalog = new[] { duplicate, AppEntry.Folder("Tools", apps), undated };

        var recent = RecentAppLists.Added(AppEntry.FlattenApplications(catalog));

        Assert.Equal(apps.Reverse().Take(10), recent);
    }

    [Fact]
    public void RecentlyUsedSkipsHiddenAndRemovedAppsAndDeduplicatesBeforeTakingTen()
    {
        var now = DateTimeOffset.UtcNow;
        var apps = Enumerable.Range(0, 12).Select(index => App(index, DateTime.MinValue)).ToArray();
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { apps[11].CatalogIdentity };
        var visible = AppEntry.VisibleCatalog(apps, hidden);
        var history = apps.Select((app, index) => new RecentUsage(app.CatalogIdentity, now.AddMinutes(index)))
            .Append(new RecentUsage("AUMID:removed", now.AddHours(1)))
            .Append(new RecentUsage(apps[10].CatalogIdentity.ToLowerInvariant(), now.AddHours(2)));

        Assert.Equal(apps.Take(11).Reverse().Take(10), RecentAppLists.Used(visible, history));
    }

    [Fact]
    public void TileTargetsResolveToCatalogIdentityOrNormalizedTarget()
    {
        var packaged = App(1, DateTime.MinValue);
        var desktop = AppEntry.Application("Editor", @"D:\Apps\editor.exe", DateTime.MinValue);
        var apps = new[] { packaged, desktop };

        Assert.Same(packaged, RecentAppLists.FindTarget(apps, @"shell:AppsFolder\APP1"));
        Assert.Same(desktop, RecentAppLists.FindTarget(apps, @"shell:AppsFolder\D:\Apps\EDITOR.exe"));
        Assert.Equal(LaunchTargetIdentity.GetKey(desktop.LaunchTarget), RecentAppLists.Identity(desktop));
        Assert.Null(RecentAppLists.FindTarget(apps, "ms-settings:yourinfo"));
    }

    [Fact]
    public void UsageWritesAreSerializedCappedAndCanBeClearedAcrossReopen()
    {
        var folder = Directory.CreateTempSubdirectory("StartMenu-recent-usage-");
        try
        {
            var store = new RecentUsageStore(folder.FullName);
            var startedAt = new DateTimeOffset(2026, 12, 1, 12, 0, 0, TimeSpan.FromHours(8));
            Parallel.For(0, 60, index => store.Record($"app{index}", startedAt.AddMinutes(index)));
            store.Record("APP20", startedAt.AddHours(2));

            var reopened = new RecentUsageStore(folder.FullName);
            var history = reopened.Load();
            Assert.Equal(50, history.Count);
            Assert.Equal("APP20", history[0].Identity);
            Assert.Equal(startedAt.AddHours(2).ToUniversalTime(), history[0].LastLaunchedUtc);
            Assert.Equal(TimeSpan.Zero, history[0].LastLaunchedUtc.Offset);
            Assert.Equal("app10", history[^1].Identity);
            Assert.Single(history, entry => entry.Identity.Equals("app20", StringComparison.OrdinalIgnoreCase));
            Assert.False(File.Exists(Path.Combine(folder.FullName, "recent-usage.json.tmp")));

            reopened.Clear();
            Assert.Empty(store.Load());
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public void AppearanceDefaultsToShowingBothSectionsAndPersistsIndependentChoices()
    {
        var existing = AppearancePreferencesStore.Deserialize("""{"TakeoverEnabled":false}""");
        Assert.True(existing.ShowRecentlyAdded);
        Assert.True(existing.ShowRecentlyUsed);

        existing.ShowRecentlyAdded = false;
        var saved = AppearancePreferencesStore.Deserialize(AppearancePreferencesStore.Serialize(existing));
        Assert.False(saved.ShowRecentlyAdded);
        Assert.True(saved.ShowRecentlyUsed);
    }

    private static AppEntry App(int index, DateTime addedAt) =>
        AppEntry.Application($"App {index}", $@"D:\Apps\app{index}.lnk", addedAt, catalogIdentity: $"AUMID:app{index}");
}
