using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class HotkeyRecorder : Button
{
    private readonly SettingField field;
    private bool waiting;

    public HotkeyRecorder(SettingField field)
    {
        this.field = field;
        MinWidth = 156;
        SetResourceReference(StyleProperty, typeof(Button));
        SetResourceReference(ToolTipProperty, "HotkeyHint");
        field.PropertyChanged += FieldChanged;
        UpdateDisplay();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        waiting = true;
        SetResourceReference(BorderBrushProperty, "Accent");
        UpdateDisplay();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        waiting = false;
        ClearValue(BorderBrushProperty);
        UpdateDisplay();
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        var modifiers = Keyboard.Modifiers;
        if (Keyboard.IsKeyDown(Key.LWin) || Keyboard.IsKeyDown(Key.RWin))
            modifiers |= ModifierKeys.Windows;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Tab && modifiers is ModifierKeys.None or ModifierKeys.Shift)
            return;

        e.Handled = true;
        if (key == Key.Escape)
        {
            MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
            return;
        }

        if (!e.IsRepeat && TryFormat(e.Key, e.SystemKey, modifiers, out string chord))
        {
            waiting = false;
            field.Value = chord;
            UpdateDisplay();
        }
    }

    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        base.OnPreviewKeyUp(e);
        if (e.Key == Key.System || e.Key is Key.LeftAlt or Key.RightAlt)
            e.Handled = true;
    }

    internal static bool TryFormat(Key key, Key systemKey, ModifierKeys modifiers, out string chord)
    {
        chord = "";
        key = key == Key.System ? systemKey : key;
        if (key is Key.Escape or Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return false;

        var parts = new List<string>(5);
        if (modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        if (parts.Count == 0)
            return false;

        parts.Add(key is >= Key.D0 and <= Key.D9 ? ((char)('0' + (key - Key.D0))).ToString() : key.ToString());
        return SettingsViewModel.TryNormalizeChord(string.Join('+', parts), out chord);
    }

    private void FieldChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingField.Value))
            UpdateDisplay();
    }

    private void UpdateDisplay()
    {
        if (waiting || field.Value.Length == 0)
            SetResourceReference(ContentProperty, waiting ? "RecordHotkey" : "NoHotkey");
        else
            Content = field.Value;
    }
}
