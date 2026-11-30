using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed class HostPasteTargets(Func<ClipboardForeground?> freeze, Func<ClipboardForeground, bool> isValid)
{
    public PasteTarget? Freeze()
    {
        if (freeze() is not { } target || !isValid(target))
            return null;
        var root = Win32Windows.Root(target.Handle);
        if (root == 0 || Win32Windows.IsShellTransition(root))
            return null;
        var identity = Win32Windows.ProcessIdentity((int)target.ProcessId);
        return new(root, Win32Windows.FocusedChild(root), (int)target.ProcessId, identity.Path)
            { FrozenTarget = target };
    }

    public bool IsValid(PasteTarget target) =>
        target.FrozenTarget is { } original && isValid(original) &&
        target.RootWindow == Win32Windows.Root(original.Handle) &&
        Win32Windows.ProcessId(target.RootWindow) == target.ProcessId;
}
