using YequToolCollection.Contracts;

namespace YequToolCollection.Windows;

public readonly record struct KeyDecision(bool Suppress = false, ShellGesture? Activate = null, bool MaskWinRelease = false);

/// <summary>Win-down is always forwarded so unrelated Windows shortcuts retain their native ordering.</summary>
public sealed class KeyboardGestureState
{
    private const int LeftWin = 0x5b, RightWin = 0x5c, V = 0x56;
    private static readonly int[] NonWinModifiers = [0x10, 0xA0, 0xA1, 0x11, 0xA2, 0xA3, 0x12, 0xA4, 0xA5];
    private static readonly int[] SidedNonWinModifiers = [0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5];
    private readonly HashSet<int> down = [];
    private bool candidate, consumedV, maskRelease;
    private bool WinDown => down.Contains(LeftWin) || down.Contains(RightWin);
    private bool NonWinModifierDown() => NonWinModifiers.Any(down.Contains);

    public void CancelCandidate() => candidate = false;

    public void Reset()
    {
        down.Clear();
        candidate = consumedV = maskRelease = false;
    }

    public void Reconcile(Func<int, bool> isDown)
    {
        foreach (int vk in down.ToArray())
        {
            if (vk == V && consumedV) continue;
            if (!isDown(vk)) down.Remove(vk);
        }
        if (!WinDown)
        {
            candidate = false;
            maskRelease = false;
        }
        foreach (int mod in SidedNonWinModifiers)
        {
            if (!down.Contains(mod) && isDown(mod)) down.Add(mod);
        }
    }

    public KeyDecision Process(int key, bool pressed, bool injected, bool bareWin, bool winV, bool recording)
    {
        if (injected) return default;
        bool winWasDown = WinDown;
        bool changed = pressed ? down.Add(key) : down.Remove(key);
        if (recording) candidate = false;

        if (key == V && consumedV)
        {
            if (!pressed) consumedV = false;
            return new(Suppress: true);
        }
        if (consumedV && pressed && !WinDown && key is not (LeftWin or RightWin))
        {
            consumedV = false;
            down.Remove(V);
        }
        if (!changed) return default;

        if (key is LeftWin or RightWin)
        {
            if (pressed)
            {
                bool otherWinDown = down.Contains(key == LeftWin ? RightWin : LeftWin);
                candidate = !recording && !otherWinDown && !NonWinModifierDown();
                return default;
            }

            bool activate = candidate && bareWin && !recording;
            candidate = false;
            if (WinDown) return default;
            bool mask = activate || maskRelease;
            maskRelease = false;
            return new(mask, activate ? ShellGesture.BareWin : null, mask);
        }

        if (!pressed || !winWasDown) return default;
        // Each new V press is a shortcut while exactly one Win key is held.
        // A previous chord disqualifies bare Win, but does not disqualify the next Win+V.
        bool onlyOneWinDown = down.Contains(LeftWin) != down.Contains(RightWin);
        bool capture = key == V && winV && !recording && onlyOneWinDown && !NonWinModifierDown();
        candidate = false;
        if (!capture) return default;
        maskRelease = consumedV = true;
        return new(true, ShellGesture.WinV);
    }
}
