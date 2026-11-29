using System.IO;
using System.Text.Json;
using System.Windows.Threading;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Persistence;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using Xunit;

namespace YequToolCollection.StartMenu.Tests;

public sealed class NativeStartPinsTests
{
    [Fact]
    public void Adds_folder_pin_once_and_retains_custom_and_unpinned_tiles()
    {
        string folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            string link = Path.Combine(folder, "App.exe");
            File.WriteAllText(link, "");
            string json = JsonSerializer.Serialize(new
            {
                pinnedList = new object[]
                {
                    new { desktopAppLink = folder },
                    new { desktopAppId = new Uri(folder).AbsoluteUri },
                    new { desktopAppLink = link }
                }
            });
            var custom = new TileItem { LaunchTarget = link, Name = "Custom", Row = 4 };
            var layout = new TileLayout { Groups = [new TileGroup { Name = "My group", Tiles = [custom] }] };
            var pins = NativeStartPins.Resolve(json, []).Tiles;
            var added = NativeStartPins.BuildGroup(layout, pins, "Windows pins");
            var tile = Assert.Single(added.Tiles);
            Assert.Equal(TileTargetType.Folder, tile.TargetType);
            Assert.Equal(folder, tile.LaunchTarget);
            Assert.Same(custom, Assert.Single(layout.Groups[0].Tiles));
            Assert.Equal(4, custom.Row);
            layout.Groups.Add(added);
            var reloaded = TileLayoutStore.Deserialize(TileLayoutStore.Serialize(layout))!;
            Assert.Empty(NativeStartPins.BuildGroup(reloaded, pins, "Windows pins").Tiles);
            Assert.Empty(NativeStartPins.BuildGroup(reloaded, [], "Windows pins").Tiles);
            Assert.True(Assert.Single(reloaded.Groups[1].Tiles).ImportedFromNativeStart);
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task Starts_automatically_and_debounces_native_pin_file_changes()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        var ready = new TaskCompletionSource<Dispatcher>(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var thread = new Thread(() =>
        {
            var dispatcher = Dispatcher.CurrentDispatcher;
            using var watcher = new NativeStartPinWatcher(dispatcher, _ =>
            {
                if (Interlocked.Increment(ref calls) == 1) first.TrySetResult();
                else second.TrySetResult();
                return Task.CompletedTask;
            }, [(directory, "start*.bin", false)]);
            ready.TrySetResult(dispatcher);
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        var dispatcher = await ready.Task.WaitAsync(TimeSpan.FromSeconds(10));
        try
        {
            await first.Task.WaitAsync(TimeSpan.FromSeconds(10));
            string path = Path.Combine(directory, "start2.bin");
            File.WriteAllText(path, "first write");
            File.WriteAllText(path, "second write");
            await second.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(1000);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            dispatcher.BeginInvokeShutdown(DispatcherPriority.Normal);
            thread.Join(TimeSpan.FromSeconds(5));
            Directory.Delete(directory, recursive: true);
        }
    }
}
