namespace YequToolCollection.Contracts.Core;

/// <summary>The host owns the registered modules and serializes lifecycle calls for its modules.</summary>
public sealed class ModuleRegistry : IAsyncDisposable
{
    private readonly Dictionary<string, IUtilityModule> modules = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<IUtilityModule> running = [];
    private bool initialized, disposed;
    private readonly SemaphoreSlim gate = new(1);

    public IEnumerable<IUtilityModule> Modules => modules.Values;
    public bool IsRunning(string id) => modules.TryGetValue(id, out var module) && running.Contains(module);

    public void Register(IUtilityModule module)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (initialized) throw new InvalidOperationException("Module registration has closed.");
        ArgumentException.ThrowIfNullOrWhiteSpace(module.Id);
        modules.Add(module.Id, module);
    }

    public async Task StartAsync(ModuleContext context, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (initialized) throw new InvalidOperationException("Modules already initialized.");
            initialized = true;
            try
            {
                foreach (var module in Modules) await module.InitializeAsync(context, token);
                foreach (var module in Modules)
                {
                    await module.StartAsync(token);
                    running.Add(module);
                }
            }
            catch
            {
                await DisposeCoreAsync();
                throw;
            }
        }
        finally { gate.Release(); }
    }

    public async Task SetPausedAsync(string id, bool paused, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!initialized) throw new InvalidOperationException("Modules have not started.");
            var module = modules[id];
            if (paused && running.Contains(module))
            {
                await module.StopAsync(token);
                running.Remove(module);
            }
            else if (!paused && !running.Contains(module))
            {
                await module.StartAsync(token);
                running.Add(module);
            }
        }
        finally { gate.Release(); }
    }

    public async Task<bool> ActivateAsync(ModuleCommand command, CancellationToken token = default)
    {
        await gate.WaitAsync(token);
        try
        {
            if (disposed || !IsRunning(command.ModuleId)) return false;
            await modules[command.ModuleId].ActivateAsync(command.Command, token);
            return true;
        }
        finally { gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync();
        try { await DisposeCoreAsync(); }
        finally { gate.Release(); }
    }

    private async Task DisposeCoreAsync()
    {
        if (disposed) return;
        disposed = true;
        List<Exception> failures = [];
        foreach (var module in Modules.Reverse())
        {
            if (!running.Remove(module)) continue;
            try { await module.StopAsync(CancellationToken.None); }
            catch (Exception ex) { failures.Add(ex); }
        }
        foreach (var module in Modules.Reverse())
        {
            try { await module.DisposeAsync(); }
            catch (Exception ex) { failures.Add(ex); }
        }
        if (failures.Count > 0) throw new AggregateException(failures);
    }
}
