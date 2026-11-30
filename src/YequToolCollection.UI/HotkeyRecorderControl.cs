using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;
using YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.UI;

public sealed partial class HotkeyRecorderControl : UserControl
{
    private readonly TextBlock label = new();
    private readonly Button record = new() { MinWidth = 156 };
    private readonly Button clear = new() { Content = "×" };
    private bool recording;
    private string value = "";
    private string prompt = "", empty = "";

    public HotkeyRecorderControl()
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        buttons.Children.Add(record);
        buttons.Children.Add(clear);
        Content = new StackPanel { Spacing = 4, Children = { label, buttons } };
        record.Click += (_, _) =>
        {
            if (recording) return;
            recording = RecordingChanged?.Invoke(true) ?? true;
            Refresh();
        };
        record.LostFocus += (_, _) => Finish();
        Unloaded += (_, _) => Finish();
        IsEnabledChanged += (_, _) => { if (!IsEnabled) Finish(); };
        record.PreviewKeyDown += Record;
        clear.Click += (_, _) => Commit("");
    }

    public string Value
    {
        get => value;
        set { this.value = value; Refresh(); }
    }

    public Action<string>? ValueCommitted { get; set; }
    public Func<bool, bool>? RecordingChanged { get; set; }
    public bool ModifierOnly { get; set; }

    public void Localize(string header, Func<string, string> text)
    {
        label.Text = header;
        AutomationProperties.SetLabeledBy(record, label);
        AutomationProperties.SetName(clear, text("ClearHotkey"));
        ToolTipService.SetToolTip(clear, text("ClearHotkey"));
        ToolTipService.SetToolTip(record, text("HotkeyHint"));
        prompt = text(ModifierOnly ? "RecordModifier" : "RecordHotkey");
        empty = text("NoHotkey");
        Refresh();
    }

    private void Record(object sender, KeyRoutedEventArgs args)
    {
        if (!recording) return;
        uint modifiers = 0;
        if (Down(VirtualKey.Menu)) modifiers |= 1;
        if (Down(VirtualKey.Control)) modifiers |= 2;
        if (Down(VirtualKey.Shift)) modifiers |= 4;
        if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) modifiers |= 8;
        args.Handled = true;
        if (args.Key == VirtualKey.Escape) { Finish(); return; }
        if (args.KeyStatus.WasKeyDown) return;
        if (ModifierOnly)
        {
            string? modifier = args.Key switch
            {
                VirtualKey.Control or VirtualKey.LeftControl or VirtualKey.RightControl => "Ctrl",
                VirtualKey.Menu or VirtualKey.LeftMenu or VirtualKey.RightMenu => "Alt",
                VirtualKey.Shift or VirtualKey.LeftShift or VirtualKey.RightShift => "Shift",
                VirtualKey.LeftWindows or VirtualKey.RightWindows => "Win",
                _ => null
            };
            if (modifier != null) Commit(modifier);
        }
        else if (HotkeyChord.TryFormat((uint)args.Key, modifiers, out var chord))
            Commit(chord);
    }

    private static bool Down(VirtualKey key) =>
        (InputKeyboardSource.GetKeyStateForCurrentThread(key) & CoreVirtualKeyStates.Down) != 0;

    private void Commit(string chord)
    {
        Finish();
        Value = chord;
        ValueCommitted?.Invoke(chord);
    }

    private void Finish()
    {
        if (!recording) return;
        recording = false;
        RecordingChanged?.Invoke(false);
        Refresh();
    }

    private void Refresh() => record.Content = recording ? prompt : value.Length == 0 ? empty : value;
}
