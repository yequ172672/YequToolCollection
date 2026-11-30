using System.IO;
using System.Text.Json;
using System.Collections.Concurrent;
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

            layout.Groups.Remove(added);
            layout.Groups[0].GroupColumn = 0;
            layout.Groups[0].GroupRow = 0;
            var store = new TileLayoutStore(folder);
            Assert.Equal(1, NativeStartPins.Merge(store, layout, pins, 0, "Windows pins", "Could not save").Added);
            Assert.Equal(new TileGroupCell(0, 1), Win10GroupGridLayout.GetCell(layout.Groups[1]));
            Assert.Equal(new TileGroupCell(0, 1), Win10GroupGridLayout.GetCell(store.Load()!.Groups[1]));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task Starts_automatically_and_debounces_native_pin_file_changes()
    {
        string directory = Directory.CreateTempSubdirectory().FullName;
        using var actions = new BlockingCollection<Action>();
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int calls = 0;
        var thread = new Thread(() =>
        {
            var context = new TestContext(actions);
            SynchronizationContext.SetSynchronizationContext(context);
            try
            {
                using var watcher = new NativeStartPinWatcher(context, _ =>
                {
                    if (Interlocked.Increment(ref calls) == 1) first.TrySetResult();
                    else second.TrySetResult();
                    return Task.CompletedTask;
                }, [(directory, "start*.bin", false)]);
                foreach (var action in actions.GetConsumingEnumerable()) action();
            }
            catch (Exception error)
            {
                stopped.TrySetException(error);
                return;
            }
            stopped.TrySetResult();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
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
            actions.CompleteAdding();
            await stopped.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(thread.Join(TimeSpan.FromSeconds(1)));
            Directory.Delete(directory, recursive: true);
        }
    }

    private sealed class TestContext(BlockingCollection<Action> actions) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object? state)
        {
            try { actions.Add(() => callback(state)); }
            catch (InvalidOperationException) when (actions.IsAddingCompleted) { }
        }
    }
}
