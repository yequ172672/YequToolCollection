using System.Windows;

namespace YequToolCollection.Contracts;

public enum ThemeMode { System, Light, Dark }
public interface IThemeService
{
    ThemeMode Mode { get; }
    bool IsDark { get; }
    bool HighContrast { get; }
    event Action? ThemeChanged;
}

public interface ILocalizationService
{
    string Language { get; }
    string Text(string key);
    event Action? LanguageChanged;
}

[Flags]
public enum HotkeyModifiers : uint { None = 0, Alt = 1, Control = 2, Shift = 4, Win = 8 }
public readonly record struct Hotkey(HotkeyModifiers Modifiers, uint VirtualKey);
public sealed record HotkeyBinding(Hotkey Gesture, Action Invoke);

public interface IHotkeyService
{
    IDisposable RegisterBatch(IReadOnlyList<HotkeyBinding> bindings);
}

public enum ShellGesture { BareWin, WinV }
public interface IKeyboardArbitrator
{
    IDisposable Bind(ShellGesture gesture, Action invoke);
    IDisposable SuspendForRecording();
}

public readonly record struct ForegroundTarget(nint Handle, uint ProcessId, Guid EditorId = default);
public interface IForegroundTargetService
{
    ForegroundTarget? Freeze();
    bool IsValid(ForegroundTarget target);
    IDisposable RegisterInternalEditable(nint handle);
    IDisposable RegisterInternalEditable(FrameworkElement editor);
}

public interface IWindowManager
{
    Window Show(string id, Func<Window> create);
}

public interface ISettingsNavigator { void Open(string sectionId = "general"); }
public interface IHostLifecycle { void RequestShutdown(); }
public interface IClipboardNotifications { event Action? Updated; }
