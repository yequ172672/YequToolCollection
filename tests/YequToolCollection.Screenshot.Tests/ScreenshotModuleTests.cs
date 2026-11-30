using System.IO;
using Xunit;
using YequToolCollection.Features.Screenshot.Capture;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Screenshot.Tests;

public sealed class ScreenshotModuleTests
{
    [Fact]
    public void ScreenshotCoreDoesNotReferenceDesktopUiFrameworks()
    {
        var references = typeof(Features.Screenshot.ScreenshotModule).Assembly.GetReferencedAssemblies();
        Assert.DoesNotContain(references, reference => reference.Name is "PresentationCore" or "PresentationFramework"
            or "WindowsBase" or "System.Windows.Forms" or "YequToolCollection.UI" or "YequToolCollection.Contracts"
            || reference.Name?.StartsWith("Microsoft.UI", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void BgraStorageSupportsRowPaddingAndChecksItsBounds()
    {
        var pixels = new byte[24];
        var image = new BgraImage(pixels, 2, 2, 12, 120, 144);
        Assert.Same(pixels, image.Pixels);
        Assert.Equal(12, image.Stride);
        Assert.Equal(144, image.DpiY);
        Assert.Throws<ArgumentException>(() => new BgraImage(new byte[23], 2, 2, 12));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BgraImage(pixels, 2, 2, 7));
    }

    [Fact]
    public void NativeExportsRejectUnknownBackendAndSelectorFlags()
    {
        // Exercise both real x64 exports without accessing the interactive desktop.
        Assert.Throws<ArgumentException>(() => NativeCaptureBridge.Capture(
            new PixelRect(-7, 2, 1, 1), (CaptureBackend)uint.MaxValue, default));
        Assert.Throws<ArgumentException>(() => NativeCaptureBridge.Select((SelectorOptions)uint.MaxValue, default));
    }

    [Fact]
    public async Task SettingsRoundTripAndCanceledSavePreservesPreviousFile()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ScreenshotSettingsStore(profile.FullName);
            Directory.CreateDirectory(Path.Combine(profile.FullName, "screenshot"));
            await File.WriteAllTextAsync(Path.Combine(profile.FullName, "screenshot", "settings.json"), """{"DelaySeconds":5}""");
            var legacy = store.Load();
            Assert.Equal(6u, legacy.HotkeyModifiers);
            Assert.Equal((uint)'A', legacy.HotkeyKey);
            var expected = legacy with { DelaySeconds = 8, HotkeyModifiers = 3, HotkeyKey = 0x2C, OcrLanguage = "zh-Hant",
                Provider = TranslationProviderKind.DeepL, ProtectedApiKey = "opaque-test-data" };
            await store.SaveAsync(expected, default);
            Assert.True(File.Exists(Path.Combine(profile.FullName, "screenshot", "settings.json")));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SaveAsync(new(), new CancellationToken(true)));
            Assert.Equal(expected, new ScreenshotSettingsStore(profile.FullName).Load());
        }
        finally { profile.Delete(true); }
    }
}
