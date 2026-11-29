using System.ComponentModel;
using YequToolCollection.Contracts;
using YequToolCollection.Windows;
using Xunit;

namespace YequToolCollection.Tests;

public class HotkeyTests
{
    private sealed class Backend : IHotkeyBackend
    {
        public HashSet<int> Active { get; } = [];
        public List<uint> Attempts { get; } = [];
        public bool Register(int id, Hotkey gesture)
        {
            Attempts.Add(gesture.VirtualKey);
            return gesture.VirtualKey != 0x43 && Active.Add(id);
        }
        public void Unregister(int id) => Assert.True(Active.Remove(id));
    }

    private static HotkeyBinding Bind(uint key) => new(new(HotkeyModifiers.Control, key), () => { });

    [Fact]
    public void DetectsInProcessDuplicatesBeforeCallingWindows()
    {
        var backend = new Backend();
        using var manager = new UnifiedHotkeyManager(backend);
        using var first = manager.RegisterBatch([Bind(65)]);
        Assert.Throws<InvalidOperationException>(() => manager.RegisterBatch([Bind(66), Bind(65)]));
        Assert.Throws<InvalidOperationException>(() => manager.RegisterBatch([Bind(66), Bind(66)]));
        Assert.Equal(new uint[] { 65 }, backend.Attempts);
    }

    [Fact]
    public void NativeConflictRollsBackOnlyTheFailedBatchAndAllowsRetry()
    {
        var backend = new Backend();
        using var manager = new UnifiedHotkeyManager(backend);
        using var first = manager.RegisterBatch([Bind(65)]);
        var previous = Assert.Single(backend.Active);
        Assert.Throws<Win32Exception>(() => manager.RegisterBatch([Bind(66), Bind(67)]));
        Assert.Equal(previous, Assert.Single(backend.Active));
        using (manager.RegisterBatch([Bind(66)])) Assert.Equal(2, backend.Active.Count);
        Assert.Equal(previous, Assert.Single(backend.Active));
    }
}
