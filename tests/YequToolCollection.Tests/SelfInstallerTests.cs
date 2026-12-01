using System.IO;
using Microsoft.Win32;
using Xunit;
using YequToolCollection.Maintenance;

namespace YequToolCollection.Tests;

public sealed class SelfInstallerTests : IDisposable
{
    private readonly string scratch = Directory.CreateTempSubdirectory("yequ installer ").FullName;

    [Fact]
    public void ParsesInstallAndUninstallOptions()
    {
        var install = LaunchOptions.Parse(["--install", "--no-install", "--profile", scratch, "--install-dir", scratch]);
        Assert.True(install.Install);
        Assert.True(install.NoInstall);
        Assert.True(install.ExplicitProfile);
        Assert.True(install.ShouldInstall);
        Assert.Equal(scratch, install.InstallDirectory);
        Assert.Equal(scratch, install.Profile);

        var uninstall = LaunchOptions.Parse(["--uninstall", "--quiet", "--purge-profile"]);
        Assert.True(uninstall.Uninstall);
        Assert.True(uninstall.Quiet);
        Assert.True(uninstall.PurgeProfile);
        Assert.Throws<ArgumentException>(() => LaunchOptions.Parse(["--install-dir", "--quiet"]));
    }

    [Fact]
    public void PortableAndShutdownOptionsBypassAutomaticInstall()
    {
        Assert.True(LaunchOptions.Parse([]).ShouldInstall);
        var update = LaunchOptions.Parse(["--update"]);
        Assert.True(update.Update);
        Assert.True(update.ShouldInstall);
        Assert.False(LaunchOptions.Parse(["--update", "--profile", scratch]).ShouldInstall);
        Assert.True(LaunchOptions.Parse(["--install", "--update", "--profile", scratch]).ShouldInstall);
        Assert.False(LaunchOptions.Parse(["--no-install"]).ShouldInstall);
        Assert.False(LaunchOptions.Parse(["--shutdown"]).ShouldInstall);
    }

    [Fact]
    public void RegistrationFailureRestoresPreviousPayload()
    {
        var previous = Directory.CreateDirectory(Path.Combine(scratch, "previous")).FullName;
        var candidate = Directory.CreateDirectory(Path.Combine(scratch, "candidate")).FullName;
        File.WriteAllText(Path.Combine(previous, "version"), "old");
        File.WriteAllText(Path.Combine(candidate, "version"), "new");
        Assert.Throws<IOException>(() => SelfInstaller.CommitPayload(candidate, previous, () => throw new IOException("test failure")));
        Assert.Equal("old", File.ReadAllText(Path.Combine(previous, "version")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(candidate, "version")));
    }

    [Fact]
    public void UninstallExecutableSelectsUninstallWithoutArguments()
    {
        Assert.Equal("YequToolCollection.Maintenance", typeof(SelfInstaller).Assembly.GetName().Name);
        Assert.True(LaunchOptions.Parse([], Path.Combine(scratch, "YequToolCollection.exe")).ShouldInstall);
        var uninstall = LaunchOptions.Parse(["--quiet", "--purge-profile"], Path.Combine(scratch, "Uninstall.exe"));
        Assert.True(uninstall.Uninstall);
        Assert.True(uninstall.Quiet);
        Assert.True(uninstall.PurgeProfile);
        Assert.False(uninstall.ShouldInstall);
    }

    [Fact]
    public async Task ReplacesPayloadWithNativeComponentsAndLicenses()
    {
        var payload = Path.Combine(scratch, "payload");
        var install = Path.Combine(scratch, "installed");
        var native = Path.Combine(payload, "StartMenu", "native");
        var licenses = Path.Combine(payload, "Licenses");
        Directory.CreateDirectory(native);
        Directory.CreateDirectory(licenses);
        File.WriteAllText(Path.Combine(payload, SelfInstaller.Executable), "v1");
        File.WriteAllText(Path.Combine(payload, SelfInstaller.Uninstaller), "uninstaller v1");
        File.WriteAllText(Path.Combine(native, "TileStart.ShellHook.dll"), "hook v1");
        File.WriteAllText(Path.Combine(native, "TileStart.Injector.exe"), "injector");
        File.WriteAllText(Path.Combine(licenses, "NOTICE"), "license");
        foreach (string relative in new[] { "UI/YequToolCollection.UIHost.exe", "UI/YequToolCollection.UIHost.pri",
            "UI/Screenshot/native/Screenshot.Native.dll", "Maintenance/YequToolCollection.Maintenance.exe" })
        {
            string file = Path.Combine(payload, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, relative);
        }
        SelfInstaller.ValidatePayload(payload);
        await SelfInstaller.ReplacePayloadAsync(payload, install);
        Assert.Equal("v1", File.ReadAllText(Path.Combine(install, SelfInstaller.Executable)));
        Assert.Equal("hook v1", File.ReadAllText(Path.Combine(install, "StartMenu", "native", "TileStart.ShellHook.dll")));

        File.WriteAllText(Path.Combine(payload, SelfInstaller.Executable), "v2");
        File.WriteAllText(Path.Combine(payload, SelfInstaller.Uninstaller), "uninstaller v2");
        File.WriteAllText(Path.Combine(native, "TileStart.ShellHook.dll"), "hook v2");
        File.WriteAllText(Path.Combine(install, "obsolete.dll"), "obsolete");
        File.WriteAllText(Path.Combine(install, "YequToolCollection.Host.exe"), "old launcher");
        File.WriteAllText(Path.Combine(install, ".yequ-install"), "old marker");
        await SelfInstaller.ReplacePayloadAsync(payload, install);

        Assert.Equal("v2", File.ReadAllText(Path.Combine(install, SelfInstaller.Executable)));
        Assert.Equal("hook v2", File.ReadAllText(Path.Combine(install, "StartMenu", "native", "TileStart.ShellHook.dll")));
        Assert.Equal("license", File.ReadAllText(Path.Combine(install, "Licenses", "NOTICE")));
        Assert.Equal("uninstaller v2", File.ReadAllText(Path.Combine(install, SelfInstaller.Uninstaller)));
        Assert.Equal(new[] { "Uninstall.exe", "YequToolCollection.exe" },
            Directory.GetFiles(install).Select(Path.GetFileName).Order().ToArray());

        File.WriteAllText(Path.Combine(payload, "obsolete.dll"), "loose DLL");
        Assert.Throws<IOException>(() => SelfInstaller.ValidatePayload(payload));
    }

    [Fact]
    public void CreatesRepairsAndRemovesIsolatedRegistration()
    {
        var registryPath = $@"Software\YequToolCollection.Tests-{Guid.NewGuid():N}";
        var install = Directory.CreateDirectory(Path.Combine(scratch, "Installed")).FullName;
        var exe = Path.Combine(install, SelfInstaller.Executable);
        File.Copy(typeof(SelfInstaller).Assembly.Location, exe);
        var uninstaller = Path.Combine(install, "Uninstall.exe");
        File.Copy(exe, uninstaller);
        var shortcutPath = Path.Combine(scratch, "Programs", "YequToolCollection.lnk");
        const string uninstallPath = @"Uninstall\YequToolCollection";
        const string appPath = @"App Paths\YequToolCollection.exe";
        const string oldAppPath = @"App Paths\YequToolCollection.Host.exe";

        try
        {
            using var root = Registry.CurrentUser.CreateSubKey(registryPath);
            using (var oldEntry = root.CreateSubKey(oldAppPath))
                oldEntry.SetValue("", Path.Combine(install, "YequToolCollection.Host.exe"));
            SelfInstaller.Register(root, shortcutPath, install);
            Assert.Null(root.OpenSubKey(oldAppPath));
            using (var uninstall = root.OpenSubKey(uninstallPath)!)
            {
                Assert.Equal("YequToolCollection", uninstall.GetValue("DisplayName"));
                Assert.False(string.IsNullOrWhiteSpace((string?)uninstall.GetValue("DisplayVersion")));
                Assert.Equal("Yequ", uninstall.GetValue("Publisher"));
                Assert.Equal(install, uninstall.GetValue("InstallLocation"));
                Assert.Equal($"\"{exe}\",0", uninstall.GetValue("DisplayIcon"));
                Assert.Equal($"\"{uninstaller}\"", uninstall.GetValue("UninstallString"));
                Assert.Equal($"\"{uninstaller}\" --quiet", uninstall.GetValue("QuietUninstallString"));
                Assert.Equal(1, uninstall.GetValue("NoModify"));
                Assert.Equal(1, uninstall.GetValue("NoRepair"));
                Assert.Equal((int)((new FileInfo(exe).Length + new FileInfo(uninstaller).Length + 1023) / 1024),
                    uninstall.GetValue("EstimatedSize"));
            }

            root.DeleteSubKeyTree(appPath);
            File.Delete(shortcutPath);
            SelfInstaller.Register(root, shortcutPath, install);
            SelfInstaller.Register(root, shortcutPath, install);
            using (var paths = root.OpenSubKey(appPath)!)
            {
                Assert.Equal(exe, paths.GetValue(""));
                Assert.Equal(install, paths.GetValue("Path"));
            }
            Assert.True(File.Exists(shortcutPath));
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
            dynamic shortcut = shell.CreateShortcut(shortcutPath);
            Assert.Equal(exe, (string)shortcut.TargetPath);
            Assert.Equal(install, (string)shortcut.WorkingDirectory);
            Assert.Equal(exe, ((string)shortcut.IconLocation).Split(',')[0]);

            SelfInstaller.RemoveRegistration(root, shortcutPath);
            SelfInstaller.RemoveRegistration(root, shortcutPath);
            Assert.False(File.Exists(shortcutPath));
            Assert.Null(root.OpenSubKey(appPath));
            Assert.Null(root.OpenSubKey(uninstallPath));
        }
        finally { Registry.CurrentUser.DeleteSubKeyTree(registryPath, throwOnMissingSubKey: false); }
    }

    public void Dispose() => Directory.Delete(scratch, true);
}
