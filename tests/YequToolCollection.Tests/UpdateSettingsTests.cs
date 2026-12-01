using System.IO;
using System.IO.Compression;
using YequToolCollection.UIHost;
using Xunit;

namespace YequToolCollection.Tests;

public sealed class UpdateSettingsTests : IDisposable
{
    private readonly string scratch = Directory.CreateTempSubdirectory("yequ updates ").FullName;

    [Fact]
    public void SettingsDefaultAndMigrateThenRoundTrip()
    {
        var defaults = HostPreferences.Load(scratch);
        Assert.False(defaults.IncludePrereleases);
        Assert.False(defaults.IdleAutoUpdate);
        Assert.Equal(4, defaults.EffectiveUpdateIntervalHours);
        var path = Path.Combine(scratch, "host.json");
        File.WriteAllText(path, """{"UpdateRepository":{"Owner":"obsolete","Repository":"ignored","IncludePrereleases":true}}""");
        var original = HostPreferences.Load(scratch);
        Assert.True(original.IncludePrereleases);
        var changed = original with { IncludePrereleases = false, IdleAutoUpdate = true, UpdateIntervalHours = 12 };
        changed.Save(scratch);
        var reloaded = HostPreferences.Load(scratch);
        Assert.False(reloaded.IncludePrereleases);
        Assert.True(reloaded.IdleAutoUpdate);
        Assert.Equal(12, reloaded.EffectiveUpdateIntervalHours);
        Assert.DoesNotContain("UpdateRepository", File.ReadAllText(path));
        Assert.Equal(4, (changed with { UpdateIntervalHours = -1 }).EffectiveUpdateIntervalHours);
    }

    [Theory]
    [InlineData(3_599_999u, 5, false, false)]
    [InlineData(3_600_000u, 5, false, true)]
    [InlineData(3_600_000u, 1, false, true)]
    [InlineData(7_200_000u, 2, false, false)]
    [InlineData(7_200_000u, 3, false, false)]
    [InlineData(7_200_000u, 4, false, false)]
    [InlineData(7_200_000u, 5, true, false)]
    [InlineData(7_200_000u, 6, false, false)]
    public void IdleInstallationRequiresAnHourAndUnoccupiedDisplay(uint idle, int state, bool fullscreen, bool allowed) =>
        Assert.Equal(allowed, UpdateIdleDetector.IsEligible(idle, state, fullscreen));

    [Fact]
    public void FullscreenCoverageHandlesOffsetMonitor()
    {
        var monitor = new UpdateIdleDetector.Rect { Left = -1920, Right = 0, Bottom = 1080 };
        Assert.True(UpdateIdleDetector.CoversMonitor(monitor, monitor));
        var maximized = new UpdateIdleDetector.Rect { Left = -1928, Top = -8, Right = 8, Bottom = 1048 };
        Assert.False(UpdateIdleDetector.CoversMonitor(maximized, monitor));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("UI/CON.txt")]
    [InlineData("UI/file.dll:stream")]
    public void ZipRejectsUnsafePaths(string name)
    {
        string zip = MakeZip(name);
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(zip, Path.Combine(scratch, "payload"), default));
    }

    [Fact]
    public void ZipValidatesEntryContents()
    {
        string zip = MakeZip("UI/app.dll");
        string payload = Path.Combine(scratch, "payload");
        UpdatePackage.Extract(zip, payload, default);
        Assert.Equal("sample file", File.ReadAllText(Path.Combine(payload, "UI", "app.dll")));
        var bytes = File.ReadAllBytes(zip);
        int header = bytes.AsSpan().IndexOf(new byte[] { 0x50, 0x4b, 0x01, 0x02 });
        Assert.True(header > 0);
        bytes[header + 16] ^= 1;
        File.WriteAllBytes(zip, bytes);
        Assert.Throws<InvalidDataException>(() => UpdatePackage.Extract(zip, Path.Combine(scratch, "bad"), default));
    }

    [Fact]
    public void ParsesChecksumForExpectedArchiveOnly()
    {
        var sha256 = new string('a', 64);
        Assert.Equal(sha256, UpdatePackage.ParseChecksum(sha256 + " *YequToolCollection-win-x64.zip\n"));
        Assert.Throws<InvalidDataException>(() => UpdatePackage.ParseChecksum(sha256 + " other.zip"));
    }

    private string MakeZip(string name)
    {
        string path = Path.Combine(scratch, "asset.zip");
        using var archive = ZipFile.Open(path, ZipArchiveMode.Create);
        using var writer = new StreamWriter(archive.CreateEntry(name).Open());
        writer.Write("sample file");
        return path;
    }

    public void Dispose() => Directory.Delete(scratch, recursive: true);
}
