using YequToolCollection.Contracts;
using YequToolCollection.Features.Clipboard.Core;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal sealed class HostPasteTargets(IForegroundTargetService foreground)
{
    public PasteTarget? Freeze()
    {
        if (foreground.Freeze() is not { } target || !foreground.IsValid(target))
            return null;
        var root = Win32Windows.Root(target.Handle);
        if (root == 0 || Win32Windows.IsShellTransition(root))
            return null;
        var identity = Win32Windows.ProcessIdentity((int)target.ProcessId);
        return new(root, Win32Windows.FocusedChild(root), (int)target.ProcessId, identity.Path)
            { FrozenTarget = target };
    }

    public bool IsValid(PasteTarget target) =>
        target.FrozenTarget is { } original && foreground.IsValid(original) &&
        target.RootWindow == Win32Windows.Root(original.Handle) &&
        Win32Windows.ProcessId(target.RootWindow) == target.ProcessId;
}
