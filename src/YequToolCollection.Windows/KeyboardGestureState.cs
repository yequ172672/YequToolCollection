using YequToolCollection.Contracts;

namespace YequToolCollection.Windows;

public readonly record struct KeyDecision(bool Suppress = false, ShellGesture? Activate = null, bool MaskWinRelease = false);

/// <summary>Win-down is always forwarded so unrelated Windows shortcuts retain their native ordering.</summary>
public sealed class KeyboardGestureState
{
    private const int LeftWin = 0x5b, RightWin = 0x5c, V = 0x56;
    private readonly HashSet<int> down = [];
    private bool candidate, consumedV, maskRelease;
    private bool WinDown => down.Contains(LeftWin) || down.Contains(RightWin);

    public void CancelCandidate() => candidate = false;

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
        if (!changed) return default;

        if (key is LeftWin or RightWin)
        {
            if (pressed)
            {
                candidate = down.Count == 1 && !recording;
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
        bool capture = down.Count == 2 && key == V && winV && !recording;
        candidate = false;
        if (!capture) return default;
        maskRelease = consumedV = true;
        return new(true, ShellGesture.WinV);
    }
}
