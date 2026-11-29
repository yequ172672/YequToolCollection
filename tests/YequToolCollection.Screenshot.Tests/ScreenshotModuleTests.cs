using System.IO;
using System.Windows;
using Xunit;
using YequToolCollection.Contracts;
using YequToolCollection.Features.Screenshot;
using YequToolCollection.Features.Screenshot.Models;
using YequToolCollection.Features.Screenshot.Services;

namespace YequToolCollection.Screenshot.Tests;

public sealed class ScreenshotModuleTests
{
    [Fact]
    public async Task SettingsRoundTripAndCanceledSavePreservesPreviousFile()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var store = new ScreenshotSettingsStore(profile.FullName);
            var expected = store.Load() with { DelaySeconds = 8, Provider = TranslationProviderKind.DeepL };
            await store.SaveAsync(expected, default);
            Assert.True(File.Exists(Path.Combine(profile.FullName, "screenshot", "settings.json")));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SaveAsync(new(), new CancellationToken(true)));
            Assert.Equal(expected, new ScreenshotSettingsStore(profile.FullName).Load());
        }
        finally { profile.Delete(true); }
    }

    [Fact]
    public async Task CommandsAndShortcutShareLifecycleAndFreezeTarget()
    {
        var profile = Directory.CreateTempSubdirectory();
        try
        {
            var hotkeys = new Hotkeys();
            var requests = new List<CaptureRequest>();
            await using var module = new ScreenshotModule((request, _, _) =>
            {
                requests.Add(request);
                return Task.CompletedTask;
            });
            await module.InitializeAsync(new(profile.FullName, null!, null!, hotkeys, null!,
                new Foreground(), null!, null!, null!, null!), default);
            await module.StartAsync(default);
            Assert.Equal(new Hotkey(HotkeyModifiers.Control | HotkeyModifiers.Shift, 'A'), hotkeys.Binding!.Gesture);
            hotkeys.Binding.Invoke();
            foreach (var command in new[] { "open", "capture-region", "capture-fullscreen", "capture-delayed", "capture-scroll", "unknown" })
                await module.ActivateAsync(command, default);
            Assert.Equal(new[] { CaptureMode.Region, CaptureMode.Region, CaptureMode.Region, CaptureMode.CurrentMonitor,
                CaptureMode.Delayed, CaptureMode.Scrolling }, requests.Select(request => request.Mode));
            Assert.All(requests, request => Assert.Equal(new ForegroundTarget(12, 34), request.Target));
            Assert.Equal(TimeSpan.FromSeconds(3), requests[4].Delay);
            await module.StopAsync(default);
            Assert.Null(hotkeys.Binding);
            await module.ActivateAsync("open", default);
            Assert.Equal(6, requests.Count);
            await module.StartAsync(default);
            Assert.NotNull(hotkeys.Binding);
        }
        finally { profile.Delete(true); }
    }

    private sealed class Hotkeys : IHotkeyService, IDisposable
    {
        public HotkeyBinding? Binding { get; private set; }

        public IDisposable RegisterBatch(IReadOnlyList<HotkeyBinding> bindings)
        {
            Assert.Null(Binding);
            Binding = Assert.Single(bindings);
            return this;
        }

        public void Dispose() => Binding = null;
    }

    private sealed class Foreground : IForegroundTargetService
    {
        public ForegroundTarget? Freeze() => new(12, 34);
        public bool IsValid(ForegroundTarget target) => true;
        public IDisposable RegisterInternalEditable(nint handle) => throw new NotSupportedException();
        public IDisposable RegisterInternalEditable(FrameworkElement editor) => throw new NotSupportedException();
    }
}
