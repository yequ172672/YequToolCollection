using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using YequToolCollection.Contracts;
using YequToolCollection.Features.StartMenu;
using YequToolCollection.Features.StartMenu.Icons;
using YequToolCollection.Features.StartMenu.Themes;
using YequToolCollection.Features.StartMenu.Tiles.Settings;
using YequToolCollection.UI;

namespace YequToolCollection.StartMenu.Tests;

public sealed class StartMenuModuleTests
{
    [Fact]
    public Task LifecycleAndPresentationUseTheHostServices() => RunStaAsync(async () =>
    {
        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        using var presentation = new ThemeAndLocalizationService(app.Resources, () => (false, false));
        presentation.Apply(YequToolCollection.Contracts.ThemeMode.Light, "en");
        var profile = Path.Combine(Path.GetTempPath(), $"StartMenu-test-{Guid.NewGuid():N}");
        var keyboard = new Keyboard();
        var shell = new Shell();
        var context = new ModuleContext(profile, presentation, presentation, null!, keyboard, new Foreground(), null!, null!, null!, null!);
        try
        {
            await using var module = new StartMenuModule(() => shell, $"StartMenu.test.{Guid.NewGuid():N}");
            await module.InitializeAsync(context, CancellationToken.None);
            Assert.Equal("startmenu", module.Id);
            Assert.Equal("Start Menu", module.DisplayName);
            await module.StartAsync(CancellationToken.None);
            Assert.Equal(1, shell.Starts);
            Assert.Equal(ShellGesture.BareWin, keyboard.Gesture);
            Assert.NotNull(keyboard.Action);
            var window = Assert.Single(app.Windows.OfType<MainWindow>());
            Assert.False(window.IsVisible);
            Assert.Equal(new CornerRadius(4), window.FindResource("TileStartTileCornerRadius"));
            Assert.Null(app.TryFindResource("GifImageSourceConverter"));
            Assert.NotNull(window.TryFindResource("GifImageSourceConverter"));

            var pages = module.GetSettingsPages().ToArray();
            Assert.Equal(new[] { "startmenu", "startmenu.backup" }, pages.Select(page => page.Id));
            var tabs = pages.Select(page => new TabItem
            {
                Header = page.Title,
                Content = Assert.IsAssignableFrom<UserControl>(page.CreateView()),
            }).ToArray();
            await Dispatcher.Yield(DispatcherPriority.Loaded);
            var englishHeader = tabs[1].Header;

            using var editor = new WindowLease(new TileSettingsWindow(window, new CustomIconStore(profile),
                new TileItem { Name = "Tile" }));
            Assert.Equal("Tile settings", editor.Window.Title);
            var defaultTile = new TileItem();
            var customTile = new TileItem { BackgroundColor = "#123456" };
            var originalBrush = Assert.IsType<SolidColorBrush>(window.Foreground);
            var originalTileColor = Assert.IsType<SolidColorBrush>(defaultTile.BackgroundBrush).Color;
            var customTileColor = Assert.IsType<SolidColorBrush>(customTile.BackgroundBrush).Color;
            presentation.Apply(YequToolCollection.Contracts.ThemeMode.Dark, "zh");
            await Dispatcher.Yield(DispatcherPriority.DataBind);
            Assert.NotEqual(originalBrush.Color, Assert.IsType<SolidColorBrush>(window.Foreground).Color);
            Assert.NotEqual(originalTileColor, Assert.IsType<SolidColorBrush>(defaultTile.BackgroundBrush).Color);
            Assert.Equal(customTileColor, Assert.IsType<SolidColorBrush>(customTile.BackgroundBrush).Color);
            Assert.NotEqual("Start Menu", window.Title);
            Assert.NotEqual("Tile settings", editor.Window.Title);
            Assert.NotEqual(englishHeader, tabs[1].Header);
            presentation.Apply(YequToolCollection.Contracts.ThemeMode.Dark, "tw");
            Assert.Contains("開始", window.Title);
            await module.ApplySettingsAsync(null, AppThemeStyle.Windows10);
            Assert.Equal(new CornerRadius(0), window.FindResource("TileStartTileCornerRadius"));

            var pause = module.GetTrayActions().Single(item => item.Command.Command == "pause-takeover");
            await module.ActivateAsync(pause.Command.Command, CancellationToken.None);
            Assert.Equal(1, shell.Stops);
            Assert.Null(keyboard.Action);
            var store = new AppearancePreferencesStore(Path.Combine(profile, "startmenu"));
            Assert.False(store.Load().TakeoverEnabled);
            Assert.Equal(AppThemeStyle.Windows10, store.Load().ThemeStyle);

            await module.StopAsync(CancellationToken.None);
            await module.StartAsync(CancellationToken.None);
            Assert.Equal(1, shell.Starts);
            Assert.Null(keyboard.Action);
            await module.ActivateAsync(pause.Command.Command, CancellationToken.None);
            Assert.Equal(2, shell.Starts);
            Assert.NotNull(keyboard.Action);

            await module.StopAsync(CancellationToken.None);
            Assert.Equal(2, shell.Stops);
            Assert.Null(keyboard.Action);
            Assert.Empty(app.Windows.OfType<MainWindow>());
        }
        finally
        {
            if (Directory.Exists(profile)) Directory.Delete(profile, recursive: true);
        }
    });

    private static Task RunStaAsync(Func<Task> body)
    {
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            dispatcher.InvokeAsync(async () =>
            {
                try { await body(); done.SetResult(); }
                catch (Exception exception) { done.SetException(exception); }
                finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal); }
            });
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task.WaitAsync(TimeSpan.FromSeconds(25));
    }

    private sealed class Foreground : IForegroundTargetService
    {
        public ForegroundTarget? Freeze() => null;
        public bool IsValid(ForegroundTarget target) => false;
        public IDisposable RegisterInternalEditable(nint handle) => new Lease(() => { });
        public IDisposable RegisterInternalEditable(FrameworkElement editor) => new Lease(() => { });
    }

    private sealed class Keyboard : IKeyboardArbitrator
    {
        public ShellGesture? Gesture { get; private set; }
        public Action? Action { get; private set; }
        public IDisposable Bind(ShellGesture gesture, Action invoke)
        {
            Gesture = gesture;
            Action = invoke;
            return new Lease(() => Action = null);
        }
        public IDisposable SuspendForRecording() => throw new NotSupportedException();
    }

    private sealed class Shell : IShellIntegration
    {
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public bool Start() { Starts++; return true; }
        public ValueTask DisposeAsync() { Stops++; return ValueTask.CompletedTask; }
    }

    private sealed class Lease(Action release) : IDisposable
    {
        public void Dispose() => release();
    }

    private sealed class WindowLease(Window window) : IDisposable
    {
        public Window Window => window;
        public void Dispose() => window.Close();
    }
}