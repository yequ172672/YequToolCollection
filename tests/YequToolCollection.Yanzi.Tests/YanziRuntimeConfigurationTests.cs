using System.Xml.Linq;
using Xunit;
using YequToolCollection.Contracts.Ipc;
using YequToolCollection.Features.Yanzi.Extensions;
using YequToolCollection.Features.Yanzi.Settings;
using YequToolCollection.Features.Yanzi.WinUI;

namespace YequToolCollection.Yanzi.Tests;

public sealed class YanziRuntimeConfigurationTests
{
    [Fact]
    public async Task SavedSettingsDriveBothBindingsAndPreserveSearchOptions()
    {
        using var profile = new TestProfile();
        var store = new YanziSettingsStore(profile.Root);
        await store.SaveAsync(new YanziSettings
        {
            LauncherHotkey = " Ctrl + F24 ",
            QuickPanelHotkeyEnabled = true,
            QuickPanelHotkey = "Shift+Win+K",
            RightHoldOwner = "panel",
            RightHoldMilliseconds = 650,
            RightHoldDragThresholdPixels = 18,
            ExcludeFullscreen = false,
            ExcludedProcesses = [" notepad.exe ", "Notepad.exe"],
            LocalSearchRoots = [profile.Root, profile.Root.ToUpperInvariant(), "relative"],
            UseEverything = true
        });

        var settings = await store.LoadAsync();
        Assert.True(settings.UseEverything);
        Assert.Equal(profile.Root, Assert.Single(settings.LocalSearchRoots));
        var input = YanziInput.Create(settings);
        Assert.Collection(input.Hotkeys,
            key => Assert.Equal(new("yanzi.open", HotkeyModifiers.Control, 0x87), key),
            key => Assert.Equal(new("yanzi.panel", HotkeyModifiers.Win | HotkeyModifiers.Shift, 'K'), key));
        Assert.Equal(new(true, 650, 18, false, input.MouseHold!.ExcludedProcesses), input.MouseHold);
        Assert.Equal("notepad.exe", Assert.Single(input.MouseHold.ExcludedProcesses!));
    }

    [Fact]
    public void DisabledShortcutsAndMouseOwnersHaveIndependentPayloads()
    {
        var configured = new YanziSettings
        {
            LauncherHotkeyEnabled = false,
            LauncherHotkey = "retained but invalid",
            QuickPanelHotkeyEnabled = true,
            RightHoldEnabled = false
        };
        var input = YanziInput.Create(configured);
        Assert.Equal("yanzi.panel", Assert.Single(input.Hotkeys).Id);
        Assert.False(input.MouseHold!.Enabled);
        Assert.False(YanziInput.Create(configured with { RightHoldEnabled = true, RightHoldOwner = "none" }).MouseHold!.Enabled);
        Assert.True(YanziInput.Create(configured with { RightHoldEnabled = true }).MouseHold!.Enabled);
    }

    [Fact]
    public async Task SingleKeyAndClearedShortcutsRoundTripToRunner()
    {
        using var profile = new TestProfile();
        var store = new YanziSettingsStore(profile.Root);
        await store.SaveAsync(new() { LauncherHotkey = "", QuickPanelHotkeyEnabled = true, QuickPanelHotkey = "K" });
        var saved = await store.LoadAsync();
        Assert.Empty(saved.LauncherHotkey);
        Assert.Equal(new("yanzi.panel", (HotkeyModifiers)0, 'K'), Assert.Single(YanziInput.Create(saved).Hotkeys));
    }

    [Theory]
    [InlineData("Control+Space", "Ctrl+space", "ShortcutConflict")]
    [InlineData("Ctrl+", "Alt+Shift+K", "ShortcutHint")]
    public void RejectsInvalidShortcutsBeforeReplacingRunnerBindings(string launcher, string panel, string error)
    {
        var configured = new YanziSettings
        {
            LauncherHotkey = launcher,
            QuickPanelHotkeyEnabled = true,
            QuickPanelHotkey = panel
        };
        Assert.Equal(error, Assert.Throws<YanziInput.ShortcutException>(() => YanziInput.Create(configured)).ResourceKey);
    }

    [Fact]
    public async Task LocalProviderUsesCurrentRootsAndHonorsExplicitEmptyList()
    {
        using var profile = new TestProfile();
        var scanned = Directory.CreateDirectory(Path.Combine(profile.Root, "scanned")).FullName;
        var excluded = Directory.CreateDirectory(Path.Combine(profile.Root, "excluded")).FullName;
        var path = Path.Combine(scanned, "燕子启动器.txt");
        await File.WriteAllTextAsync(path, "");
        await File.WriteAllTextAsync(Path.Combine(excluded, "燕子启动器.txt"), "");
        var settings = new YanziSettings { LocalSearchRoots = [scanned] };
        var provider = new DesktopFileSearch(() => settings);
        Assert.Equal(path, Assert.Single(await provider.SearchAsync("yanzi", 10, default)).OpenTarget);
        settings = settings with { LocalSearchRoots = [] };
        Assert.Empty(await provider.SearchAsync("yanzi", 10, default));
    }

    [Fact]
    public async Task ExtensionManagementPersistsEnableAndDeletesOnlyInstalledExtension()
    {
        using var profile = new TestProfile();
        var catalog = new ExtensionCatalog(profile.Root);
        var importer = new ExtensionImporter(profile.Root);
        var installed = await importer.ImportJsonAsync("""{"id":"sample","name":"Sample","openTarget":"https://example.test"}""");
        await importer.ImportJsonAsync("""{"id":"other","name":"Other","openTarget":"https://example.test"}""");
        await File.WriteAllTextAsync(Path.Combine(installed.DirectoryPath, "asset.txt"), "local asset");

        await importer.SetEnabledAsync("sample", false);
        Assert.False((await catalog.LoadAsync()).Extensions.Single(extension => extension.Manifest.Id == "sample").Manifest.Enabled);
        await importer.SetEnabledAsync("sample", true);
        Assert.True((await catalog.LoadAsync()).Extensions.Single(extension => extension.Manifest.Id == "sample").Manifest.Enabled);
        await Assert.ThrowsAsync<InvalidDataException>(() => importer.DeleteAsync("../other"));
        await importer.DeleteAsync("sample");
        Assert.False(Directory.Exists(installed.DirectoryPath));
        Assert.Equal("other", Assert.Single((await catalog.LoadAsync()).Extensions).Manifest.Id);
    }

    [Fact]
    public void EveryYanziResourceHasThreeNonemptyTranslations()
    {
        var workspace = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(workspace.FullName, "YequToolCollection.sln")))
            workspace = workspace.Parent ?? throw new DirectoryNotFoundException();
        Dictionary<string, string> Read(string language) =>
            XDocument.Load(Path.Combine(workspace.FullName, "src", "YequToolCollection.UI", "Strings", language, "Resources.resw"))
                .Root!.Elements("data")
                .Where(entry => entry.Attribute("name")!.Value.StartsWith("Yanzi", StringComparison.Ordinal))
                .ToDictionary(entry => entry.Attribute("name")!.Value, entry => entry.Element("value")!.Value);

        var english = Read("en-US");
        foreach (var locale in new[] { "zh-CN", "zh-TW" })
        {
            var localized = Read(locale);
            Assert.Equal(english.Keys.Order(), localized.Keys.Order());
            Assert.All(localized.Values, value => Assert.False(string.IsNullOrWhiteSpace(value)));
            Assert.NotEqual(english["Yanzi_SearchHint"], localized["Yanzi_SearchHint"]);
        }
    }
}
