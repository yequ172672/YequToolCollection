using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Windows.System;
using Xunit;
using YequToolCollection.Features.Screenshot.Annotation;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Pin;
using YequToolCollection.UIHost;

namespace YequToolCollection.Screenshot.Tests;

public sealed class EditorShortcutTests
{
    [Theory]
    [InlineData(VirtualKey.C)]
    [InlineData(VirtualKey.S)]
    public async Task CopyAndSaveCloseAfterExportingEveryAnnotation(VirtualKey key)
    {
        var source = TestImages.Make(260, 40, (x, y) => TestImages.Gray((byte)((x * 13 + y * 59) % 255)));
        var document = new AnnotationDocument(source);
        int x = 4;
        foreach (var tool in Enum.GetValues<AnnotationTool>())
        {
            var before = document.Render();
            document.Apply(new Annotation(tool, [new(x, 4), new(x + 20, 27)], new(0, 0, 255), 6, "A", 1));
            Assert.False(before.Pixels.SequenceEqual(document.Render().Pixels), tool.ToString());
            x += 25;
        }
        var expected = document.Render();
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            int closed = 0;
            byte[]? exported = null;
            var command = ScreenshotEditorShortcuts.Resolve(key, VirtualKeyModifiers.Control);
            Assert.NotNull(command);
            await ScreenshotEditorShortcuts.ExecuteAsync(command.Value, document.Render, async image =>
            {
                Assert.Equal(VirtualKey.C, key);
                DataPackage? clipboard = null;
                await ScreenshotSession.ExportAsync(image, new() { CopyToClipboard = true }, default,
                    package => clipboard = package);
                var reference = await clipboard!.GetView().GetBitmapAsync();
                using var stream = await reference.OpenReadAsync();
                exported = await DecodeAsync(stream);
            }, async image =>
            {
                Assert.Equal(VirtualKey.S, key);
                await ScreenshotSession.ExportAsync(image, new() { CopyToClipboard = false, SaveFolder = dir.FullName }, default);
                using var file = File.OpenRead(Assert.Single(Directory.GetFiles(dir.FullName, "*.png")));
                using var stream = file.AsRandomAccessStream();
                exported = await DecodeAsync(stream);
                return true;
            }, Unexpected, Unexpected, () => { Assert.Equal(expected.Pixels, exported); closed++; });
            Assert.Equal(1, closed);
            var pins = new PinManager(dir.FullName);
            var pin = await pins.PinAsync(new(expected, new(0, 0, source.Width, source.Height),
                CaptureMode.Region, DateTimeOffset.UtcNow), default);
            Assert.Equal(expected.Pixels, (await pins.ReadImageAsync(pin.Id)).Pixels);
        }
        finally { dir.Delete(true); }
    }

    private static void Unexpected() => Assert.Fail("Unexpected editor action");

    private static async Task<byte[]> DecodeAsync(IRandomAccessStream stream)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return data.DetachPixelData();
    }

    [Fact]
    public async Task CancelAndFailureKeepTheEditorOpen()
    {
        var image = TestImages.Solid(2, 2, TestImages.Gray(255));
        Task Run(EditorCommand command) => ScreenshotEditorShortcuts.ExecuteAsync(command, () => image,
            _ => throw new IOException(), _ => Task.FromResult(false), Unexpected, Unexpected, Unexpected);
        await Run(EditorCommand.Save);
        await Assert.ThrowsAsync<IOException>(() => Run(EditorCommand.Copy));
    }

    [Fact]
    public void NavigationKeysUseExactModifierCombinations()
    {
        Assert.Equal(EditorCommand.Undo, ScreenshotEditorShortcuts.Resolve(VirtualKey.Z, VirtualKeyModifiers.Control));
        Assert.Equal(EditorCommand.Redo, ScreenshotEditorShortcuts.Resolve(VirtualKey.Y, VirtualKeyModifiers.Control));
        Assert.Equal(EditorCommand.Redo, ScreenshotEditorShortcuts.Resolve(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift));
        Assert.Equal(EditorCommand.Close, ScreenshotEditorShortcuts.Resolve(VirtualKey.Escape, 0));
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.C, 0));
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.S, VirtualKeyModifiers.Control | VirtualKeyModifiers.Menu));
    }

    [Fact]
    public void TextInputFocusRoutesCopyAndEditingShortcutsToTextControls()
    {
        // Read-only result box (QR / OCR): let Ctrl+C copy text, keep Undo/Redo/Save/Close on editor.
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.C, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: true));
        Assert.Equal(EditorCommand.Save, ScreenshotEditorShortcuts.Resolve(VirtualKey.S, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: true));
        Assert.Equal(EditorCommand.Undo, ScreenshotEditorShortcuts.Resolve(VirtualKey.Z, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: true));
        Assert.Equal(EditorCommand.Redo, ScreenshotEditorShortcuts.Resolve(VirtualKey.Y, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: true));
        Assert.Equal(EditorCommand.Close, ScreenshotEditorShortcuts.Resolve(VirtualKey.Escape, 0, textInputFocused: true, textInputReadOnly: true));

        // Editable text box (annotation text): let text box handle Ctrl+C / Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z.
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.C, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: false));
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.Z, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: false));
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.Y, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: false));
        Assert.Null(ScreenshotEditorShortcuts.Resolve(VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift, textInputFocused: true, textInputReadOnly: false));
        Assert.Equal(EditorCommand.Save, ScreenshotEditorShortcuts.Resolve(VirtualKey.S, VirtualKeyModifiers.Control, textInputFocused: true, textInputReadOnly: false));
        Assert.Equal(EditorCommand.Close, ScreenshotEditorShortcuts.Resolve(VirtualKey.Escape, 0, textInputFocused: true, textInputReadOnly: false));
    }
}
