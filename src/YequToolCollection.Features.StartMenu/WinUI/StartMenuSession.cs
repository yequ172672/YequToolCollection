using Microsoft.UI.Dispatching;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Persistence;
using YequToolCollection.Features.StartMenu.Shell;
using YequToolCollection.Features.StartMenu.Themes;
using YequToolCollection.Features.StartMenu.Tiles.Layout;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.Tiles.Settings;
using YequToolCollection.Features.StartMenu.Utilities;
using YequToolCollection.UI;

namespace YequToolCollection.Features.StartMenu.WinUI;

public sealed class StartMenuSession : IAsyncDisposable
{
    private readonly Presentation presentation;
    private readonly Action settings;
    private readonly TileLayoutStore tiles;
    private readonly AppearancePreferencesStore preferences;
    private readonly CustomAppStore custom;
    private readonly AppVisibilityStore visibility;
    private readonly RecentUsageStore usage;
    private readonly CancellationTokenSource lifetime = new();
    private NativeStartPinWatcher? watcher;
    private ShellIntegrationManager? shellIntegration;
    private StartMenuWindow? window;
    private IReadOnlyList<AppEntry>? catalog;
    private Task<IReadOnlyList<AppEntry>>? catalogRead;
    private Task iconWarmup = Task.CompletedTask;
    private bool disposed;
    private bool paused;

    public StartMenuSession(string profile, Presentation presentation, Action settings)
    {
        this.presentation = presentation;
        this.settings = settings;
        DataRoot = Path.Combine(profile, "startmenu");
        tiles = new(DataRoot);
        preferences = new(DataRoot);
        custom = new(DataRoot);
        visibility = new(DataRoot);
        usage = new(DataRoot);
        Layout = tiles.Load() ?? new();
        EnsureGroupCoordinates();
        QueuePreload();
    }

    internal string DataRoot { get; }
    internal SemaphoreSlim Operations { get; } = new(1);
    internal TileLayout Layout { get; private set; }
    internal IReadOnlyList<AppEntry> Apps { get; private set; } = [];
    internal IReadOnlyList<AppEntry> Catalog { get; private set; } = [];
    internal AppThemeStyle Style => preferences.Load().ThemeStyle;
    internal AppearancePreferences Appearance => preferences.Load();
    private int WorkspaceColumns => Math.Max(TileWorkspaceMetrics.LegacyGroupWidthUnits,
        Layout.Groups.Select(group => group.GroupColumn + group.WidthUnits).DefaultIfEmpty().Max());
    public bool TakeoverEnabled => preferences.Load().TakeoverEnabled;

    public void StartWatchingPins()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        watcher ??= new NativeStartPinWatcher(
            SynchronizationContext.Current ?? throw new InvalidOperationException("Start Menu needs the UI dispatcher."),
            async token => { await ImportPinsAsync(token); }, NativeStartPinWatcher.WindowsSources());
    }

    private void QueuePreload() => DispatcherQueue.GetForCurrentThread().TryEnqueue(DispatcherQueuePriority.Low, async () =>
    {
        if (disposed || paused) return;
        try
        {
            await PreloadAsync();
        }
        catch (OperationCanceledException) when (disposed) { }
        catch (Exception error) { DiagnosticLog.Write($"Start Menu preload: {error}"); }
    });

    private async Task PreloadAsync()
    {
        var prepared = EnsureWindow();
        await PopulateAppsAsync();
        if (!disposed && !paused && prepared == window) prepared.WarmLayout();
        await iconWarmup;
    }

    private StartMenuWindow EnsureWindow()
    {
        if (window == null)
        {
            window = new StartMenuWindow(this, presentation, settings);
            window.Closed += (_, _) => window = null;
            if (catalog != null) window.RefreshCatalog();
        }
        return window;
    }

    public async Task ShowAsync(bool toggle = false)
    {
        if (disposed || paused) return;
        if (toggle && window?.IsMenuVisible == true) { window.HideMenu(); return; }
        EnsureWindow().ShowMenu();
        watcher?.RequestPending();
        await PopulateAppsAsync();
    }

    public void SetPaused(bool value, bool watchPins = true)
    {
        bool resuming = paused && !value;
        paused = value;
        if (value)
        {
            watcher?.Dispose();
            watcher = null;
            window?.HideMenu();
        }
        else
        {
            if (resuming)
            {
                iconWarmup = WarmAppIconsAsync(Apps);
                QueuePreload();
            }
            if (watchPins) StartWatchingPins();
        }
    }

    public async Task UpdateShellIntegrationAsync(bool enabled, string distribution)
    {
        if (enabled && !disposed && !paused)
        {
            if (shellIntegration != null) return;
            var integration = new ShellIntegrationManager(distribution);
            if (integration.Start()) shellIntegration = integration;
            else await integration.DisposeAsync();
        }
        else if (shellIntegration is { } current)
        {
            shellIntegration = null;
            await current.DisposeAsync();
        }
    }

    private async Task PopulateAppsAsync()
    {
        if (catalog != null) return;
        var read = catalogRead ??= StartAppScanner.ScanAsync();
        IReadOnlyList<AppEntry> scanned;
        try { scanned = await read.WaitAsync(lifetime.Token); }
        catch { if (ReferenceEquals(catalogRead, read)) catalogRead = null; throw; }
        if (disposed || catalog != null || read != catalogRead) return;
        catalog = scanned;
        RefreshApps();
    }

    private void RefreshApps()
    {
        Catalog = AppEntry.VisibleCatalog((catalog ?? []).Concat(custom.Load()), visibility.Load());
        Apps = AppEntry.FlattenApplications(Catalog).ToArray();
        window?.RefreshCatalog();
        iconWarmup = WarmAppIconsAsync(Apps);
    }

    private async Task WarmAppIconsAsync(IReadOnlyList<AppEntry> entries)
    {
        // Limit shell extraction and WIC completions competing with input on the dispatcher.
        foreach (var batch in entries.Chunk(4))
        {
            if (disposed || paused || !ReferenceEquals(entries, Apps)) return;
            await Task.WhenAll(batch.Select(StartMenuIconLoader.WarmAsync));
            await Task.Yield();
        }
    }

    public async Task HandleShellRequestAsync(string kind, string? path)
    {
        if (kind == "Open") { await ShowAsync(toggle: true); return; }
        if (string.IsNullOrWhiteSpace(path)) return;
        if (kind == "AddToAppList")
        {
            custom.Add(path);
            RefreshApps();
        }
        else if (kind == "PinTile" && Path.IsPathFullyQualified(path) && (File.Exists(path) || Directory.Exists(path)))
        {
            await ChangeLayoutAsync(() => PinCore(AppEntry.Application(Path.GetFileNameWithoutExtension(path), path, DateTime.Now)));
        }
    }

    public async Task OpenSystemStartAsync()
    {
        window?.HideMenu();
        await NativeStartMenu.OpenAsync();
    }

    internal async Task<NativeStartImportResult> ImportPinsAsync(CancellationToken token)
    {
        using var request = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
        var read = catalogRead is { IsCompleted: false } pending ? pending : StartAppScanner.ScanAsync();
        catalogRead = read;
        var scanned = await read.WaitAsync(request.Token);
        request.Token.ThrowIfCancellationRequested();
        if (ReferenceEquals(catalogRead, read) && !ReferenceEquals(catalog, scanned))
        {
            catalog = scanned;
            RefreshApps();
        }

        string json = await NativeStartPins.ExportAsync(request.Token);
        var resolved = NativeStartPins.Resolve(json, AppEntry.FlattenApplications(scanned).ToArray());
        await Operations.WaitAsync(request.Token);
        try
        {
            request.Token.ThrowIfCancellationRequested();
            var result = NativeStartPins.Merge(tiles, Layout, resolved.Tiles, resolved.Unavailable,
                Text("Windows11Pins"), Text("CouldNotSaveTheTileLayout"));
            window?.RefreshLayout();
            return result;
        }
        finally { Operations.Release(); }
    }

    internal void ReloadAfterRestore()
    {
        Layout = tiles.Load() ?? new();
        EnsureGroupCoordinates();
        window?.ReloadPreferences();
        RefreshApps();
    }

    internal void RefreshStyle() => window?.RefreshPresentation();

    internal AppEntry[] RecentlyUsed() => RecentAppLists.Used(Apps, usage.Load());

    internal void RecordAppLaunch(AppEntry app)
    {
        try
        {
            usage.Record(RecentAppLists.Identity(app), DateTimeOffset.UtcNow);
            window?.RefreshAppList();
        }
        catch (Exception error)
        {
            DiagnosticLog.Write($"Unable to record recent Start Menu usage: {error.Message}");
        }
    }

    internal void ClearRecentlyUsed()
    {
        usage.Clear();
        window?.RefreshAppList();
    }

    internal void Pin(AppEntry app, TileGroup? group = null, int col = 0, int row = 0, TileItem? folder = null) =>
        ChangeLayout(() => PinCore(app, group, col, row, folder));

    private bool PinCore(AppEntry app, TileGroup? group = null, int col = 0, int row = 0, TileItem? folder = null)
    {
        if (Layout.ContainsLaunchTarget(app.LaunchTarget)) return false;
        var tile = CreatePin(app);
        if (folder != null)
        {
            var cell = TileFolderLayout.FindFirstAvailable(folder, tile);
            return TileFolderLayout.AddOrMove(folder, tile, cell.Column, cell.Row);
        }
        if (group != null && Win10GroupLayout.AddToFreeCell(group, tile, col, row)) return true;
        if (Win10GroupLayout.FindPinPlacement(Layout.Groups, tile) is { } placement)
            return Win10GroupLayout.AddToFreeCell(placement.Group, tile, placement.Column, placement.Row);
        var added = TileGroupManager.Add(Layout, WorkspaceColumns);
        if (!Win10GroupLayout.AddToFreeCell(added, tile, 0, 0)) return false;
        return true;
    }

    private static TileItem CreatePin(AppEntry app) => new() { Name = app.Name, LaunchTarget = app.LaunchTarget, Size = TileSize.Medium,
        TargetType = Directory.Exists(app.LaunchTarget) ? TileTargetType.Folder : TileTargetType.Application };

    internal void DropAppOnTile(AppEntry app, TileGroup group, TileItem destination, (int Column, int Row)? cell = null) =>
        ChangeLayout(() =>
        {
            if (!Layout.Groups.Contains(group) || !group.Tiles.Contains(destination) || Layout.ContainsLaunchTarget(app.LaunchTarget)) return false;
            var tile = CreatePin(app);
            group.Tiles.Add(tile);
            return TileFolderLayout.MoveToTile(group, null, group, tile, destination, Text("Folder"), cell);
        });

    internal void Move(TileGroup from, TileItem? sourceFolder, TileGroup to, TileItem tile, int col, int row) =>
        ChangeLayout(() => Layout.Groups.Contains(from) && Layout.Groups.Contains(to) && (sourceFolder == null
            ? Win10GroupLayout.Move(from, to, tile, col, row)
            : TileFolderLayout.MoveToGroup(from, sourceFolder, to, tile, col, row)));

    internal void DropOnTile(TileGroup from, TileItem? sourceFolder, TileGroup to, TileItem tile,
        TileItem destination, (int Column, int Row)? cell = null) =>
        ChangeLayout(() => Layout.Groups.Contains(from) && Layout.Groups.Contains(to) &&
            TileFolderLayout.MoveToTile(from, sourceFolder, to, tile, destination, Text("Folder"), cell));

    internal void AddGroup(string name) => ChangeLayout(() =>
    {
        TileGroupManager.Add(Layout, WorkspaceColumns, name);
        return true;
    });

    internal void EditGroup(TileGroup group, string name, int width, int height) => ChangeLayout(() =>
    {
        if (!Layout.Groups.Contains(group)) return false;
        group.Name = name;
        group.WidthUnits = width;
        group.HeightUnits = height;
        return Win10GroupLayout.Normalize(group);
    });

    internal void RemoveGroup(TileGroup group) => ChangeLayout(() => TileGroupManager.Remove(Layout, group));

    internal void MoveGroup(TileGroup source, TileGroup destination) => ChangeLayout(() =>
        Layout.Groups.Contains(destination) &&
        Win10GroupGridLayout.Move(Layout, source, new TileGroupCell(destination.GroupColumn, destination.GroupRow), WorkspaceColumns));

    internal void MoveGroup(TileGroup source, TileGroupCell cell, int availableColumns) => ChangeLayout(() =>
        Win10GroupGridLayout.Move(Layout, source, cell, Math.Max(WorkspaceColumns, availableColumns)));

    internal void AddFolder(TileGroup group) => AddTile(group, new TileItem
        {
            Name = Text("Folder"), IsTileFolder = true, Size = TileSize.Medium
        });

    internal void AddTile(TileGroup group, TileItem tile) => ChangeLayout(() =>
        Layout.Groups.Contains(group) && Win10GroupLayout.TryFindFirstAvailable(group, tile, out var cell)
            && Win10GroupLayout.AddToFreeCell(group, tile, cell.Column, cell.Row));

    internal void DissolveFolder(TileItem folder) => ChangeLayout(() => TileContextActions.DissolveFolder(Layout, folder));

    internal void Unpin(TileItem tile) => ChangeLayout(() => TileContextActions.Unpin(Layout, tile));

    internal void EditTile(TileGroup group, TileItem tile, TileItem? folder, Action<TileItem> edit) =>
        ChangeLayout(() =>
        {
            if (!Layout.Groups.Contains(group) || !(folder?.FolderTiles ?? group.Tiles).Contains(tile)) return false;
            edit(tile);
            if (folder == null) return Win10GroupLayout.Normalize(group);
            TileFolderLayout.Normalize(folder);
            group.RefreshLayout();
            return true;
        });

    private void ChangeLayout(Func<bool> update)
    {
        if (!Operations.Wait(0)) throw new InvalidOperationException(Text("CouldNotSaveTheTileLayout"));
        try { Commit(update); }
        finally { Operations.Release(); }
    }

    private async Task ChangeLayoutAsync(Func<bool> update)
    {
        var token = lifetime.Token;
        await Operations.WaitAsync(token);
        try { token.ThrowIfCancellationRequested(); Commit(update); }
        finally { Operations.Release(); }
    }

    private void Commit(Func<bool> update)
    {
        string previous = TileLayoutStore.Serialize(Layout);
        try
        {
            if (!update()) { Layout = TileLayoutStore.Deserialize(previous)!; return; }
            EnsureGroupCoordinates();
            if (!tiles.TrySave(Layout)) throw new IOException(Text("CouldNotSaveTheTileLayout"));
        }
        catch { Layout = TileLayoutStore.Deserialize(previous)!; throw; }
        finally { window?.RefreshLayout(); }
    }

    private void EnsureGroupCoordinates() => Win10GroupGridLayout.EnsureCoordinates(Layout, WorkspaceColumns);

    public async Task VerifyWindowAsync(AppEntry fixture, Action activateOutside)
    {
        catalogRead = Task.FromResult<IReadOnlyList<AppEntry>>([AppEntry.Folder("Fixture folder", [fixture])]);
        await PreloadAsync();
        var warmed = window ?? throw new InvalidOperationException("Start Menu did not preload its window.");
        var warmedApps = Apps;
        if (warmed.AppWindow.IsVisible || warmed.DisplayedApplicationCount == 0)
            throw new InvalidOperationException("Start Menu preload must populate the hidden window.");
        var initialTile = Layout.Groups.Single().Tiles.Single();
        await warmed.VerifyTileVisualsAsync(initialTile);
        await ShowAsync();
        if (window != warmed || Apps != warmedApps)
            throw new InvalidOperationException("Opening replaced the preloaded window or catalog.");
        if (window is not { IsMenuVisible: true, DisplayedApplicationCount: > 0, RenderedTileGroupCount: > 0 })
            throw new InvalidOperationException("The WinUI Start Menu did not display its application list and tile group.");
        await window.VerifyAppFolderAsync(fixture);
        await window.VerifySearchResetAsync(fixture);
        await window.VerifyRailExpansionAsync();
        RecordAppLaunch(fixture);
        window.VerifyRecentGroups("RecentlyAdded", "RecentlyUsed");
        ClearRecentlyUsed();
        window.VerifyRecentGroups("RecentlyAdded");
        var group = Layout.Groups.Single();
        var tile = group.Tiles.Single();
        AddGroup("Second fixture");
        MoveGroup(group, Layout.Groups.Single(candidate => candidate != group));
        EditTile(group, tile, null, item =>
        {
            item.Name = "Updated fixture";
            item.Size = TileSize.Medium;
            item.TitlePosition = TileTitlePosition.TopRight;
        });
        var saved = tiles.Load()?.Groups.Single(candidate => candidate.Id == group.Id);
        if (saved?.GroupRow != 1 || saved.Tiles.Single() is not { Name: "Updated fixture", Size: TileSize.Medium, TitlePosition: TileTitlePosition.TopRight })
            throw new InvalidOperationException("The Start Menu group move and tile edit did not persist.");
        await window.VerifyTileVisualsAsync(tile);

        var destination = Layout.Groups.Single(candidate => candidate != group);
        Pin(AppEntry.Application("Second tile", "shell:Desktop", DateTime.Now), group, 2, 0);
        var other = group.Tiles.Single(candidate => candidate != tile);
        DropOnTile(group, null, group, other, tile);
        var folder = group.Tiles.Single();
        DropOnTile(group, folder, group, other, folder, (2, 2));
        var savedFolder = tiles.Load()!.Groups.Single(candidate => candidate.Id == group.Id).Tiles.Single();
        if (!savedFolder.IsTileFolder || savedFolder.FolderTiles.Count != 2 ||
            savedFolder.FolderTiles.Single(candidate => candidate.Id == other.Id) is not { Column: 2, Row: 2 })
            throw new InvalidOperationException("The Start Menu folder creation and child move did not persist.");
        Move(group, folder, destination, other, 0, 0);
        Move(group, folder, destination, tile, 2, 0);
        var savedGroups = tiles.Load()!.Groups;
        if (savedGroups.Single(candidate => candidate.Id == group.Id).Tiles.Count != 0 ||
            !new HashSet<string>([other.Id, tile.Id]).SetEquals(savedGroups
                .Single(candidate => candidate.Id == destination.Id).Tiles.Select(candidate => candidate.Id)))
            throw new InvalidOperationException("The Start Menu did not persist moving the children out and removing their empty folder.");
        await ShowAsync(toggle: true);
        await ShowAsync();
        await warmed.VerifyActivationAsync(activateOutside);
        await ShowAsync();
        await Task.Delay(350);
        if (!warmed.IsMenuVisible) throw new InvalidOperationException("The reopened Start Menu did not stay visible.");
        await ShowAsync(toggle: true);
        for (int retry = 0; warmed.AppWindow.IsVisible && retry < 100; retry++)
            await Task.Delay(20);
        if (warmed.AppWindow.IsVisible) throw new InvalidOperationException("The WinUI Start Menu did not hide.");
    }

    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        watcher?.Dispose();
        await lifetime.CancelAsync();
        window?.Close();
        if (shellIntegration != null) await shellIntegration.DisposeAsync();
        await Operations.WaitAsync();
        Operations.Release();
        lifetime.Dispose();
    }

    private string Text(string key) => presentation.Text("StartMenu_" + key);
}
