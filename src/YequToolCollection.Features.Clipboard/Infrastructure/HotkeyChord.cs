using System.Globalization;
using System.Windows.Input;

namespace YequToolCollection.Features.Clipboard.Infrastructure;

internal static class HotkeyChord
{
    internal static bool TryParse(string chord, out uint modifiers, out uint key, bool allowBare = false)
    {
        modifiers = key = 0;
        string[] parts = chord.Split('+', StringSplitOptions.TrimEntries);
        if (!allowBare && parts.Length < 2)
            return false;
        foreach (var part in parts[..^1])
        {
            uint flag = part.ToUpperInvariant() switch
            {
                "ALT" => 1, "CTRL" or "CONTROL" => 2, "SHIFT" => 4, "WIN" or "WINDOWS" or "SUPER" => 8, _ => 0
            };
            if (flag == 0 || (modifiers & flag) != 0)
                return false;
            modifiers |= flag;
        }

        string tail = parts[^1];
        if (tail.StartsWith("VK_", StringComparison.OrdinalIgnoreCase) && tail.Length == 5 &&
            uint.TryParse(tail.AsSpan(3), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint virtualKey))
            key = virtualKey;
        else if (tail.Length == 1 && char.IsAsciiLetterOrDigit(tail[0]))
            key = char.ToUpperInvariant(tail[0]);
        else if (tail.Length > 0 && char.IsAsciiLetter(tail[0]) &&
            Enum.TryParse<Key>(tail, true, out var wpfKey) && Enum.IsDefined(wpfKey) &&
            wpfKey is not (Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin))
            key = (uint)KeyInterop.VirtualKeyFromKey(wpfKey);
        return key is > 0 and < 255 and not 0x7B; // F12 is debugger-reserved.
    }
}
