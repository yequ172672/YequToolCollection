using YequToolCollection.Contracts;
using Xunit;

namespace YequToolCollection.Tests;

public class ModuleTests
{
    private sealed class Module(string id, List<string> events, bool failStart = false) : IUtilityModule
    {
        public string Id => id;
        public string DisplayName => id;
        private Task Log(string action) { events.Add(id + "." + action); return Task.CompletedTask; }
        public Task InitializeAsync(ModuleContext context, CancellationToken token) => Log("init");
        public Task StartAsync(CancellationToken token) => failStart ? throw new InvalidOperationException() : Log("start");
        public Task ActivateAsync(string command, CancellationToken token) => Log(command);
        public Task StopAsync(CancellationToken token) => Log("stop");
        public ValueTask DisposeAsync() => new(Log("dispose"));
    }

    [Fact]
    public async Task RegistryEnforcesLifecycleAndRoutesOnlyRunningModules()
    {
        List<string> events = [];
        await using var registry = new ModuleRegistry();
        registry.Register(new Module("a", events));
        registry.Register(new Module("b", events));
        Assert.Throws<ArgumentException>(() => registry.Register(new Module("A", events)));
        await registry.StartAsync(null!);
        await registry.SetPausedAsync("a", true);
        Assert.False(await registry.ActivateAsync(new("a", "open")));
        await registry.SetPausedAsync("a", false);
        Assert.True(await registry.ActivateAsync(new("A", "open")));
        await registry.DisposeAsync();
        Assert.Equal(new[] { "a.init","b.init","a.start","b.start","a.stop","a.start","a.open",
            "b.stop","a.stop","b.dispose","a.dispose" }, events);
    }

    [Fact]
    public async Task StartupFailureUnwindsRunningModulesAndDisposesOwnedModulesOnce()
    {
        List<string> events = [];
        await using var registry = new ModuleRegistry();
        registry.Register(new Module("a", events));
        registry.Register(new Module("b", events, failStart: true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => registry.StartAsync(null!));
        await registry.DisposeAsync();
        Assert.Equal(new[] { "a.init","b.init","a.start","a.stop","b.dispose","a.dispose" }, events);
    }
}
