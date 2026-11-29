using System.Windows;
using YequToolCollection.Contracts;
using ThemeMode = YequToolCollection.Contracts.ThemeMode;

namespace YequToolCollection.Clipboard.Tests;

internal sealed class ModuleTestHost : IHotkeyService, IKeyboardArbitrator, IForegroundTargetService,
    IWindowManager, ISettingsNavigator, IHostLifecycle, IClipboardNotifications, IThemeService, ILocalizationService
{
    public Dictionary<Hotkey, Action> Hotkeys { get; } = [];
    public Dictionary<ShellGesture, Action> Shell { get; } = [];
    public Hotkey? Rejected { get; set; }
    public int Suspensions { get; private set; }
    public int Releases { get; private set; }
    public int ClipboardSubscribers => updated?.GetInvocationList().Length ?? 0;
    public string? Section { get; private set; }
    public int Freezes { get; private set; }

    public ModuleContext Context(string directory, IThemeService? theme = null, ILocalizationService? localization = null) =>
        new(directory, theme ?? this, localization ?? this, this, this, this, this, this, this, this);

    public IDisposable RegisterBatch(IReadOnlyList<HotkeyBinding> bindings)
    {
        var chordSet = Hotkeys.Keys.ToHashSet();
        if (bindings.Any(binding => binding.Gesture == Rejected || !chordSet.Add(binding.Gesture)))
            throw new InvalidOperationException("The shortcut is already registered.");
        foreach (var binding in bindings)
            Hotkeys.Add(binding.Gesture, binding.Invoke);
        return new Lease(() =>
        {
            foreach (var binding in bindings)
            {
                Hotkeys.Remove(binding.Gesture);
                Releases++;
            }
        });
    }

    public IDisposable Bind(ShellGesture gesture, Action invoke)
    {
        if (!Shell.TryAdd(gesture, invoke))
            throw new InvalidOperationException("The shell gesture is already registered.");
        return new Lease(() => Shell.Remove(gesture));
    }

    public IDisposable SuspendForRecording()
    {
        Suspensions++;
        return new Lease(() => Suspensions--);
    }

    public ForegroundTarget? Freeze()
    {
        Freezes++;
        return null;
    }

    public bool IsValid(ForegroundTarget target) => false;
    public IDisposable RegisterInternalEditable(nint handle) => throw new NotSupportedException();
    public IDisposable RegisterInternalEditable(FrameworkElement editor) => throw new NotSupportedException();
    public Window Show(string id, Func<Window> create) => throw new NotSupportedException();
    public void Open(string sectionId) => Section = sectionId;
    public void RequestShutdown() => throw new NotSupportedException();

    private Action? updated;
    public event Action? Updated { add => updated += value; remove => updated -= value; }

    public ThemeMode Mode => ThemeMode.Light;
    public bool IsDark => false;
    public bool HighContrast => false;
    public event Action? ThemeChanged { add { } remove { } }
    public string Language => "en";
    public string Text(string key) => key;
    public event Action? LanguageChanged { add { } remove { } }

    private sealed class Lease(Action release) : IDisposable
    {
        private Action? action = release;
        public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
    }
}
