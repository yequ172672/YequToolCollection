using HotkeyChord = YequToolCollection.Contracts.Ipc.HotkeyChord;
namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed class HostHotkeys(Func<uint, uint, Action, IDisposable> register, Func<IDisposable> suspend)
{
    public IDisposable Register(string chord, Action invoke)
    {
        if (!HotkeyChord.TryParse(chord, out uint modifiers, out uint key))
            throw new ArgumentException("Invalid hotkey.", nameof(chord));

        return register(modifiers, key, invoke);
    }

    public IDisposable SuspendForRecording() => suspend();
}
