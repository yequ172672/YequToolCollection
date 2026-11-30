using Windows.System;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

internal enum EditorCommand { Copy, Save, Undo, Redo, Close }

internal static class ScreenshotEditorShortcuts
{
    public static EditorCommand? Resolve(VirtualKey key, VirtualKeyModifiers modifiers) => (key, modifiers) switch
    {
        (VirtualKey.C, VirtualKeyModifiers.Control) => EditorCommand.Copy,
        (VirtualKey.S, VirtualKeyModifiers.Control) => EditorCommand.Save,
        (VirtualKey.Z, VirtualKeyModifiers.Control) => EditorCommand.Undo,
        (VirtualKey.Y, VirtualKeyModifiers.Control) or
        (VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift) => EditorCommand.Redo,
        (VirtualKey.Escape, VirtualKeyModifiers.None) => EditorCommand.Close,
        _ => null
    };

    public static async Task ExecuteAsync(EditorCommand command, Func<BgraImage> render,
        Func<BgraImage, Task> copy, Func<BgraImage, Task<bool>> save, Action undo, Action redo, Action close)
    {
        switch (command)
        {
            case EditorCommand.Copy:
                await copy(render());
                close();
                break;
            case EditorCommand.Save:
                if (await save(render())) close();
                break;
            case EditorCommand.Undo: undo(); break;
            case EditorCommand.Redo: redo(); break;
            case EditorCommand.Close: close(); break;
        }
    }
}
