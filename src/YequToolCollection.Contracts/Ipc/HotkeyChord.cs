using System.Globalization;

namespace YequToolCollection.Contracts.Ipc;

public static class HotkeyChord
{
    public static bool TryFormat(uint key, uint modifiers, out string chord)
    {
        chord = "";
        if ((modifiers & ~15u) != 0 || key == 0x7B)
            return false;

        string? primary = key is >= '0' and <= '9' or >= 'A' and <= 'Z'
            ? ((char)key).ToString()
            : Enum.GetName((LegacyKey)key);
        if (primary is null) return false;

        var parts = new List<string>(5);
        if ((modifiers & 2) != 0) parts.Add("Ctrl");
        if ((modifiers & 1) != 0) parts.Add("Alt");
        if ((modifiers & 4) != 0) parts.Add("Shift");
        if ((modifiers & 8) != 0) parts.Add("Win");
        parts.Add(primary);
        chord = string.Join('+', parts);
        return true;
    }

    public static bool TryParse(string chord, out uint modifiers, out uint key)
    {
        modifiers = key = 0;
        string[] parts = chord.Split('+', StringSplitOptions.TrimEntries);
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
            Enum.TryParse<LegacyKey>(tail, true, out var namedKey) && Enum.IsDefined(namedKey))
            key = (uint)namedKey;
        return key is > 0 and < 255 and not 0x7B; // F12 is debugger-reserved.
    }

    // Existing profiles can contain names emitted by WPF's Key enum. Keep their original VK values and aliases.
    private enum LegacyKey : uint
    {
        Cancel = 0x03, Back = 0x08, Tab = 0x09, Clear = 0x0C, Return = 0x0D, Enter = Return,
        Pause = 0x13, Capital = 0x14, CapsLock = Capital, KanaMode = 0x15, HangulMode = KanaMode,
        JunjaMode = 0x17, FinalMode = 0x18, HanjaMode = 0x19, KanjiMode = HanjaMode,
        Escape = 0x1B, ImeConvert, ImeNonConvert, ImeAccept, ImeModeChange,
        Space = 0x20, Prior, PageUp = Prior, Next, PageDown = Next, End, Home, Left, Up, Right, Down,
        Select = 0x29, Print, Execute, Snapshot, PrintScreen = Snapshot, Insert, Delete, Help,
        D0 = 0x30, D1, D2, D3, D4, D5, D6, D7, D8, D9,
        Apps = 0x5D, Sleep = 0x5F,
        NumPad0 = 0x60, NumPad1, NumPad2, NumPad3, NumPad4, NumPad5, NumPad6, NumPad7, NumPad8, NumPad9,
        Multiply, Add, Separator, Subtract, Decimal, Divide,
        F1 = 0x70, F2, F3, F4, F5, F6, F7, F8, F9, F10, F11, F12,
        F13 = 0x7C, F14, F15, F16, F17, F18, F19, F20, F21, F22, F23, F24,
        NumLock = 0x90, Scroll,
        BrowserBack = 0xA6, BrowserForward, BrowserRefresh, BrowserStop, BrowserSearch, BrowserFavorites, BrowserHome,
        VolumeMute, VolumeDown, VolumeUp, MediaNextTrack, MediaPreviousTrack, MediaStop, MediaPlayPause,
        LaunchMail, SelectMedia, LaunchApplication1, LaunchApplication2,
        Oem1 = 0xBA, OemSemicolon = Oem1, OemPlus, OemComma, OemMinus, OemPeriod,
        Oem2, OemQuestion = Oem2, Oem3, OemTilde = Oem3, AbntC1, AbntC2,
        Oem4 = 0xDB, OemOpenBrackets = Oem4, Oem5, OemPipe = Oem5, Oem6, OemCloseBrackets = Oem6,
        Oem7, OemQuotes = Oem7, Oem8, Oem102 = 0xE2, OemBackslash = Oem102, ImeProcessed = 0xE5,
        OemAttn = 0xF0, DbeAlphanumeric = OemAttn, OemFinish, DbeKatakana = OemFinish,
        OemCopy, DbeHiragana = OemCopy, OemAuto, DbeSbcsChar = OemAuto, OemEnlw, DbeDbcsChar = OemEnlw,
        OemBackTab, DbeRoman = OemBackTab, Attn, DbeNoRoman = Attn, CrSel, DbeEnterWordRegisterMode = CrSel,
        ExSel, DbeEnterImeConfigureMode = ExSel, EraseEof, DbeFlushString = EraseEof, Play, DbeCodeInput = Play,
        Zoom, DbeNoCodeInput = Zoom, NoName, DbeDetermineString = NoName, Pa1, DbeEnterDialogConversionMode = Pa1, OemClear
    }
}
