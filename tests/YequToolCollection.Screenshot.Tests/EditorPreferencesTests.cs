using Xunit;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;
using YequToolCollection.UIHost;

namespace YequToolCollection.Screenshot.Tests;

public sealed class EditorPreferencesTests
{
    [Theory]
    [InlineData("Arrow")]
    [InlineData("SelectMove")]
    [InlineData("Crop")]
    public async Task EditorPreferencesRoundTripAlongsideCaptureSettings(string tool)
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ScreenshotSettingsStore(profile.FullName);
            var previousCaptureSettings = new ScreenshotSettings { HotkeyKey = 0, SaveFolder = "images" };
            await store.SaveAsync(previousCaptureSettings, default);
            Assert.Equal(new ScreenshotEditorPreferences(), store.LoadEditorPreferences());

            var editor = new ScreenshotEditorPreferences
            {
                WindowWidth = 812.5,
                WindowHeight = 503,
                LastTool = tool,
                LastColor = new(225, 95, 15, 155),
                LastThickness = 16
            };
            store.SaveEditorPreferences(editor);
            Assert.Equal(previousCaptureSettings, store.Load());

            var newCaptureSettings = previousCaptureSettings with { DelaySeconds = 9 };
            await store.SaveAsync(newCaptureSettings, default);
            var reopened = new ScreenshotSettingsStore(profile.FullName);
            Assert.Equal(newCaptureSettings, reopened.Load());
            Assert.Equal(editor, reopened.LoadEditorPreferences());

            var resized = editor with { WindowWidth = 650 };
            reopened.SaveEditorPreferences(resized);
            Assert.Equal(resized, store.LoadEditorPreferences());
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public void InvalidEditorFieldsFallBackIndividually()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ScreenshotSettingsStore(profile.FullName);
            store.SaveEditorPreferences(new()
            {
                WindowWidth = -1, WindowHeight = 400, LastTool = "Unknown",
                LastThickness = 7, LastColor = new(1, 2, 3)
            });
            Assert.Equal(new ScreenshotEditorPreferences { WindowHeight = 400, LastColor = new(1, 2, 3) },
                store.LoadEditorPreferences());
        }
        finally { profile.Delete(true); }
    }

    [Theory]
    [InlineData(1.25, 1000, 800, 563, 120)]
    [InlineData(1.25, 700, 700, 563, 20)]
    [InlineData(2, 700, 700, 600, 20)]
    public void RestoredSizeIsScaledCenteredAndClamped(double scale, int workWidth,
        int expectedWidth, int expectedHeight, int expectedX)
    {
        var result = ScreenshotEditorPlacement.CenterInWorkArea(new(20, 40, workWidth, 600),
            new() { WindowWidth = 640, WindowHeight = 450.4 }, scale);
        Assert.Equal(expectedWidth, result.Width);
        Assert.Equal(expectedHeight, result.Height);
        Assert.Equal(expectedX, result.X);
        Assert.Equal(40 + (600 - expectedHeight) / 2, result.Y);
    }
}
