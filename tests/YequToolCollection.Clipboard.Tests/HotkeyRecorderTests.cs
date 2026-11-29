using System.Windows.Input;
using YequToolCollection.Features.Clipboard.App;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class HotkeyRecorderTests
{
    [Theory]
    [InlineData(Key.System, Key.V, ModifierKeys.Control | ModifierKeys.Alt, "Ctrl+Alt+V")]
    [InlineData(Key.V, Key.None, ModifierKeys.Windows, "Win+V")]
    [InlineData(Key.System, Key.Home, ModifierKeys.Alt, "Alt+Home")]
    [InlineData(Key.F1, Key.None, ModifierKeys.Shift, "Shift+F1")]
    [InlineData(Key.D7, Key.None, ModifierKeys.Control, "Ctrl+7")]
    public void FormatsChord(Key key, Key systemKey, ModifierKeys modifiers, string expected)
    {
        Assert.True(HotkeyRecorder.TryFormat(key, systemKey, modifiers, out var chord));
        Assert.Equal(expected, chord);
    }

    [Theory]
    [InlineData(Key.Escape, Key.None, ModifierKeys.None)]
    [InlineData(Key.Escape, Key.None, ModifierKeys.Control)]
    [InlineData(Key.V, Key.None, ModifierKeys.None)]
    [InlineData(Key.System, Key.LeftAlt, ModifierKeys.Alt)]
    [InlineData(Key.RightCtrl, Key.None, ModifierKeys.Control)]
    [InlineData(Key.LeftShift, Key.None, ModifierKeys.Shift)]
    [InlineData(Key.LWin, Key.None, ModifierKeys.Windows)]
    [InlineData(Key.RWin, Key.None, ModifierKeys.Windows)]
    [InlineData(Key.F12, Key.None, ModifierKeys.Control)]
    public void IgnoresIncompleteOrReservedPrimaryKeys(Key key, Key systemKey, ModifierKeys modifiers) =>
        Assert.False(HotkeyRecorder.TryFormat(key, systemKey, modifiers, out _));
}
