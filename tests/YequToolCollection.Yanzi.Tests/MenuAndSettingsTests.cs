using Xunit;
using YequToolCollection.Features.Yanzi.Menus;
using YequToolCollection.Features.Yanzi.Settings;

namespace YequToolCollection.Yanzi.Tests;

public sealed class MenuAndSettingsTests
{
    [Fact]
    public void EveryRadialCenterHitsItsWindowsIndex()
    {
        Assert.Equal(32, RadialLayout.SlotCount);
        for (var index = 0; index < 32; index++)
        {
            var point = RadialLayout.GetSlotCenter(index);
            Assert.Equal(index, RadialLayout.HitTest(point.X, point.Y));
        }
        Assert.Throws<ArgumentOutOfRangeException>(() => RadialLayout.GetSlotCenter(32));
    }

    [Theory]
    [InlineData(0, 0, null)]
    [InlineData(0, -35, null)]
    [InlineData(0, -36, 0)]
    [InlineData(0, -100, 0)]
    [InlineData(0, -101, 8)]
    [InlineData(0, -165, 8)]
    [InlineData(0, -166, 24)]
    [InlineData(165, 0, 12)]
    [InlineData(0, 166, 28)]
    [InlineData(-166, 0, 30)]
    [InlineData(-120, -120, 31)]
    [InlineData(0, -400, 24)]
    public void HitTestsBoundariesAndScreenDirections(double x, double y, int? index) =>
        Assert.Equal(index, RadialLayout.HitTest(x, y));

    [Fact]
    public void BoundedRadialRejectsFarAndInvalidPoints()
    {
        Assert.Equal(24, RadialLayout.HitTest(0, -280, bounded: true));
        Assert.Null(RadialLayout.HitTest(0, -281, bounded: true));
        Assert.Null(RadialLayout.HitTest(double.NaN, 0));
    }

    [Fact]
    public async Task DisabledInputsSurviveReopeningTheProfile()
    {
        using var profile = new TestProfile();
        var store = new YanziSettingsStore(profile.Root);
        await store.SaveAsync(new() { LauncherHotkeyEnabled = false, RightHoldEnabled = false, RightHoldOwner = "none" });
        var restored = await new YanziSettingsStore(profile.Root).LoadAsync();
        Assert.False(restored.LauncherHotkeyEnabled);
        Assert.False(restored.RightHoldEnabled);
        Assert.Equal("none", restored.RightHoldOwner);
    }

    [Fact]
    public async Task DefaultsAndLegacyQuickPanelRoundTrip()
    {
        using var profile = new TestProfile();
        var store = new YanziSettingsStore(profile.Root);
        var defaults = await store.LoadAsync();
        Assert.Equal("radial", defaults.RightHoldOwner);
        Assert.Equal("Alt+Space", defaults.LauncherHotkey);
        Assert.Equal(32, Assert.Single(defaults.RadialPages).Slots.Count);
        Assert.Equal(12, Assert.Single(defaults.QuickPanelGlobalGroups).SlotItems.Count);
        Directory.CreateDirectory(Path.GetDirectoryName(store.SettingsPath)!);
        await File.WriteAllTextAsync(store.SettingsPath, """
            {
              "quickPanelSlots": ["a", null, " b ", "", "e", "f", "g", "h", "i", "j", "k", "l", "overflow"],
              "rightHoldOwner": "PANEL",
              "radialPages": [{"id":"work","slots":["a"],"childPageIds":[null,"next"]}]
            }
            """);
        var migrated = await store.LoadAsync();
        var panel = Assert.Single(migrated.QuickPanelGlobalGroups);
        Assert.Equal(12, panel.SlotItems.Count);
        Assert.Equal(["a", null, "b", null, "e", "f", "g", "h", "i", "j", "k", "l"], panel.Slots);
        Assert.Equal(panel.Slots, panel.SlotItems.Select(item => item?.ExtensionId));
        Assert.Equal("next", Assert.Single(migrated.RadialPages).ChildPageIds[1]);
        Assert.Equal("panel", migrated.RightHoldOwner);

        await store.SaveAsync(migrated);
        var roundTrip = await store.LoadAsync();
        Assert.Equal(panel.Slots, Assert.Single(roundTrip.QuickPanelGlobalGroups).Slots);
        Assert.Equal("work", roundTrip.SelectedRadialPageId);
        Assert.DoesNotContain("quickPanelSlots", await File.ReadAllTextAsync(store.SettingsPath));
    }

    [Fact]
    public void MigratesGroupSlotsAndPreservesNewFolderSemantics()
    {
        var legacy = new QuickPanelGroup { Slots = ["a", null, "c"] }.Normalize();
        Assert.Equal("c", legacy.SlotItems[2]?.ExtensionId);
        Assert.Null(legacy.SlotItems[1]);

        var mixed = new QuickPanelGroup
        {
            Slots = ["old"],
            SlotItems = [null, new() { ItemType = "folder", FolderName = "Work", FolderExtensionIds = ["one", "ONE", "two"] }]
        }.Normalize();
        Assert.Null(mixed.SlotItems[0]);
        var folder = Assert.IsType<QuickPanelSlot>(mixed.SlotItems[1]);
        Assert.True(folder.IsFolder);
        Assert.Equal("Work", folder.FolderName);
        Assert.Equal(["one", "two"], folder.FolderSlotItems.Where(child => child is not null).Select(child => child!.ExtensionId));
        Assert.Null(mixed.Slots[1]);
        Assert.Equal(12, mixed.Slots.Count);
    }
}
