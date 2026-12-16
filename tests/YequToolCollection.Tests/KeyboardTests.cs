using YequToolCollection.Contracts;
using YequToolCollection.Windows;
using Xunit;

namespace YequToolCollection.Tests;

public class KeyboardTests
{
    private readonly KeyboardGestureState state = new();
    private KeyDecision Key(int vk, bool down = true, bool injected = false, bool recording = false) =>
        state.Process(vk, down, injected, true, true, recording);

    [Theory]
    [InlineData(0x5b)]
    [InlineData(0x5c)]
    public void BareWinFiresOnceOnRelease(int win)
    {
        Assert.Equal(default, Key(win));
        Assert.Equal(default, Key(win));
        Assert.Equal(new(true, ShellGesture.BareWin, true), Key(win, false));
        Assert.Equal(default, Key(win, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WinVConsumesBothEdgesAndRepeatWithoutOpeningStart(bool releaseWinFirst)
    {
        Key(0x5b);
        Assert.Equal(new(true, ShellGesture.WinV), Key(0x56));
        Assert.Equal(new(Suppress: true), Key(0x56));
        if (!releaseWinFirst) Assert.Equal(new(Suppress: true), Key(0x56, false));
        Assert.Equal(new(true, MaskWinRelease: true), Key(0x5b, false));
        if (releaseWinFirst) Assert.Equal(new(Suppress: true), Key(0x56, false));
    }

    [Fact]
    public void NewVPressWorksWhileWinRemainsHeldAcrossChords()
    {
        Key(0x5b);
        Key(0x45);
        Key(0x45, false);
        for (int i = 0; i < 2; i++)
        {
            Assert.Equal(new(true, ShellGesture.WinV), Key(0x56));
            Assert.Equal(new(Suppress: true), Key(0x56, false));
        }
        Assert.Equal(new(true, MaskWinRelease: true), Key(0x5b, false));
    }

    [Fact]
    public void WinEPassesThroughAndDisqualifiesBareWin()
    {
        foreach (var (key, down) in new[] { (0x5b, true), (0x45, true), (0x45, false), (0x5b, false) })
            Assert.Equal(default, Key(key, down));
    }

    [Fact]
    public void OtherHeldModifiersAndBothWinKeysDisqualifyGesture()
    {
        foreach (var key in new[] { 0xa2, 0x5b, 0x56 }) Assert.Equal(default, Key(key));
        foreach (var key in new[] { 0x56, 0x5b, 0xa2 }) Assert.Equal(default, Key(key, false));
        Key(0x5b);
        Key(0x5c);
        Assert.Equal(default, Key(0x5b, false));
        Assert.Equal(default, Key(0x5c, false));
    }

    [Fact]
    public void InjectedEventsDoNotChangePhysicalState()
    {
        Key(0x5c);
        Assert.Equal(default, Key(0x56, injected: true));
        Assert.Equal(default, Key(0x5c, false, injected: true));
        Assert.Equal(ShellGesture.BareWin, Key(0x5c, false).Activate);
    }

    [Fact]
    public void RecorderOrUnboundGestureLeavesNativeInputAvailable()
    {
        Key(0x5c);
        state.CancelCandidate();
        Assert.Equal(default, Key(0x5c, false));
        Assert.Equal(default, Key(0x5b, recording: true));
        Assert.Equal(default, Key(0x56, recording: true));
        Assert.Equal(default, Key(0x56, false));
        Assert.Equal(default, Key(0x5b, false));
        Assert.Equal(default, state.Process(0x5b, true, false, false, false, false));
        Assert.Equal(default, state.Process(0x5b, false, false, false, false, false));
    }

    [Fact]
    public void TypingRolloverStillInterceptsBareWin()
    {
        Assert.Equal(default, Key('A'));
        Assert.Equal(default, Key(0x5b));
        Assert.Equal(default, Key('A', down: false));
        Assert.Equal(new(true, ShellGesture.BareWin, true), Key(0x5b, down: false));
    }

    [Fact]
    public void ReconcileClearsStuckKeysAndAllowsCleanBareWinAndPlainV()
    {
        Key(0x5b);
        Key('L');
        state.Reconcile(_ => false);

        Assert.Equal(default, Key(0x56));
        Assert.Equal(default, Key(0x56, down: false));

        Assert.Equal(default, Key(0x5b));
        Assert.Equal(new(true, ShellGesture.BareWin, true), Key(0x5b, down: false));

        Key(0xa4); // VK_LMENU stuck
        state.Reconcile(_ => false);
        Key(0x5b);
        Assert.Equal(new(true, ShellGesture.WinV), Key(0x56));
        Assert.Equal(new(true, MaskWinRelease: true), Key(0x5b, down: false));
        Assert.Equal(default, Key('K'));
        Assert.Equal(default, Key('K', down: false));
        Assert.Equal(default, Key(0x56));
        Assert.Equal(default, Key(0x56, down: false));

        state.Reset();
        Key(0x5b);
        Assert.Equal(new(true, ShellGesture.BareWin, true), Key(0x5b, down: false));
    }
}
