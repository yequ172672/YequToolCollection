using YequToolCollection.Contracts;
using YequToolCollection.Windows;

namespace YequToolCollection.StartMenu.Tests;

public sealed class StartMenuGestureTests
{
    [Theory]
    [InlineData(0x5b)]
    [InlineData(0x5c)]
    public void BareWinOpensTheMenuOnlyOnRelease(int win)
    {
        var state = new KeyboardGestureState();
        Assert.Equal(default, state.Process(win, true, false, true, false, false));
        Assert.Equal(new KeyDecision(true, ShellGesture.BareWin, true),
            state.Process(win, false, false, true, false, false));
    }

    [Theory]
    [InlineData(0x45, false)]
    [InlineData(0x12, false)]
    [InlineData(0x56, true)]
    public void WinChordsDoNotToggleTheStartMenu(int chord, bool clipboardBound)
    {
        const int win = 0x5b;
        var state = new KeyboardGestureState();
        state.Process(win, true, false, true, clipboardBound, false);
        var keyDown = state.Process(chord, true, false, true, clipboardBound, false);
        Assert.Equal(clipboardBound ? ShellGesture.WinV : (ShellGesture?)null, keyDown.Activate);
        state.Process(chord, false, false, true, clipboardBound, false);
        Assert.Null(state.Process(win, false, false, true, clipboardBound, false).Activate);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void PausedRecordedAndSyntheticWinPressesPassThrough(bool bound, bool recording, bool injected)
    {
        const int win = 0x5b;
        var state = new KeyboardGestureState();
        Assert.Equal(default, state.Process(win, true, injected, bound, false, recording));
        Assert.Equal(default, state.Process(win, false, injected, bound, false, recording));
    }
}