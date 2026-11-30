namespace YequToolCollection.Contracts.Ipc;

[Flags]
public enum HotkeyModifiers : uint { None = 0, Alt = 1, Control = 2, Shift = 4, Win = 8 }

public sealed record HotkeyRegistration(string Id, HotkeyModifiers Modifiers, uint VirtualKey);
public sealed record GestureRegistration(string Id, string Gesture);
public sealed record InputConfiguration(IReadOnlyList<HotkeyRegistration> Hotkeys,
    IReadOnlyList<GestureRegistration> Gestures, bool Recording = false,
    MouseHoldConfiguration? MouseHold = null, long? Revision = null);
public sealed record InputTriggered(string Id, ForegroundTarget? Target);
public sealed record ForegroundTarget(long Handle, uint ProcessId);
public sealed record ForegroundSnapshot(ForegroundTarget? Target);
public sealed record ForegroundValidation(bool Valid);
