namespace YequToolCollection.Features.Clipboard.Core;

public enum PasteOutcome { Empty, Unavailable, Copied, Pasted, InputRejected }
public enum PasteQueueChangeKind { QueueChanged, Used, Removed }
public sealed record PasteQueueChange(PasteQueueChangeKind Kind, long? Id = null);
public sealed record PasteRequest(PasteTarget? Target, bool Plain = false, bool CopyOnly = false,
    bool Transient = false, PasteMethod? Method = null, Func<CancellationToken, Task>? HidePopup = null);

public sealed class PasteQueueService(
    IHistoryStore history, ISettingsStore settings, IClipboardPort clipboard,
    IPastePayloadResolver payloads, IPasteDispatcher dispatcher, IClipboardPipelineHistory? sessionHistory = null,
    ClipboardEchoGuard? echoes = null, IUiSound? sound = null)
{
    private readonly LinkedList<long> queue = new();
    private readonly object queueLock = new();
    private readonly SemaphoreSlim execution = new(1);

    public event Action<PasteQueueChange>? Changed;

    public IReadOnlyList<long> Items
    {
        get { lock (queueLock) return [.. queue]; }
    }

    public void Enqueue(long id)
    {
        if (id == 0)
            throw new ArgumentOutOfRangeException(nameof(id));
        lock (queueLock)
            queue.AddLast(id);
        Publish(new(PasteQueueChangeKind.QueueChanged, id));
    }

    public long? Pop()
    {
        long id;
        lock (queueLock)
        {
            if (queue.First is not { } first)
                return null;
            id = first.Value;
            queue.RemoveFirst();
        }
        Publish(new(PasteQueueChangeKind.QueueChanged, id));
        return id;
    }

    public void Reset()
    {
        lock (queueLock)
            queue.Clear();
        Publish(new(PasteQueueChangeKind.QueueChanged));
    }

    public void Reorder(int from, int to)
    {
        lock (queueLock)
        {
            if ((uint)from >= (uint)queue.Count || (uint)to >= (uint)queue.Count)
                throw new ArgumentOutOfRangeException(from < 0 || from >= queue.Count ? nameof(from) : nameof(to));
            if (from == to)
                return;
            var nodes = EnumerateNodes().ToArray();
            queue.Remove(nodes[from]);
            if (from < to)
                queue.AddAfter(nodes[to], nodes[from]);
            else
                queue.AddBefore(nodes[to], nodes[from]);
        }
        Publish(new(PasteQueueChangeKind.QueueChanged));

        IEnumerable<LinkedListNode<long>> EnumerateNodes()
        {
            for (var node = queue.First; node is not null; node = node.Next)
                yield return node;
        }
    }

    public Task<PasteOutcome> PasteNextAsync(PasteRequest request, CancellationToken cancellationToken = default) =>
        ExecuteAsync(null, request, cancellationToken);

    public Task<PasteOutcome> PasteAsync(long id, PasteRequest request, CancellationToken cancellationToken = default) =>
        ExecuteAsync(id, request, cancellationToken);

    private async Task<PasteOutcome> ExecuteAsync(long? directId, PasteRequest request, CancellationToken token)
    {
        await execution.WaitAsync(token).ConfigureAwait(false);
        try
        {
            LinkedListNode<long>? next;
            lock (queueLock)
                next = directId is null ? queue.First : null;
            if ((directId ?? next?.Value) is not { } id)
                return PasteOutcome.Empty;

            var store = id < 0 && sessionHistory is not null ? sessionHistory : history;
            var entry = await store.GetAsync(id, token).ConfigureAwait(false);
            if (entry is null || entry.IsUnavailable)
            {
                Remove(next);
                return PasteOutcome.Unavailable;
            }

            var configuration = await settings.LoadAsync(token).ConfigureAwait(false);
            var payload = await payloads.ResolveAsync(entry, request.Plain, token).ConfigureAwait(false);
            var target = request.CopyOnly ? null : request.Target;
            ITransientClipboardWrite? transient = null;
            bool inputSent = false;
            uint? published = null;
            try
            {
                if (request.Transient && target is not null &&
                    clipboard is ITransientClipboardPort transientPort)
                {
                    try { transient = await transientPort.WriteTransientAsync(payload, token).ConfigureAwait(false); }
                    catch (IOException error)
                    {
                        System.Diagnostics.Trace.TraceInformation("Transient paste clipboard snapshot unavailable: {0}", error.GetType().Name);
                    }
                }
                uint sequence = transient?.Sequence ?? await clipboard.WriteAsync(payload, token).ConfigureAwait(false);
                published = sequence;
                echoes?.Remember(sequence, payload, configuration.Enabled("app.sequential_mode") ? target : null);
                if (target is null)
                {
                    sound?.Play(UiSoundKind.Copy, configuration);
                    Remove(next);
                    return PasteOutcome.Copied;
                }

                // The foreground popup can grant activation to the target. Hiding it first lets
                // Windows activate an unrelated window and takes that permission away.
                if (!await dispatcher.PasteAsync(target,
                    request.Method ?? configuration.ConfiguredPasteMethod, sequence,
                    entry.ContentType.IsText() ? payload.Text : null, token).ConfigureAwait(false))
                    return PasteOutcome.InputRejected;

                inputSent = true;
                sound?.Play(UiSoundKind.Paste, configuration);
                Remove(next);
                // Input was sent. Cancellation can no longer undo it.
                bool deleted = await store.CompletePasteAsync(id, configuration.Enabled("app.move_to_top_after_paste"),
                    configuration.Enabled("app.delete_after_paste")).ConfigureAwait(false);
                Publish(new(deleted ? PasteQueueChangeKind.Removed : PasteQueueChangeKind.Used, id));
                if (request.HidePopup is not null)
                    await request.HidePopup(CancellationToken.None).ConfigureAwait(false);
                return PasteOutcome.Pasted;
            }
            finally
            {
                if (!inputSent && published is { } sequence)
                    echoes?.CancelEcho(sequence);
                if (inputSent && transient is not null)
                {
                    // The recipient handles the input asynchronously and reads the clipboard later.
                    await Task.Delay(250).ConfigureAwait(false);
                    await transient.RestoreIfCurrentAsync().ConfigureAwait(false);
                }
            }
        }
        finally { execution.Release(); }
    }

    private void Remove(LinkedListNode<long>? next)
    {
        if (next is null)
            return;
        lock (queueLock)
        {
            if (next.List != queue)
                return;
            queue.Remove(next);
        }
        Publish(new(PasteQueueChangeKind.QueueChanged, next.Value));
    }

    private void Publish(PasteQueueChange change)
    {
        if (Changed is not { } handlers)
            return;
        foreach (Action<PasteQueueChange> handler in handlers.GetInvocationList())
        {
            try { handler(change); }
            catch (Exception error) { System.Diagnostics.Trace.TraceError("Paste event subscriber failed: {0}", error.GetType().Name); }
        }
    }
}
