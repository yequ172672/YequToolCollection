using YequToolCollection.Contracts;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed class HostHotkeys(ModuleContext context)
{
    public IDisposable Register(string chord, Action invoke)
    {
        if (!HotkeyChord.TryParse(chord, out uint modifiers, out uint key))
            throw new ArgumentException("Invalid hotkey.", nameof(chord));

        return modifiers == (uint)HotkeyModifiers.Win && key == 'V'
            ? context.Keyboard.Bind(ShellGesture.WinV, invoke)
            : context.Hotkeys.RegisterBatch([new(new((HotkeyModifiers)modifiers, key), invoke)]);
    }

    public IDisposable SuspendForRecording() => context.Keyboard.SuspendForRecording();
}
