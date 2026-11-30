namespace YequToolCollection.Contracts.Ipc;

public sealed record MouseHoldConfiguration(bool Enabled = true, int HoldMilliseconds = 350,
    int DragThresholdPixels = 8, bool ExcludeFullscreen = true, IReadOnlyList<string>? ExcludedProcesses = null);

public sealed record ScreenPoint(int X, int Y);

public sealed record InputSnapshot(long? Revision, bool Recording, bool MouseHoldEnabled, long? Generation = null);

public sealed record GestureStarted(long Generation, ScreenPoint Point, ForegroundTarget Target);
public sealed record GestureShown(long Generation);
public sealed record GestureEnded(long Generation, string Reason, ScreenPoint Point);
public sealed record GestureDismiss(long Generation);
