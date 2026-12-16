using Windows.System;
using YequToolCollection.Features.Screenshot.Models;

namespace YequToolCollection.UIHost;

internal enum EditorCommand { Copy, Save, Undo, Redo, Close }

internal static class ScreenshotEditorShortcuts
{
    public static EditorCommand? Resolve(VirtualKey key, VirtualKeyModifiers modifiers,
        bool textInputFocused = false, bool textInputReadOnly = false) => (key, modifiers) switch
    {
        (VirtualKey.C, VirtualKeyModifiers.Control) => textInputFocused ? null : EditorCommand.Copy,
        (VirtualKey.S, VirtualKeyModifiers.Control) => EditorCommand.Save,
        (VirtualKey.Z, VirtualKeyModifiers.Control) => textInputFocused && !textInputReadOnly ? null : EditorCommand.Undo,
        (VirtualKey.Y, VirtualKeyModifiers.Control) or
        (VirtualKey.Z, VirtualKeyModifiers.Control | VirtualKeyModifiers.Shift) =>
            textInputFocused && !textInputReadOnly ? null : EditorCommand.Redo,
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
