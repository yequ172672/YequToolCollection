using System.Text.Json;
using Xunit;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Pin;

namespace YequToolCollection.Screenshot.Tests;

public sealed class PinTests
{
    [Fact]
    public async Task RestoresClosedHistoryAndExactPixelsAndPersistsWindowMetadata()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var manager = new PinManager(profile.FullName);
            var capture = MakeCapture();
            var pin = await manager.PinAsync(capture, default);
            Assert.Equal(new(-40, 80, 11, 13), pin.Bounds);
            Assert.Equal(pin, Assert.Single(manager.ActivePins));
            var updated = pin with { Zoom = 2.25, Opacity = 0.65, Locked = true, ClickThrough = true,
                ShowShadow = false, Bounds = new(-70, -90, 22, 26) };
            await manager.UpdateAsync(updated);
            manager.Close(pin.Id);
            Assert.Empty(manager.ActivePins);

            var reopened = new PinManager(profile.FullName);
            Assert.Empty(reopened.ActivePins);
            Assert.Equal(updated, Assert.Single(reopened.History));
            await reopened.RestoreAsync(pin, default);
            Assert.Equal(updated, Assert.Single(reopened.ActivePins));
            Assert.Equal(updated, Assert.Single(new PinManager(profile.FullName).ActivePins));
            var read = await reopened.ReadImageAsync(pin.Id);
            Assert.Equal(capture.Image.Pixels, read.Pixels);
            Assert.Equal((capture.Image.Stride, 120, 144), (read.Stride, read.DpiX, read.DpiY));
            Assert.True(File.Exists(Path.Combine(profile.FullName, "screenshot", "pins.json")));
            Assert.True(File.Exists(Path.Combine(profile.FullName, "screenshot", pin.ImagePath)));
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task ParallelWritesAndCancellationPreserveCommittedManifest()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var manager = new PinManager(profile.FullName);
            var created = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => manager.PinAsync(MakeCapture(), default)));
            var before = manager.History.ToArray();
            Assert.Equal(8, created.Select(item => item.Id).Distinct().Count());
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => manager.PinAsync(MakeCapture(), new(true)));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                manager.UpdateAsync(created[0] with { Zoom = 3 }, new(true)));
            Assert.Equal(before, new PinManager(profile.FullName).History);
            Assert.Empty(profile.GetFiles("*.tmp", SearchOption.AllDirectories));
            Assert.Equal(8, profile.GetFiles("*.bgra", SearchOption.AllDirectories).Length);
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task FailedManifestCommitRollsBackImageAndDoesNotPublishHistory()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var manager = new PinManager(profile.FullName);
            Directory.CreateDirectory(Path.Combine(profile.FullName, "screenshot", "pins.json"));
            var failure = await Record.ExceptionAsync(() => manager.PinAsync(MakeCapture(), default));
            Assert.True(failure is IOException or UnauthorizedAccessException, failure?.ToString());
            Assert.Empty(manager.History);
            Assert.Empty(profile.GetFiles("*", SearchOption.AllDirectories));
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task RejectsInvalidStatePathChangesAndMissingImage()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var manager = new PinManager(profile.FullName);
            var item = await manager.PinAsync(MakeCapture(), default);
            await Assert.ThrowsAsync<ArgumentException>(() => manager.UpdateAsync(item with { Opacity = double.NaN }));
            await Assert.ThrowsAsync<ArgumentException>(() => manager.UpdateAsync(item with { ImagePath = "../escape" }));
            manager.Close(item.Id);
            File.Delete(Path.Combine(profile.FullName, "screenshot", item.ImagePath));
            await Assert.ThrowsAsync<FileNotFoundException>(() => manager.RestoreAsync(item, default));
            Assert.Empty(manager.ActivePins);
            Assert.Equal(item, Assert.Single(manager.History));

            File.WriteAllText(Path.Combine(profile.FullName, "screenshot", "pins.json"),
                JsonSerializer.Serialize(new { History = new[] { item with { ImagePath = "../escape" } }, Open = Array.Empty<Guid>() }));
            Assert.Throws<InvalidDataException>(() => new PinManager(profile.FullName));
        }
        finally { profile.Delete(true); }
    }

    private static CaptureResult MakeCapture() => new(
        TestImages.Make(11, 13, (x, y) => new((byte)x, (byte)y, 115, 161), padding: 4),
        new(-40, 80, 11, 8), CaptureMode.Scrolling, DateTimeOffset.UtcNow);
}
