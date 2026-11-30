using System.IO;
using Xunit;
using YequToolCollection.Maintenance;

namespace YequToolCollection.Tests;

public sealed class MaintenancePayloadTests : IDisposable
{
    private readonly string scratch = Path.Combine(Path.GetTempPath(), "Yequ.Maintenance.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Uninstall_requires_an_install_marker_even_when_the_target_is_missing()
    {
        string destination = Path.Combine(scratch, "installed");
        string profile = Path.Combine(scratch, "profile");
        Assert.Throws<IOException>(() =>
            SelfInstaller.ValidateDestination(destination, profile, allowExisting: false, requireMarker: true));

        Directory.CreateDirectory(destination);
        Assert.Throws<IOException>(() =>
            SelfInstaller.ValidateDestination(destination, profile, allowExisting: false, requireMarker: true));

        File.WriteAllText(Path.Combine(destination, ".yequ-install"), "YequToolCollection");
        SelfInstaller.ValidateDestination(destination, profile, allowExisting: false, requireMarker: true);
    }

    [Fact]
    public async Task Unpackaged_payload_is_validated_and_installed_with_its_process_boundaries()
    {
        string payload = Path.Combine(scratch, "distribution"), destination = Path.Combine(scratch, "installed");
        string[] relativeFiles = ["YequToolCollection.exe", "Uninstall.exe", "UI/YequToolCollection.UIHost.exe",
            "UI/YequToolCollection.UIHost.pri", "UI/Screenshot/native/Screenshot.Native.dll",
            "Maintenance/YequToolCollection.Maintenance.exe", "StartMenu/native/TileStart.ShellHook.dll",
            "StartMenu/native/TileStart.Injector.exe", "Licenses/NOTICE"];
        foreach (string file in relativeFiles)
        {
            string path = Path.Combine(payload, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }
        SelfInstaller.ValidatePayload(payload);
        await SelfInstaller.ReplacePayloadAsync(payload, destination);
        Assert.All(relativeFiles, file => Assert.Equal(file, File.ReadAllText(Path.Combine(destination, file))));

        string profile = Path.Combine(scratch, "profile");
        Directory.CreateDirectory(Path.Combine(profile, "yanzi"));
        string host = Path.Combine(profile, "host.json"), yanzi = Path.Combine(profile, "yanzi", "settings.json");
        const string paused = """{"PausedModules":["yanzi","clipboard","startmenu","screenshot"]}""";
        const string disabled = """{"launcherHotkeyEnabled":false,"rightHoldEnabled":false,"rightHoldOwner":"none"}""";
        File.WriteAllText(host, paused);
        File.WriteAllText(yanzi, disabled);
        SelfInstaller.ValidateDestination(destination, profile, allowExisting: true, requireMarker: false);
        File.WriteAllText(Path.Combine(payload, relativeFiles[0]), "upgraded");
        await SelfInstaller.ReplacePayloadAsync(payload, destination);
        Assert.Equal("upgraded", File.ReadAllText(Path.Combine(destination, relativeFiles[0])));
        Assert.Equal(paused, File.ReadAllText(host));
        Assert.Equal(disabled, File.ReadAllText(yanzi));

        File.Delete(Path.Combine(payload, "UI/YequToolCollection.UIHost.pri"));
        Assert.Throws<IOException>(() => SelfInstaller.ValidatePayload(payload));
    }

    public void Dispose()
    {
        if (Directory.Exists(scratch)) Directory.Delete(scratch, recursive: true);
    }
}
