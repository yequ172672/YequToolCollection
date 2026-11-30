using System.IO;
using System.Text.Json;
using YequToolCollection.Features.Clipboard.App;
using YequToolCollection.Features.Clipboard.Core;
using Xunit;
using YequToolCollection.Features.Clipboard.Infrastructure;

namespace YequToolCollection.Clipboard.Tests;

public sealed class SettingsViewModelTests
{
    [Fact]
    public void RecordingTemporarilyReleasesAndRestoresOnlyActiveHotkeys()
    {
        var native = new TestHotkeys();
        using var runtime = new SettingsEffects(native.Adapter, _ => { },
            _ => Task.FromResult<Func<Task>?>(null), _ => { });
        runtime.Initialize(new AppSettings(new Dictionary<string, string> { [SettingsViewModel.WinV] = "true" }));
        Assert.Contains((8u, (uint)'V'), native.Hotkeys);
        var previous = native.Hotkeys.ToHashSet();
        Assert.NotEmpty(previous);

        runtime.SetHotkeyRecording(true);
        runtime.SetHotkeyRecording(true);
        Assert.Empty(native.Hotkeys);
        Assert.Equal(previous.Count, native.Releases);
        Assert.Equal(1, native.Suspensions);
        runtime.SetHotkeyRecording(false);
        Assert.True(previous.SetEquals(native.Hotkeys));
        Assert.Equal(0, native.Suspensions);
    }

    [Fact]
    public async Task FrostedTranslucencyDefaultsOffAndPersistsWithoutChangingTierOpacity()
    {
        using var profile = new TestProfile();
        await using var storage = await profile.Open();
        var saved = await storage.Settings.LoadAsync();
        Assert.False(saved.Enabled(SettingsViewModel.Translucency));
        Assert.Equal("50", saved.Get(SettingsViewModel.SurfaceOpacity));
        var model = new SettingsViewModel(storage.Settings, saved, false,
            _ => Task.FromResult<Func<Task>>(() => Task.CompletedTask));
        var toggle = Field(model, SettingsViewModel.Translucency);
        Assert.False(toggle.Checked);

        toggle.Checked = true;
        Assert.True(await model.ApplyAsync());
        saved = await storage.Settings.LoadAsync();
        Assert.True(saved.Enabled(SettingsViewModel.Translucency));
        Assert.Equal("50", saved.Get(SettingsViewModel.SurfaceOpacity));

        toggle.Checked = false;
        Assert.True(await model.ApplyAsync());
        Assert.False((await storage.Settings.LoadAsync()).Enabled(SettingsViewModel.Translucency));
    }

    [Fact]
    public async Task InvalidRetentionAndDuplicateChordsRestoreThePriorValues()
    {
        var store = new FakeStore();
        int staged = 0;
        var model = new SettingsViewModel(store, new(), false, _ =>
        {
            staged++;
            return Task.FromResult<Func<Task>>(() => Task.CompletedTask);
        });
        var imageHours = Field(model, "app.image_retention_hours");
        imageHours.Value = "721";
        Assert.False(await model.ApplyAsync());
        Assert.Equal("24", imageHours.Value);
        Assert.Equal("InvalidValue", model.Error);
        Assert.Equal("ImageHours", model.ErrorField);

        var plain = Field(model, SettingsViewModel.Plain);
        plain.Value = " alt + c ";
        Assert.False(await model.ApplyAsync());
        Assert.Equal("Alt+Shift+V", plain.Value);
        Assert.Equal("HotkeyConflict", model.Error);
        Assert.Equal(0, staged);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task FailedPersistenceRunsUndoAndRestoresAllEditedValues()
    {
        var store = new FakeStore { Fail = true };
        bool nativeChanged = false;
        var model = new SettingsViewModel(store, new(), false, changes =>
        {
            nativeChanged = changes[SettingsViewModel.Open] == "Ctrl+Shift+K";
            Assert.True(nativeChanged);
            return Task.FromResult<Func<Task>>(() =>
            {
                nativeChanged = false;
                return Task.CompletedTask;
            });
        });
        var open = Field(model, SettingsViewModel.Open);
        open.Value = " shift + control + k ";
        var paused = Field(model, SettingsViewModel.Paused);
        paused.Checked = true;
        Assert.False(await model.ApplyAsync());
        Assert.False(nativeChanged);
        Assert.Equal("Alt+C", open.Value);
        Assert.False(paused.Checked);
        Assert.Equal("SettingsError", model.Error);
        Assert.False(model.IsBusy);
        Assert.Empty(store.Saved);
    }

    [Fact]
    public async Task SuccessfulSaveOnlyWritesModifiedFieldsAndMaintainsTierPlacementKeys()
    {
        var store = new FakeStore();
        var model = new SettingsViewModel(store, new(), false, _ => Task.FromResult<Func<Task>>(() => Task.CompletedTask));
        var autostart = Field(model, SettingsViewModel.Autostart);
        autostart.Checked = true;
        Field(model, SettingsViewModel.Open).Value = "ctrl + k";
        Field(model, SettingsViewModel.Placement).Value = "right";
        Assert.True(await model.ApplyAsync());

        Assert.True(autostart.Checked);
        Assert.Equal("Ctrl+K", store.Saved[SettingsViewModel.Open]);
        Assert.Equal("right", store.Saved[SettingsViewModel.Placement]);
        Assert.Equal("right", store.Saved["app.last_edge_dock"]);
        Assert.Equal("false", store.Saved["app.follow_mouse"]);
        Assert.Equal("true", store.Saved["app.edge_docking"]);
        Assert.Equal(5, store.Saved.Count);
        Assert.Null(model.Error);
        Field(model, SettingsViewModel.Open).Value = "";
        model.Revert();
        Assert.Equal("Ctrl+K", Field(model, SettingsViewModel.Open).Value);
    }

    [Fact]
    public async Task ARejectedNativeRebindKeepsThePreviouslyRegisteredChord()
    {
        var store = new FakeStore();
        var native = new TestHotkeys();
        using var runtime = new SettingsEffects(native.Adapter, _ => { },
            _ => Task.FromResult<Func<Task>?>(null), _ => { });
        Assert.Empty(runtime.Initialize(new AppSettings()));
        var model = new SettingsViewModel(store, new(), false, runtime.StageAsync);
        var open = Field(model, SettingsViewModel.Open);
        open.Value = "Ctrl+K";

        Assert.False(await model.ApplyAsync());

        Assert.Equal("HotkeyConflict", model.Error);
        Assert.Equal("ShowHistory", model.ErrorField);
        Assert.Equal("Alt+C", open.Value);
        Assert.Contains((1u, (uint)'C'), native.Hotkeys);
        Assert.DoesNotContain((2u, (uint)'K'), native.Hotkeys);
        Assert.Equal(1, native.Releases);
        Assert.Empty(store.Saved);
    }

    [Theory]
    [InlineData("win+F12")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Ctrl")]
    [InlineData("Alt+")]
    public void RejectsMalformedOrReservedChord(string chord) =>
        Assert.False(SettingsViewModel.TryNormalizeChord(chord, out _));

    private static SettingField Field(SettingsViewModel model, string key) =>
        model.Groups.Values.SelectMany(fields => fields).Single(field => field.Definition.Key == key);

    private sealed class TestHotkeys
    {
        public HashSet<(uint Modifiers, uint Key)> Hotkeys { get; } = [];
        public int Suspensions { get; private set; }
        public int Releases { get; private set; }
        public HostHotkeys Adapter => new(Register, Suspend);

        private IDisposable Register(uint modifiers, uint key, Action invoke)
        {
            if ((modifiers, key) == (2u, (uint)'K') || !Hotkeys.Add((modifiers, key)))
                throw new InvalidOperationException("The shortcut is already registered.");
            return new Lease(() => { Hotkeys.Remove((modifiers, key)); Releases++; });
        }

        private IDisposable Suspend()
        {
            Suspensions++;
            return new Lease(() => Suspensions--);
        }

        private sealed class Lease(Action release) : IDisposable
        {
            private Action? action = release;
            public void Dispose() => Interlocked.Exchange(ref action, null)?.Invoke();
        }
    }

    private sealed class FakeStore : ISettingsStore
    {
        public bool Fail { get; init; }
        public Dictionary<string, string> Saved { get; } = [];
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppSettings(Saved));

        public Task SaveAsync(IReadOnlyDictionary<string, string> changes, CancellationToken cancellationToken = default)
        {
            if (Fail)
                throw new IOException("Simulated persistence failure.");
            foreach (var (key, value) in changes)
                Saved[key] = value;
            return Task.CompletedTask;
        }

        public Task PatchJsonObjectAsync(string key, IReadOnlyDictionary<string, JsonElement> fields,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<bool> ConsumeAutostartPendingAsync(CancellationToken cancellationToken = default) => Task.FromResult(false);
    }
}
