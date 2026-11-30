using HotkeyChord = YequToolCollection.Contracts.Ipc.HotkeyChord;
using YequToolCollection.Features.Clipboard.Infrastructure;
using Xunit;

namespace YequToolCollection.Clipboard.Tests;

public sealed class HotkeyRecorderTests
{
    [Theory]
    [InlineData(0x56u, 0u, "V")]
    [InlineData(0x1Bu, 2u, "Ctrl+Escape")]
    [InlineData(0x70u, 0u, "F1")]
    [InlineData(0x56u, 3u, "Ctrl+Alt+V")]
    [InlineData(0x56u, 8u, "Win+V")]
    [InlineData(0x24u, 1u, "Alt+Home")]
    [InlineData(0x70u, 4u, "Shift+F1")]
    [InlineData(0x37u, 2u, "Ctrl+7")]
    public void FormatsChord(uint key, uint modifiers, string expected)
    {
        Assert.True(HotkeyChord.TryFormat(key, modifiers, out var chord));
        Assert.Equal(expected, chord);
        Assert.True(HotkeyChord.TryParse(chord, out uint parsedModifiers, out uint parsedKey));
        Assert.Equal(modifiers, parsedModifiers);
        Assert.Equal(key, parsedKey);
    }

    [Theory]
    [InlineData(0xA4u, 1u)]
    [InlineData(0xA3u, 2u)]
    [InlineData(0xA0u, 4u)]
    [InlineData(0x5Bu, 8u)]
    [InlineData(0x5Cu, 8u)]
    [InlineData(0x7Bu, 2u)]
    public void IgnoresIncompleteOrReservedPrimaryKeys(uint key, uint modifiers) =>
        Assert.False(HotkeyChord.TryFormat(key, modifiers, out _));
}
