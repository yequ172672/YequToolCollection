using System.Runtime;

namespace YequToolCollection.UI;

/// <summary>
/// Schedules a debounced, LOH-compacting full GC after large bitmap operations
/// (such as closing screenshot editors/pins or capturing clipboard images) so
/// fragmented large-object regions can be decommitted back to Windows.
/// </summary>
public static class MemoryTrim
{
    private const long DefaultThresholdBytes = 64L * 1024 * 1024;
    private static readonly object Gate = new();
    private static readonly Timer DebounceTimer = new(OnTimer, null, Timeout.Infinite, Timeout.Infinite);
    private static bool pendingForce;
    private static long pendingThreshold = DefaultThresholdBytes;
    private static int running;

    public static void Schedule(TimeSpan? delay = null, bool force = false, long minManagedBytes = DefaultThresholdBytes)
    {
        int dueMs = (int)Math.Clamp((delay ?? TimeSpan.FromSeconds(2)).TotalMilliseconds, 250, 60_000);
        lock (Gate)
        {
            pendingForce |= force;
            pendingThreshold = Math.Min(pendingThreshold, minManagedBytes);
            DebounceTimer.Change(dueMs, Timeout.Infinite);
        }
    }

    private static void OnTimer(object? _)
    {
        bool force;
        long threshold;
        lock (Gate)
        {
            force = pendingForce;
            threshold = pendingThreshold;
            pendingForce = false;
            pendingThreshold = DefaultThresholdBytes;
        }

        if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
            return;

        try
        {
            if (!force && GC.GetTotalMemory(forceFullCollection: false) < threshold)
                return;

            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }
        finally
        {
            Interlocked.Exchange(ref running, 0);
        }
    }
}
