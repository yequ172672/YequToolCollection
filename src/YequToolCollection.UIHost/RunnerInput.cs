using System.Diagnostics;
using Wire = YequToolCollection.Contracts.Ipc;

namespace YequToolCollection.UIHost;

internal sealed class RunnerInput(Func<Wire.InputConfiguration, Task> replace)
{
    private readonly Dictionary<string, (Wire.HotkeyRegistration Key, Action Invoke)> hotkeys = [];
    private readonly Dictionary<string, (Wire.GestureRegistration Gesture, Action Invoke)> gestures = [];
    private int recording;
    private Wire.InputConfiguration yanzi = new([], []);
    private bool closed;
    private readonly AsyncLocal<Wire.InputTriggered?> activation = new();

    public IDisposable Register(uint modifiers, uint key, Action invoke)
    {
        if (modifiers == (uint)Wire.HotkeyModifiers.Win && key == 'V') return Bind("WinV", invoke);
        string id = Guid.NewGuid().ToString("N");
        hotkeys.Add(id, (new(id, (Wire.HotkeyModifiers)modifiers, key), invoke));
        return RegisterAndPublish(() => hotkeys.Remove(id));
    }

    public IDisposable Bind(string gesture, Action invoke)
    {
        string id = Guid.NewGuid().ToString("N");
        gestures.Add(id, (new(id, gesture), invoke));
        return RegisterAndPublish(() => gestures.Remove(id));
    }

    public IDisposable Record()
    {
        recording++;
        return RegisterAndPublish(() => recording--);
    }

    private IDisposable RegisterAndPublish(Action undo)
    {
        try { Publish(); }
        catch { undo(); throw; }
        return new Lease(() =>
        {
            undo();
            try { Publish(); }
            catch (Exception error) { Trace.TraceError(error.ToString()); }
        });
    }

    public Task ReplaceYanziAsync(Wire.InputConfiguration contribution, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Publish(contribution);
        yanzi = contribution;
        return Task.CompletedTask;
    }

    private void Publish() => Publish(yanzi);

    private void Publish(Wire.InputConfiguration contribution)
    {
        if (closed) return;
        replace(new(recording != 0 ? [] : [.. hotkeys.Values.Select(entry => entry.Key), .. contribution.Hotkeys],
            [.. gestures.Values.Select(entry => entry.Gesture), .. contribution.Gestures],
            recording != 0, contribution.MouseHold)).GetAwaiter().GetResult();
    }

    public Wire.InputTriggered? Activation => activation.Value;

    public void Trigger(Wire.InputTriggered input)
    {
        if (closed) return;
        var action = hotkeys.TryGetValue(input.Id, out var key) ? key.Invoke
            : gestures.TryGetValue(input.Id, out var gesture) ? gesture.Invoke : null;
        if (action is null) return;
        var previous = activation.Value;
        activation.Value = input;
        try { action(); }
        finally { activation.Value = previous; }
    }

    public void Close() => closed = true;

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? callback = release;
        public void Dispose() => Interlocked.Exchange(ref callback, null)?.Invoke();
    }
}
