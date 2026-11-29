using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class AutomaticMigrationTests
{
    [Fact]
    public async Task Merges_both_sources_and_keeps_local_edits_on_reopen()
    {
        using var fixture = new TestProfile();
        string roaming = Path.Combine(fixture.DirectoryPath, "roaming");
        string local = Path.Combine(fixture.DirectoryPath, "local");
        string plus = Path.Combine(local, "ClipboardPlus");
        string tier = Path.Combine(roaming, "com.tiez.app");
        string host = Path.Combine(local, "YequToolCollection", "clipboard");
        foreach (var (path, tag) in new[] { (tier, "tier"), (plus, "plus") })
        {
            await using var source = await TierStorage.OpenAsync(path, createIfMissing: true);
            await source.History.SaveAsync(new() { Content = "shared", Tags = [tag], IsPinned = tag == "plus" });
            await source.History.SaveAsync(new() { Content = tag, Tags = ["sensitive"] });
            await source.Settings.SaveAsync(new Dictionary<string, string>
            {
                ["app.hotkey"] = tag == "plus" ? "Ctrl+Alt+C" : "Ctrl+Shift+C",
                ["cloud_sync_device_id"] = tag
            });
        }

        var tierDb = Path.Combine(tier, "clipboard.db");
        File.SetLastWriteTimeUtc(tierDb, DateTime.UtcNow.AddDays(-1));
        var original = await File.ReadAllBytesAsync(tierDb);
        var locator = new TierProfileLocator(roaming, local);
        var sources = locator.MigrationSources(locator.Discover(Path.Combine(local, "tiez-app.exe"))).ToArray();
        await using (var profile = await ProfileMigration.OpenAsync(host, sources, default))
        {
            var entries = (await profile.History.QueryAsync(new(IncludePayload: true))).Entries;
            Assert.Equal(3, entries.Count);
            var shared = Assert.Single(entries, row => row.Content == "shared");
            Assert.True(shared.IsPinned);
            Assert.Contains("tier", shared.Tags);
            Assert.Contains("plus", shared.Tags);
            Assert.Contains(entries, entry => entry.Content == "tier");
            var settings = await profile.Settings.LoadAsync();
            Assert.Null(settings.Get("cloud_sync_device_id"));
            Assert.Equal("Ctrl+Alt+C", settings.Get("app.hotkey"));
            await profile.History.DeleteAsync(shared.Id);
            await profile.Settings.SaveAsync(new Dictionary<string, string> { ["app.hotkey"] = "Alt+B" });
        }

        Assert.Equal(original, await File.ReadAllBytesAsync(tierDb));
        await using var reopened = await ProfileMigration.OpenAsync(host, sources, default);
        Assert.Equal(2, (await reopened.History.QueryAsync(new())).Entries.Count);
        Assert.Equal("Alt+B", (await reopened.Settings.LoadAsync()).Get("app.hotkey"));
    }
}
