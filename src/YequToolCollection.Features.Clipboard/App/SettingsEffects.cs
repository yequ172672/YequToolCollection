using System.ComponentModel;
using System.Diagnostics;
using YequToolCollection.Features.Clipboard.Core;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Features.Clipboard.App;

internal sealed class SettingsEffects(HostHotkeys hotkeys, Action<string> pressed,
    Func<IReadOnlyDictionary<string, string>, Task<Func<Task>?>> stageServices,
    Action<bool> suspendItemHotkeys) : IDisposable
{
    internal const string QuickPastePrefix = "quick-paste-";
    private AppSettings current = new();
    private readonly Dictionary<string, (string Chord, IDisposable Lease)> registered = new(StringComparer.Ordinal);
    private IDisposable? recording;
    private bool disposed;
    private KeyValuePair<string, string>[] beforeRecording = [];

    internal static bool AffectsHotkeys(IReadOnlyDictionary<string, string> changes) =>
        SettingsViewModel.Hotkeys.Any(changes.ContainsKey) ||
        changes.ContainsKey(SettingsViewModel.WinV) || changes.ContainsKey(SettingsViewModel.SequentialMode) ||
        changes.ContainsKey(SettingsViewModel.QuickModifier);

    internal static IEnumerable<KeyValuePair<string, string>> DesiredHotkeys(AppSettings settings)
    {
        foreach (string key in SettingsViewModel.Hotkeys)
        {
            if (key == SettingsViewModel.Sequential && !settings.Enabled(SettingsViewModel.SequentialMode))
                continue;
            string? chord = key == SettingsViewModel.Open && settings.Enabled(SettingsViewModel.WinV)
                ? "Win+V" : settings.Get(key);
            if (!string.IsNullOrWhiteSpace(chord))
                yield return new(key, chord);
        }

        string? modifier = settings.Get(SettingsViewModel.QuickModifier) switch
        {
            "ctrl" => "Ctrl", "alt" => "Alt", "shift" => "Shift", "win" => "Win", _ => null
        };
        if (modifier is not null)
            for (int number = 1; number <= 9; number++)
                yield return new(QuickPastePrefix + number, $"{modifier}+{number}");
    }

    internal IReadOnlyList<string> Initialize(AppSettings settings)
    {
        current = settings;
        return Restore(DesiredHotkeys(settings));
    }

    private void Register(string command, string chord) =>
        registered.Add(command, (chord, hotkeys.Register(chord, () => pressed(command))));

    private void Release(string command)
    {
        if (registered.Remove(command, out var binding))
            binding.Lease.Dispose();
    }

    private IReadOnlyList<string> Restore(IEnumerable<KeyValuePair<string, string>> desired)
    {
        var failed = new List<string>();
        foreach (var (command, chord) in desired)
        {
            try { Register(command, chord); }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException)
            {
                failed.Add(chord);
            }
        }
        return failed;
    }

    public void SetHotkeyRecording(bool enabled)
    {
        if (disposed || enabled == (recording is not null))
            return;
        if (enabled)
        {
            recording = hotkeys.SuspendForRecording();
            beforeRecording = registered.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Chord)).ToArray();
            foreach (string command in registered.Keys.ToArray())
                Release(command);
            suspendItemHotkeys(true);
            return;
        }

        recording!.Dispose();
        recording = null;
        var failed = Restore(beforeRecording);
        beforeRecording = [];
        suspendItemHotkeys(false);
        if (failed.Count != 0)
            throw new SettingsApplyException("HotkeyConflict");
    }

    public async Task<Func<Task>> StageAsync(IReadOnlyDictionary<string, string> changes)
    {
        SetHotkeyRecording(false);
        var previousSettings = current;
        var proposed = new AppSettings(current.Values.Where(pair => !changes.ContainsKey(pair.Key)).Concat(changes),
            current.UnavailableKeys);
        var before = registered.ToDictionary(pair => pair.Key, pair => pair.Value.Chord);
        var desired = DesiredHotkeys(proposed).ToDictionary();
        var priorDesired = DesiredHotkeys(previousSettings).ToDictionary();
        var affected = AffectsHotkeys(changes) ? priorDesired.Keys.Concat(desired.Keys).Distinct()
            .Where(key => priorDesired.GetValueOrDefault(key) != desired.GetValueOrDefault(key)).ToArray() : [];
        Func<Task>? undoServices = null;
        try
        {
            // Release changed chords together so a batch can swap two shortcuts.
            foreach (string command in affected)
                Release(command);
            foreach (string command in affected)
            {
                if (desired.TryGetValue(command, out string? chord))
                {
                    try { Register(command, chord); }
                    catch (Exception error) when (error is Win32Exception or InvalidOperationException or ArgumentException)
                    {
                        throw new SettingsApplyException("HotkeyConflict",
                            command.StartsWith(QuickPastePrefix, StringComparison.Ordinal) ? SettingsViewModel.QuickModifier : command);
                    }
                }
            }
            undoServices = await stageServices(changes);
            current = proposed;
            return UndoAsync;
        }
        catch
        {
            try { await UndoAsync(); }
            catch (Exception error)
            {
                Trace.TraceError("Runtime settings rollback failed: {0}", error.GetType().Name);
                throw new SettingsApplyException("RollbackError");
            }
            throw;
        }

        async Task UndoAsync()
        {
            current = previousSettings;
            foreach (string command in affected)
                Release(command);
            var failures = Restore(before.Where(pair => affected.Contains(pair.Key)));
            if (undoServices is not null)
                await undoServices();
            if (failures.Count != 0)
                throw new SettingsApplyException("RollbackError");
        }
    }

    public void Dispose()
    {
        disposed = true;
        beforeRecording = [];
        recording?.Dispose();
        recording = null;
        foreach (string command in registered.Keys.ToArray())
            Release(command);
    }
}
