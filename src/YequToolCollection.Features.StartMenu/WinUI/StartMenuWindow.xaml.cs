using System.Globalization;
using System.Text;
using System.Runtime.InteropServices;
using YequToolCollection.Features.StartMenu.Windowing;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Pickers;
using Windows.System;
using YequToolCollection.Features.StartMenu.Applications;
using YequToolCollection.Features.StartMenu.Icons;
using YequToolCollection.Features.StartMenu.Shell;
using YequToolCollection.Features.StartMenu.Tiles.Layout;
using YequToolCollection.Features.StartMenu.Tiles.Models;
using YequToolCollection.Features.StartMenu.Themes;
using YequToolCollection.UI;

namespace YequToolCollection.Features.StartMenu.WinUI;

public sealed partial class StartMenuWindow : Window
{
    private const string InternalDrag = "YequToolCollection.StartMenu.Tile";
    private const string GroupDrag = "YequToolCollection.StartMenu.Group";
    private readonly StartMenuSession session;
    private readonly Presentation presentation;
    private readonly Action settings;
    private readonly CollectionViewSource apps = new() { IsSourceGrouped = true };
    private readonly Dictionary<string, AppEntry> appsByTarget = new(StringComparer.OrdinalIgnoreCase);
    private readonly StartMenuTileVisuals tileVisuals = new();
    private AppThemeStyle menuStyle;
    private long lastScroll;
    private readonly HashSet<string> expandedAppFolders = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> expandedRecentSections = [];
    private (TileGroup Group, TileItem Tile, TileItem? Folder)? draggedTile;
    private AppEntry? draggedApp;
    private TileGroup? draggedGroup;
    private string? openedFolder;
    private string appliedQuery = string.Empty;
    private readonly MenuActivation activation = new();
    private nint openingForeground;
    private bool dialogOpen;
    private readonly WindowSizeStore sizeStore;
    private WindowSizePreference? savedSize;
    private Windows.Graphics.SizeInt32 openingSize;
    private double openingListWidth;
    private readonly StartMenuTransition transition;

    internal StartMenuWindow(StartMenuSession session, Presentation presentation, Action settings)
    {
        this.session = session;
        sizeStore = new WindowSizeStore(session.DataRoot);
        savedSize = sizeStore.Load();
        this.presentation = presentation;
        this.settings = settings;
        InitializeComponent();
        tileVisuals.PrepareIcons(session.Layout.Groups, appsByTarget);
        Applications.ContainerContentChanging += UpdateAppMenu;
        Workspace.AddHandler(UIElement.DragOverEvent, new DragEventHandler(ScrollDuringDrag), true);
        WindowChrome.UsePanel(this, Root);
        transition = new(this);
        transition.Revealed += CompleteActivation;
        if (AppWindow.Presenter is OverlappedPresenter presenter)
        {
            presenter.SetBorderAndTitleBar(true, false);
            presenter.IsResizable = true;
            presenter.IsAlwaysOnTop = true;
        }
        Root.ActualThemeChanged += (_, _) => RenderTiles();
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, args) =>
        {
            if (args.Key != VirtualKey.Escape || dialogOpen) return;
            args.Handled = true;
            HideMenu();
        }), true);
        Activated += (_, args) =>
        {
            if (args.WindowActivationState != WindowActivationState.Deactivated)
            {
                activation.ObserveActivation(OwnsForeground(GetForegroundWindow()));
                return;
            }
            if (activation.QueueDismissal() is not { } request) return;
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (activation.ShouldDismiss(request, IsMenuVisible, dialogOpen, OwnsForeground(GetForegroundWindow())))
                    HideMenu();
            });
        };
        presentation.LanguageChanged += RefreshPresentation;
        presentation.ThemeChanged += RefreshPresentation;
        Closed += (_, _) =>
        {
            transition.Stop();
            presentation.LanguageChanged -= RefreshPresentation;
            presentation.ThemeChanged -= RefreshPresentation;
        };
        RefreshPresentation();
    }

    internal bool IsMenuVisible => AppWindow.IsVisible && !transition.Closing;

    internal void ShowMenu()
    {
        if (IsMenuVisible)
        {
            if (transition.AtRest)
            {
                Activate();
                CompleteActivation();
            }
            return;
        }

        ResetSearch();
        openingForeground = GetForegroundWindow();
        activation.Begin();
        if (!AppWindow.IsVisible)
        {
            if (Rail.Width != 48)
            {
                Rail.Width = 48;
                UpdateRailExpansion();
            }
            var bounds = GetPlacement(out var button);
            transition.Prepare(button, bounds);
        }
        // Use the input foreground grant immediately. DWM can still move focus
        // away from the cloaked HWND before it becomes interactive.
        Activate();
        transition.Show();
    }

    private void CompleteActivation()
    {
        var foreground = GetForegroundWindow();
        if (!OwnsForeground(foreground) &&
            (foreground == openingForeground || IsShellHandoff(foreground)))
        {
            SetForegroundWindow(WinRT.Interop.WindowNative.GetWindowHandle(this));
            foreground = GetForegroundWindow();
        }

        bool ownsForeground = OwnsForeground(foreground);
        activation.Reveal(ownsForeground);
        if (ownsForeground) Search.Focus(FocusState.Programmatic);
    }

    private bool OwnsForeground(nint foreground)
    {
        nint menu = WinRT.Interop.WindowNative.GetWindowHandle(this);
        return foreground == menu || GetAncestor(foreground, 3) == menu;
    }

    private static bool IsShellHandoff(nint foreground)
    {
        if (foreground == 0) return true;
        var name = new StringBuilder(128);
        GetClassNameW(foreground, name, name.Capacity);
        return name.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" || IsStartOrSearchHost(foreground);
    }

    private static bool IsStartOrSearchHost(nint foreground)
    {
        GetWindowThreadProcessId(foreground, out int pid);
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.ProcessName is "StartMenuExperienceHost" or "SearchHost" or "SearchApp";
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
    }

    internal void WarmLayout()
    {
        if (AppWindow.IsVisible) return;
        var bounds = GetPlacement(out var button);
        transition.Prepare(button, bounds);
        var scale = WindowChrome.RasterizationScale(this);
        var size = new Windows.Foundation.Size(openingSize.Width / scale, openingSize.Height / scale);
        Root.Measure(size);
        Root.Arrange(new Windows.Foundation.Rect(default, size));
        Root.UpdateLayout();
    }

    private Windows.Graphics.RectInt32 GetPlacement(out PixelRect button)
    {
        bool full = savedSize?.IsFullScreen == true;
        var bounds = TaskbarPlacement.FromCursor(full ? 32000 : savedSize?.Width ?? StartWindowSizing.WidthForColumns(1),
            full ? 32000 : savedSize?.Height ?? 650, WindowChrome.RasterizationScale(this), out _, out button);
        openingSize = new(bounds.Width, bounds.Height);
        openingListWidth = StartWindowSizing.ClampAppListWidth(savedSize?.AppListWidth ?? 260, Math.Max(0, openingSize.Width / WindowChrome.RasterizationScale(this) - 48));
        if (Root.ColumnDefinitions[1].Width.Value != openingListWidth)
            Root.ColumnDefinitions[1].Width = new GridLength(openingListWidth);
        return bounds;
    }

    internal void HideMenu()
    {
        if (!IsMenuVisible) return;
        activation.End();
        var current = AppWindow.Size;
        double listWidth = Root.ColumnDefinitions[1].Width.Value;
        if (transition.AtRest && (current.Width != openingSize.Width || current.Height != openingSize.Height || listWidth != openingListWidth))
        {
            var scale = WindowChrome.RasterizationScale(this);
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            bool full = StartWindowSizing.FillsArea(current.Width / scale, current.Height / scale, area.Width / scale, area.Height / scale);
            savedSize = new(current.Width / scale, current.Height / scale, listWidth, full);
            sizeStore.Save(savedSize.Value);
        }
        transition.Hide();
        ResetSearch();
    }

    private void ResetSearch()
    {
        Search.Text = string.Empty;
        ApplySearchQuery();
        AppZoom.IsZoomedInViewActive = true;
    }

    private void ResizeAppList(object sender, Microsoft.UI.Xaml.Controls.Primitives.DragDeltaEventArgs args)
    {
        var column = Root.ColumnDefinitions[1];
        var minColumns = StartWindowSizing.MinimumColumnsForTileLayout(session.Layout.Groups.Sum(g => g.Tiles.Count),
            session.Layout.Groups.Select(g => g.WidthUnits).DefaultIfEmpty().Max());
        var limit = StartWindowSizing.AppListWidthLimit(Root.ActualWidth, minColumns);
        column.Width = new GridLength(StartWindowSizing.ClampAppListWidth(column.Width.Value + args.HorizontalChange, limit));
    }

    private void DragWindow(object sender, PointerRoutedEventArgs args)
    {
        if (!args.GetCurrentPoint(Root).Properties.IsLeftButtonPressed) return;
        ReleaseCapture();
        SendMessageW(WinRT.Interop.WindowNative.GetWindowHandle(this), 0xA1, 2, unchecked((int)GetMessagePos()));
        args.Handled = true;
    }

    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern uint GetMessagePos();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(nint hwnd, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint SendMessageW(nint hwnd, uint message, nint wParam, nint lParam);

    internal int DisplayedApplicationCount => Applications.Items.Count;
    internal int RenderedTileGroupCount => Groups.Children.Count;

    internal async Task VerifyActivationAsync(Action activateOutside)
    {
        if (!transition.AtRest)
        {
            activateOutside();
            for (int retry = 0; IsMenuVisible && !transition.AtRest && retry < 100; retry++)
                await Task.Delay(20);
            if (!IsMenuVisible || !transition.AtRest)
                throw new InvalidOperationException("The Start Menu dismissed during its foreground handoff.");
        }

        ShowMenu();
        if (!OwnsForeground(GetForegroundWindow()))
            throw new InvalidOperationException("The Start Menu did not acquire foreground focus.");
        activateOutside();
        for (int retry = 0; AppWindow.IsVisible && retry < 100; retry++)
            await Task.Delay(20);
        if (AppWindow.IsVisible)
            throw new InvalidOperationException("The Start Menu stayed open after losing foreground focus.");
    }

    internal async Task VerifyAppFolderAsync(AppEntry fixture)
    {
        VerifyRecentGroups("RecentlyAdded");
        if (Applications.Items.OfType<StartMenuAppRow>().SingleOrDefault(row => row.Entry.IsFolder) is not { } folder)
            throw new InvalidOperationException("The app catalog lost its folder.");
        ToggleAppFolder(folder);
        if (!Applications.Items.OfType<StartMenuAppRow>().Any(row => row.Entry == fixture && row.Depth == 1))
            throw new InvalidOperationException("The Start Menu did not expand the app folder.");
        await EnterSearchAsync(fixture.Name);
        VerifyRecentGroups();
        if (Applications.Items.Count != 1 || Applications.Items[0] is not StartMenuAppRow { Depth: 0 } result || result.Entry != fixture)
            throw new InvalidOperationException("Start Menu search missed the nested app.");
        await EnterSearchAsync("");
        VerifyRecentGroups("RecentlyAdded");
        var expanded = Applications.Items.OfType<StartMenuAppRow>().Single(row => row.Entry.IsFolder);
        ToggleAppFolder(expanded);
        if (Applications.Items.OfType<StartMenuAppRow>().Any(row => row.Depth > 0))
            throw new InvalidOperationException("The Start Menu did not collapse the app folder.");
    }

    internal async Task VerifySearchResetAsync(AppEntry fixture)
    {
        await EnterSearchAsync(fixture.Name);
        AppZoom.IsZoomedInViewActive = false;
        HideMenu();
        VerifyUnfiltered();

        // The hidden window can still receive a late update before the next open.
        await EnterSearchAsync(fixture.Name);
        ShowMenu();
        VerifyUnfiltered();

        void VerifyUnfiltered()
        {
            if (Search.Text.Length != 0 || !AppZoom.IsZoomedInViewActive ||
                !Applications.Items.OfType<StartMenuAppRow>().Any(row => row.Entry.IsFolder) ||
                RenderedTileGroupCount == 0)
                throw new InvalidOperationException("The Start Menu retained search state across close or reopen.");
        }
    }

    private async Task EnterSearchAsync(string query)
    {
        Search.Text = query;
        for (int retry = 0; appliedQuery != query && retry < 50; retry++)
            await Task.Delay(20);
        if (appliedQuery != query) throw new InvalidOperationException("The Start Menu did not apply the search query.");
    }

    internal void VerifyRecentGroups(params string[] expected)
    {
        var sections = apps.View?.CollectionGroups
            .OfType<ICollectionViewGroup>()
            .Select(group => group.Group)
            .OfType<StartMenuAppGroup>()
            .Select(group => group.Section)
            .ToArray() ?? [];
        if (!sections.Take(expected.Length).SequenceEqual(expected) ||
            sections.Skip(expected.Length).Any(section => section != null))
            throw new InvalidOperationException("The Start Menu did not display its recent groups in order.");
    }

    internal async Task VerifyTileVisualsAsync(TileItem tile)
    {
        string executable = Path.Combine(Environment.SystemDirectory, "notepad.exe");
        var shellIcon = StartMenuIconLoader.Load(executable);
        for (int retry = 0; retry < 100 && shellIcon.PixelWidth == 0; retry++)
            await Task.Delay(50);
        if (shellIcon.PixelWidth == 0) throw new InvalidOperationException("WinUI failed to decode the shell executable icon.");
        var button = Groups.Children.OfType<Canvas>()
            .SelectMany(row => row.Children.OfType<StackPanel>())
            .SelectMany(group => group.Children.OfType<Canvas>())
            .SelectMany(panel => panel.Children.OfType<Button>())
            .Single(item => Equals(item.Tag, tile.Id));
        if (button.Content is not Grid content || (tile.ShowTitle && tile.Size != TileSize.Small &&
            content.Children.OfType<TextBlock>().All(text => text.Text != tile.Name)))
            throw new InvalidOperationException("The Start Menu tile did not render its saved title.");
        var images = content.Children.OfType<Image>().Select(image => image.Source).OfType<BitmapImage>().ToArray();
        for (int retry = 0; retry < 40 && images.Any(image => image.PixelWidth == 0); retry++)
            await Task.Delay(50);
        if (images.Length != 2 || images.Any(image => image.PixelWidth == 0))
            throw new InvalidOperationException("The Start Menu tile did not load both saved images.");
    }

    internal void RefreshCatalog()
    {
        appsByTarget.Clear();
        foreach (var app in session.Apps) appsByTarget.TryAdd(app.LaunchTarget, app);
        tileVisuals.PrepareIcons(session.Layout.Groups, appsByTarget);
        RefreshCatalog(Search.Text.Trim());
    }

    private void RefreshCatalog(string text)
    {
        appliedQuery = text;
        RefreshAppList(text);
        RenderTiles();
    }

    internal void RefreshAppList() => RefreshAppList(Search.Text.Trim());

    private void RefreshAppList(string text)
    {
        var groups = new List<StartMenuAppGroup>();
        if (text.Length == 0)
        {
            var appearance = session.Appearance;
            if (appearance.ShowRecentlyAdded) AddRecentGroup("RecentlyAdded", RecentAppLists.Added(session.Apps));
            if (appearance.ShowRecentlyUsed) AddRecentGroup("RecentlyUsed", session.RecentlyUsed());
        }

        var entries = text.Length == 0 ? session.Catalog : StartMenuSearch.FindApps(
            session.Apps, session.Layout.Groups.SelectMany(group => group.Tiles), text, presentation.Language);
        groups.AddRange(entries
            .OrderBy(app => app.SortName, StringComparer.CurrentCultureIgnoreCase)
            .GroupBy(app => app.SortLetter)
            .OrderBy(group => group.Key == "#" ? 1 : 0)
            .ThenBy(group => group.Key, StringComparer.CurrentCultureIgnoreCase)
            .Select(group => new StartMenuAppGroup(group.Key, AppRows(group, "", 0))));
        apps.Source = groups;
        Applications.ItemsSource = apps.View;
        AppIndex.ItemsSource = apps.View?.CollectionGroups;

        void AddRecentGroup(string section, AppEntry[] candidates)
        {
            if (candidates.Length == 0) return;
            bool expanded = expandedRecentSections.Contains(section);
            int count = expanded ? RecentAppLists.ExpandedCount : RecentAppLists.CollapsedCount;
            string? label = candidates.Length > RecentAppLists.CollapsedCount ? Text(expanded ? "Collapse" : "Expand") : null;
            groups.Add(new(Text(section), AppRows(candidates.Take(count), section, 0), section, label));
        }
    }

    private void ToggleRecentSection(object sender, RoutedEventArgs args)
    {
        if (sender is not Button { DataContext: StartMenuAppGroup { Section: { } section } group }) return;
        var candidates = section == "RecentlyAdded" ? RecentAppLists.Added(session.Apps) : session.RecentlyUsed();
        bool expanded = expandedRecentSections.Add(section);
        if (!expanded) expandedRecentSections.Remove(section);
        int count = expanded ? RecentAppLists.ExpandedCount : RecentAppLists.CollapsedCount;
        while (group.Count > count) group.RemoveAt(group.Count - 1);
        foreach (var row in AppRows(candidates.Take(count).Skip(group.Count), section, 0))
            group.Add(row);
        group.ExpandLabel = Text(expanded ? "Collapse" : "Expand");
    }

    private IEnumerable<StartMenuAppRow> AppRows(IEnumerable<AppEntry> entries, string parent, int depth)
    {
        foreach (var entry in entries)
        {
            string path = parent + '\0' + entry.Name;
            bool expanded = entry.IsFolder && expandedAppFolders.Contains(path);
            yield return new(entry, path, depth, expanded);
            if (expanded)
                foreach (var child in AppRows(entry.Children, path, depth + 1)) yield return child;
        }
    }

    private void ToggleAppFolder(StartMenuAppRow folder)
    {
        if (apps.Source is not List<StartMenuAppGroup> groups ||
            groups.FirstOrDefault(group => group.Contains(folder)) is not { } group) return;

        bool expanded = expandedAppFolders.Add(folder.Path);
        if (!expanded) expandedAppFolders.Remove(folder.Path);
        folder.Expanded = expanded;
        int index = group.IndexOf(folder) + 1;
        if (expanded)
        {
            foreach (var child in AppRows(folder.Entry.Children, folder.Path, folder.Depth + 1))
                group.Insert(index++, child);
        }
        else
        {
            while (index < group.Count && group[index].Depth > folder.Depth) group.RemoveAt(index);
        }
    }

    internal void RefreshLayout()
    {
        tileVisuals.PrepareIcons(session.Layout.Groups, appsByTarget);
        if (Search.Text.Trim().Length > 0) RefreshAppList();
        RenderTiles();
    }

    private void RenderTiles()
    {
        menuStyle = session.Style;
        transition.SetRestCorners(menuStyle == AppThemeStyle.Windows11);
        Groups.Children.Clear();
        foreach (var folder in session.Layout.Groups.SelectMany(group => group.Tiles).Where(tile => tile.IsTileFolder))
            folder.IsFolderExpanded = folder.Id == openedFolder;
        string filter = Search.Text.Trim();
        var visible = session.Layout.Groups.Where(group => filter.Length == 0 ||
            group.Tiles.Any(tile => StartMenuSearch.MatchesTile(tile, filter)));
        foreach (var row in visible.GroupBy(group => group.GroupRow).OrderBy(group => group.Key))
        {
            var rowCanvas = new Canvas
            {
                Tag = row.Key,
                Width = row.Max(group => TileWorkspaceMetrics.Left(group.GroupColumn) + group.VisualWidth),
                Height = row.Max(group => Math.Max(group.PixelHeight, 48)) + 36,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            foreach (var group in row)
            {
                var panel = BuildGroup(group, filter);
                Canvas.SetLeft(panel, TileWorkspaceMetrics.Left(group.GroupColumn) + group.TileCanvasHorizontalInset);
                rowCanvas.Children.Add(panel);
            }
            Groups.Children.Add(rowCanvas);
        }
        if (Groups.Children.Count == 0 && filter.Length == 0)
        {
            var empty = new Border { Height = 168, AllowDrop = true, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent),
                Child = new TextBlock { Text = Text("PinToStartTiles"), VerticalAlignment = VerticalAlignment.Center } };
            empty.DragOver += DragOver;
            empty.Drop += (_, args) =>
            {
                if (draggedApp is { } app && args.DataView.Contains(InternalDrag))
                    Run(() => session.Pin(app));
            };
            Groups.Children.Add(empty);
        }
    }


    private StackPanel BuildGroup(TileGroup group, string filter)
    {
        var panel = new StackPanel { Spacing = 5 };
        var header = new Button { Content = group.Name.Length == 0 ? Text("NameGroup") : group.Name,
            Style = (Style)Application.Current.Resources["SubtleButtonStyle"],
            Height = 31, CanDrag = true, AllowDrop = true };
        header.DragStarting += (_, args) =>
        {
            draggedGroup = group;
            args.Data.SetData(GroupDrag, group.Id);
            args.AllowedOperations = DataPackageOperation.Move;
        };
        header.DropCompleted += (_, _) => draggedGroup = null;
        header.DragOver += (_, args) =>
        {
            if (draggedGroup is { } source && source != group && args.DataView.Contains(GroupDrag))
            {
                args.AcceptedOperation = DataPackageOperation.Move;
                args.Handled = true;
            }
        };
        header.Drop += (_, args) =>
        {
            if (draggedGroup is not { } source || source == group || !args.DataView.Contains(GroupDrag)) return;
            args.Handled = true;
            Run(() => session.MoveGroup(source, group));
        };
        var actions = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = Text("GroupSettings") };
        edit.Click += async (_, _) => await EditGroupAsync(group);
        var folder = new MenuFlyoutItem { Text = Text("NewFolder") };
        folder.Click += (_, _) => Run(() => session.AddFolder(group));
        var command = new MenuFlyoutItem { Text = Text("NewTile") };
        command.Click += async (_, _) => await EditAsync(group, new TileItem { TargetType = TileTargetType.Command, Size = TileSize.Medium }, null, true);
        var remove = new MenuFlyoutItem { Text = Text("DeleteGroup") };
        remove.Click += async (_, _) => await DeleteGroupAsync(group);
        actions.Items.Add(edit);
        actions.Items.Add(folder);
        actions.Items.Add(command);
        actions.Items.Add(remove);
        var headerDragged = EnableButtonDrag(header);
        header.Click += (_, _) => { if (!headerDragged()) actions.ShowAt(header); };
        header.ContextFlyout = actions;
        panel.Children.Add(header);
        var canvas = new Canvas { Tag = group, Width = group.PixelWidth, Height = Math.Max(group.PixelHeight, 48),
            HorizontalAlignment = HorizontalAlignment.Left, AllowDrop = true, Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        canvas.DragOver += DragOver;
        canvas.Drop += (_, args) => DropOnGroup(group, canvas, args);
        foreach (var tile in group.Tiles)
        {
            if (!StartMenuSearch.MatchesTile(tile, filter)) continue;
            var button = TileButton(group, tile);
            Canvas.SetLeft(button, Win10TileMetrics.Left(tile.Column));
            Canvas.SetTop(button, tile.DisplayTop);
            canvas.Children.Add(button);
        }
        panel.Children.Add(canvas);
        if (group.Tiles.FirstOrDefault(tile => tile.IsTileFolder && tile.Id == openedFolder) is { } expanded)
        {
            var folderCanvas = new Canvas
            {
                Width = group.PixelWidth, Height = expanded.FolderRegionHeight, AllowDrop = true,
                Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent)
            };
            folderCanvas.DragOver += (_, args) =>
            {
                if (draggedTile is not { Tile.IsTileFolder: true }) DragOver(folderCanvas, args);
            };
            folderCanvas.Drop += (_, args) =>
            {
                if (!args.DataView.Contains(InternalDrag)) return;
                var point = args.GetPosition(folderCanvas);
                int column = Math.Max(0, (int)(point.X / Win10TileMetrics.CellPitch));
                int row = Math.Max(0, (int)(point.Y / Win10TileMetrics.CellPitch));
                args.Handled = true;
                if (draggedTile is { Tile.IsTileFolder: false } source)
                    Run(() => session.DropOnTile(source.Group, source.Folder, group, source.Tile, expanded, (column, row)));
                else if (draggedApp is { } app) Run(() => session.DropAppOnTile(app, group, expanded, (column, row)));
            };
            foreach (var child in expanded.FolderTiles.Where(tile => StartMenuSearch.MatchesTile(tile, filter)))
            {
                var button = TileButton(group, child, expanded);
                Canvas.SetLeft(button, Win10TileMetrics.Left(child.Column));
                Canvas.SetTop(button, Win10TileMetrics.Top(child.Row));
                folderCanvas.Children.Add(button);
            }
            Canvas.SetTop(folderCanvas, expanded.FolderRegionTop);
            canvas.Children.Add(folderCanvas);
        }
        return panel;
    }

    private Func<bool> EnableButtonDrag(Button button)
    {
        bool dragGesture = false;
        Windows.Foundation.Point? down = null;
        button.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, args) =>
        {
            dragGesture = false;
            down = args.GetCurrentPoint(Root).Properties.IsLeftButtonPressed ? args.GetCurrentPoint(Root).Position : null;
        }), true);
        button.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(async (_, args) =>
        {
            var point = args.GetCurrentPoint(Root);
            if (down is not { } start || !point.Properties.IsLeftButtonPressed ||
                Math.Abs(start.X - point.Position.X) + Math.Abs(start.Y - point.Position.Y) < 8) return;
            down = null;
            dragGesture = true;
            try { await button.StartDragAsync(args.GetCurrentPoint(button)); }
            catch (Exception error) { Status.Text = error.Message; }
        }), true);
        button.DragStarting += (_, _) => { down = null; dragGesture = true; };
        button.KeyDown += (_, _) => dragGesture = false;
        return () => dragGesture;
    }

    private Button TileButton(TileGroup group, TileItem tile, TileItem? folder = null)
    {
        var button = new Button
        {
            Width = tile.PixelWidth, Height = tile.PixelHeight,
            Tag = tile.Id,
            Padding = new Thickness(0),
            BorderThickness = new Thickness(0),
            Background = TryBrush(menuStyle == AppThemeStyle.Windows10 ? "#19FFFFFF" :
                Root.ActualTheme == ElementTheme.Dark ? "#18FFFFFF" : "#12000000"),
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            CornerRadius = new CornerRadius(menuStyle == AppThemeStyle.Windows11 ? 4 : 0),
            Content = tileVisuals.Create(tile),
            CanDrag = true,
            AllowDrop = folder == null
        };
        if (tile.HasCustomBackgroundColor && TryBrush(tile.BackgroundColor) is { } background) button.Background = background;
        if ((tile.HasCustomBackgroundColor || tile.ForegroundColor != "#FFFFFF") &&
            TryBrush(tile.ForegroundColor) is { } foreground) button.Foreground = foreground;
        AutomationProperties.SetName(button, tile.Name);
        var wasDragged = EnableButtonDrag(button);
        button.Click += (_, _) =>
        {
            if (wasDragged()) return;
            if (tile.IsTileFolder)
            {
                openedFolder = openedFolder == tile.Id ? null : tile.Id;
                RenderTiles();
            }
            else LaunchTile(tile, () => AppLauncher.Launch(tile));
        };
        button.DragStarting += (_, args) =>
        {
            draggedTile = (group, tile, folder);
            button.Opacity = 0.8;
            args.Data.SetData(InternalDrag, tile.Id);
            args.AllowedOperations = DataPackageOperation.Move;
        };
        button.DropCompleted += (_, _) => { draggedTile = null; button.Opacity = 1; };
        if (folder == null)
        {
            bool CanDropOnTile(DragEventArgs args)
            {
                if (!args.DataView.Contains(InternalDrag)) return false;
                if (tile.IsTileFolder)
                    return draggedApp != null || draggedTile is { Tile.IsTileFolder: false } source && source.Folder != tile;
                if (draggedApp == null && (draggedTile is not { Tile.IsTileFolder: false } moving || moving.Tile == tile)) return false;
                var point = args.GetPosition(button);
                return point.X >= button.ActualWidth / 4 && point.X <= button.ActualWidth * 3 / 4 &&
                    point.Y >= button.ActualHeight / 4 && point.Y <= button.ActualHeight * 3 / 4;
            }

            button.DragOver += (_, args) =>
            {
                if (CanDropOnTile(args))
                {
                    button.BorderBrush = (Brush)Application.Current.Resources["AccentFillColorDefaultBrush"];
                    button.BorderThickness = new Thickness(2);
                    DragOver(button, args);
                }
                else button.BorderThickness = new Thickness(0);
            };
            button.DragLeave += (_, _) => button.BorderThickness = new Thickness(0);
            button.Drop += (_, args) =>
            {
                button.BorderThickness = new Thickness(0);
                if (!CanDropOnTile(args)) return;
                args.Handled = true;
                Run(() =>
                {
                    if (draggedTile is { } source)
                        session.DropOnTile(source.Group, source.Folder, group, source.Tile, tile);
                    else if (draggedApp is { } app) session.DropAppOnTile(app, group, tile);
                });
            };
        }
        var menu = new MenuFlyout();
        var edit = new MenuFlyoutItem { Text = Text("TileSettings") };
        edit.Click += async (_, _) => await EditAsync(group, tile, folder);
        var unpin = new MenuFlyoutItem { Text = Text("UnpinFromStartTiles") };
        unpin.Click += (_, _) => Run(() => session.Unpin(tile));
        menu.Items.Add(edit);
        if (!tile.IsTileFolder)
        {
            var resize = new MenuFlyoutSubItem { Text = Text("Resize") };
            foreach (var value in Enum.GetValues<TileSize>())
            {
                var choice = new MenuFlyoutItem { Text = SizeLabel(value), IsEnabled = tile.Size != value };
                choice.Click += (_, _) => Run(() => session.EditTile(group, tile, folder, item => item.Size = value));
                resize.Items.Add(choice);
            }
            menu.Items.Add(resize);
        }
        menu.Items.Add(unpin);
        if (!tile.IsTileFolder && tile.TargetType != TileTargetType.Folder)
        {
            var admin = new MenuFlyoutItem { Text = Text("RunAsAdministrator") };
            admin.Click += (_, _) => LaunchTile(tile, () => AppLauncher.LaunchAsAdministrator(tile));
            menu.Items.Add(admin);
        }
        if (AppLauncher.CanOpenFileLocation(tile, session.Apps))
        {
            var location = new MenuFlyoutItem { Text = Text("OpenFileLocation") };
            location.Click += (_, _) => Launch(() => AppLauncher.OpenFileLocation(tile, session.Apps), tile.Name);
            menu.Items.Add(location);
        }
        if (TaskbarPinner.CanPin(tile))
        {
            var pin = new MenuFlyoutItem { Text = Text("PinToTaskbar") };
            pin.Click += async (_, _) => await PinTaskbarAsync(() => TaskbarPinner.RequestPinAsync(tile));
            menu.Items.Add(pin);
        }
        if (AppUninstaller.CanUninstall(tile, session.Apps))
        {
            var uninstall = new MenuFlyoutItem { Text = Text("Uninstall") };
            uninstall.Click += (_, _) => Launch(() => AppUninstaller.Open(tile, session.Apps), tile.Name);
            menu.Items.Add(uninstall);
        }
        if (tile.IsTileFolder)
        {
            var dissolve = new MenuFlyoutItem { Text = Text("DissolveFolder") };
            dissolve.Click += (_, _) => Run(() => session.DissolveFolder(tile));
            menu.Items.Add(dissolve);
        }
        button.ContextFlyout = menu;
        return button;
    }

    private async Task EditAsync(TileGroup group, TileItem tile, TileItem? folder, bool create = false)
    {
        if (dialogOpen) return;
        dialogOpen = true;
        try
        {
            var name = new TextBox { Header = Text("TileName"), Text = tile.Name };
            var sizes = Enum.GetValues<TileSize>();
            var size = new ComboBox { Header = Text("TileSize"), ItemsSource = sizes.Select(SizeLabel).ToArray(),
                SelectedIndex = Array.IndexOf(sizes, tile.Size), IsEnabled = !tile.IsTileFolder };
            var showTitle = new CheckBox { Content = Text("ShowTitle"), IsChecked = tile.ShowTitle };
            var background = new TextBox { Header = Text("BackgroundColor"),
                Text = tile.HasCustomBackgroundColor ? tile.BackgroundColor : "", PlaceholderText = "#RRGGBB" };
            var foreground = new TextBox { Header = Text("TextColor"), Text = tile.ForegroundColor, PlaceholderText = "#RRGGBB" };
            var titlePosition = EnumChoice("TitlePosition", tile.TitlePosition);
            var iconPosition = EnumChoice("IconPosition", tile.IconPosition);
            var iconSize = new NumberBox { Header = Text("IconSize"), Value = tile.IconSize, Minimum = 16, Maximum = 204 };
            var scale = new NumberBox { Header = Text("BackgroundScale"), Value = tile.BackgroundImageScale,
                Minimum = 0.5, Maximum = 3, SmallChange = 0.1, SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var iconPath = new TextBox { Header = Text("Icon"), Text = tile.IconPath, MinWidth = 250 };
            var backgroundPath = new TextBox { Header = Text("BackgroundImage"), Text = tile.BackgroundImagePath, MinWidth = 250 };
            var target = new TextBox { Header = Text("LaunchTarget"), Text = tile.LaunchTarget,
                IsReadOnly = tile.TargetType != TileTargetType.Command };
            var arguments = new TextBox { Header = Text("Arguments"), Text = tile.Arguments };
            var directory = new TextBox { Header = Text("WorkingDirectory"), Text = tile.WorkingDirectory };
            var administrator = new CheckBox { Content = Text("RunAsAdministrator"), IsChecked = tile.RunAsAdministrator };
            var stack = new StackPanel { Spacing = 10 };
            stack.Children.Add(name);
            stack.Children.Add(size);
            stack.Children.Add(showTitle);
            TextBox? editColor = null;
            ContentDialog? parent = null;
            void ChooseColor(TextBox field) { editColor = field; parent?.Hide(); }
            stack.Children.Add(ColorField(background, ChooseColor));
            stack.Children.Add(ColorField(foreground, ChooseColor));
            stack.Children.Add(titlePosition);
            stack.Children.Add(ImagePicker(iconPath));
            var initialKind = tile.IconSourceKind == CustomIconSourceKind.Default && tile.IconPath.Length > 0
                ? CustomIconSourceKind.LocalFile : tile.IconSourceKind;
            var sourceKind = new ComboBox { Header = Text("Icon"), ItemsSource = new[] { Text("DefaultAppIcon"),
                Text("ChooseLocalFile"), Text("Network"), Text("SVGIcon") }, SelectedIndex = (int)initialKind };
            var editSource = new Button();
            void UpdateSource()
            {
                var selected = (CustomIconSourceKind)sourceKind.SelectedIndex;
                editSource.Visibility = selected is CustomIconSourceKind.Network or CustomIconSourceKind.Svg ? Visibility.Visible : Visibility.Collapsed;
                editSource.Content = Text(selected == CustomIconSourceKind.Svg ? "SVGIcon" : "ImageURL");
            }
            sourceKind.SelectionChanged += (_, _) => UpdateSource();
            iconPath.TextChanged += (_, _) => sourceKind.SelectedIndex = (int)CustomIconSourceKind.LocalFile;
            UpdateSource();
            stack.Children.Add(sourceKind);
            stack.Children.Add(editSource);
            stack.Children.Add(iconPosition);
            stack.Children.Add(iconSize);
            stack.Children.Add(ImagePicker(backgroundPath));
            stack.Children.Add(scale);
            if (!tile.IsTileFolder)
                foreach (var field in new FrameworkElement[] { target, arguments, directory, administrator }) stack.Children.Add(field);
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Text("TileSettings"),
                Content = new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
                PrimaryButtonText = Text("SaveChanges"), CloseButtonText = Text("Cancel") };
            var store = new CustomIconStore(session.DataRoot, ValidateImageAsync);
            parent = dialog;
            TileIconSourceDialog.Selection? prepared = new(initialKind, tile.IconSourceValue, tile.IconPath);
            bool openSource = false;
            editSource.Click += (_, _) => { openSource = true; dialog.Hide(); };
            while (true)
            {
                var result = await dialog.ShowAsync();
                if (editColor is { } field)
                {
                    editColor = null;
                    var picker = new ColorPicker { IsAlphaEnabled = true };
                    if (TryBrush(field.Text) is { } brush) picker.Color = brush.Color;
                    var colorDialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Text("ChooseAColor"),
                        Content = picker, PrimaryButtonText = Text("Apply"), CloseButtonText = Text("Cancel") };
                    if (await colorDialog.ShowAsync() == ContentDialogResult.Primary) field.Text = picker.Color.ToString();
                    continue;
                }
                var selection = (CustomIconSourceKind)sourceKind.SelectedIndex;
                if (openSource || result == ContentDialogResult.Primary && selection is (CustomIconSourceKind.Network or CustomIconSourceKind.Svg)
                    && (prepared?.Kind != selection || !File.Exists(prepared.Path)))
                {
                    openSource = false;
                    var value = await TileIconSourceDialog.ShowAsync(Root.XamlRoot, store, selection, prepared, Text);
                    if (value != null) prepared = value;
                    continue;
                }
                if (result != ContentDialogResult.Primary) return;
                break;
            }
            if (name.Text.Trim() is not { Length: > 0 } title) return;
            var fill = background.Text.Trim();
            var ink = foreground.Text.Trim();
            if ((fill.Length != 0 && TryBrush(fill) == null) || TryBrush(ink) == null)
            {
                Status.Text = Text("EnterARRGGBBOrAARRGGBBHexValueOrAWPFColorName");
                return;
            }
            string icon = iconPath.Text.Trim(), backdrop = backgroundPath.Text.Trim(), workdir = directory.Text.Trim();
            var kind = (CustomIconSourceKind)sourceKind.SelectedIndex;
            if (kind == CustomIconSourceKind.Default) icon = "";
            else if (kind is CustomIconSourceKind.Network or CustomIconSourceKind.Svg) icon = prepared!.Path;
            if ((icon != tile.IconPath && icon.Length > 0 && !File.Exists(icon)) ||
                (backdrop != tile.BackgroundImagePath && backdrop.Length > 0 && !File.Exists(backdrop)))
            {
                Status.Text = Text(icon != tile.IconPath && icon.Length > 0 && !File.Exists(icon)
                    ? "TheIconSourceDoesNotExist" : "TheBackgroundImageDoesNotExist");
                return;
            }
            if (workdir != tile.WorkingDirectory && workdir.Length > 0 && !Directory.Exists(workdir))
            {
                Status.Text = Text("TheWorkingDirectoryDoesNotExist");
                return;
            }
            if (tile.TargetType == TileTargetType.Command && string.IsNullOrWhiteSpace(target.Text))
            {
                Status.Text = Text("EnterALaunchTargetFirst");
                return;
            }
            void Apply(TileItem item)
            {
                item.Name = title;
                item.ShowTitle = showTitle.IsChecked == true;
                if (fill.Length == 0) item.ClearCustomBackgroundColor();
                else item.BackgroundColor = fill;
                item.ForegroundColor = ink;
                item.TitlePosition = Enum.GetValues<TileTitlePosition>()[titlePosition.SelectedIndex];
                item.IconPosition = Enum.GetValues<TileIconPosition>()[iconPosition.SelectedIndex];
                if (double.IsFinite(iconSize.Value)) item.IconSize = iconSize.Value;
                if (double.IsFinite(scale.Value)) item.BackgroundImageScale = scale.Value;
                item.BackgroundImagePath = backdrop;
                item.IconPath = icon;
                item.IconSourceKind = kind;
                item.IconSourceValue = kind is CustomIconSourceKind.Network or CustomIconSourceKind.Svg ? prepared!.Source : icon;
                if (!item.IsTileFolder)
                {
                    item.Size = sizes[size.SelectedIndex];
                    item.LaunchTarget = target.Text.Trim();
                    item.Arguments = arguments.Text;
                    item.WorkingDirectory = workdir;
                    item.RunAsAdministrator = administrator.IsChecked == true;
                }
            }
            if (create) { Apply(tile); session.AddTile(group, tile); }
            else session.EditTile(group, tile, folder, Apply);
        }
        catch (Exception error) { Status.Text = StartMenuErrors.Describe(error, Text); }
        finally { dialogOpen = false; }
    }

    private static async Task ValidateImageAsync(byte[] data, string extension)
    {
        using var memory = new MemoryStream(data);
        using var stream = memory.AsRandomAccessStream();
        if (extension == ".svg")
        {
            if (await new SvgImageSource().SetSourceAsync(stream) != SvgImageSourceLoadStatus.Success)
                throw StartMenuErrors.WithMessage(new InvalidDataException(), "TheSVGCouldNotBeRenderedCheckTheSource");
        }
        else await new BitmapImage().SetSourceAsync(stream);
    }

    private static string SizeLabel(TileSize value) => $"{value.ColumnSpan()} × {value.RowSpan()}";

    private FrameworkElement ColorField(TextBox field, Action<TextBox> choose)
    {
        var button = new Button { Content = Text("ChooseAColor"), VerticalAlignment = VerticalAlignment.Bottom };
        button.Click += (_, _) => choose(field);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(field);
        panel.Children.Add(button);
        return panel;
    }

    private ComboBox EnumChoice<T>(string label, T value) where T : struct, Enum
    {
        var values = Enum.GetValues<T>();
        return new ComboBox { Header = Text(label), ItemsSource = values.Select(item => Text(item.ToString())).ToArray(),
            SelectedIndex = Math.Max(0, Array.IndexOf(values, value)) };
    }

    private StackPanel ImagePicker(TextBox path)
    {
        var button = new Button { Content = Text("Browse"), VerticalAlignment = VerticalAlignment.Bottom };
        button.Click += async (_, _) =>
        {
            try
            {
                var picker = new FileOpenPicker();
                foreach (string extension in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".svg", ".ico", ".exe", ".dll" })
                    picker.FileTypeFilter.Add(extension);
                WinRT.Interop.InitializeWithWindow.Initialize(picker, WinRT.Interop.WindowNative.GetWindowHandle(this));
                if (await picker.PickSingleFileAsync() is { } file) path.Text = file.Path;
            }
            catch (Exception error) { Status.Text = StartMenuErrors.Describe(error, Text); }
        };
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        panel.Children.Add(path);
        panel.Children.Add(button);
        return panel;
    }

    private async Task PinTaskbarAsync(Func<Task<bool>> pin)
    {
        try
        {
            if (!await pin()) Status.Text = Text("CouldNotPinToTaskbar");
        }
        catch (Exception error) { Status.Text = StartMenuErrors.Describe(error, Text); }
    }

    private async void AddGroup(object sender, RoutedEventArgs args) => await EditGroupAsync(null);

    private async Task EditGroupAsync(TileGroup? group)
    {
        if (dialogOpen) return;
        dialogOpen = true;
        try
        {
            var name = new TextBox { Header = Text("NameGroup"), Text = group?.Name ?? "" };
            var panel = new StackPanel { Spacing = 8 };
            panel.Children.Add(name);
            var width = new NumberBox { Header = Text("Width"), Value = group?.WidthUnits ?? 4,
                Minimum = TileWorkspaceMetrics.MinimumGroupWidthUnits, Maximum = TileWorkspaceMetrics.MaximumGroupWidthUnits,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            var height = new NumberBox { Header = Text("Height"), Value = group?.HeightUnits ?? 0,
                Minimum = 0, Maximum = TileWorkspaceMetrics.MaximumGroupHeightUnits,
                SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline };
            if (group != null) { panel.Children.Add(width); panel.Children.Add(height); }
            var dialog = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Text(group == null ? "CustomGroup" : "GroupSettings2"),
                Content = panel, PrimaryButtonText = Text("SaveChanges"), CloseButtonText = Text("Cancel") };
            if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
            if (group == null) session.AddGroup(name.Text.Trim());
            else session.EditGroup(group, name.Text.Trim(),
                double.IsNaN(width.Value) ? group.WidthUnits : (int)width.Value,
                double.IsNaN(height.Value) ? group.HeightUnits : (int)height.Value);
        }
        catch (Exception error) { Status.Text = StartMenuErrors.Describe(error, Text); }
        finally { dialogOpen = false; }
    }

    private async Task DeleteGroupAsync(TileGroup group)
    {
        if (dialogOpen) return;
        dialogOpen = true;
        try
        {
            var confirm = new ContentDialog { XamlRoot = Root.XamlRoot, Title = Text("DeleteGroup"),
                Content = Text("DeletingThisGroupUnpinsEveryTileInItContinue"), PrimaryButtonText = Text("DeleteGroup"),
                CloseButtonText = Text("Cancel"), DefaultButton = ContentDialogButton.Close };
            if (await confirm.ShowAsync() == ContentDialogResult.Primary) session.RemoveGroup(group);
        }
        catch (Exception error) { Status.Text = StartMenuErrors.Describe(error, Text); }
        finally { dialogOpen = false; }
    }

    private void AppDragStarting(object sender, DragItemsStartingEventArgs args)
    {
        if (args.Items.FirstOrDefault() is not StartMenuAppRow { Entry: { IsFolder: false } app })
        {
            args.Cancel = true;
            return;
        }
        draggedApp = app;
        args.Data.SetData(InternalDrag, app.LaunchTarget);
        args.Data.RequestedOperation = DataPackageOperation.Copy;
    }

    private void DragFinished(ListViewBase sender, DragItemsCompletedEventArgs args) => draggedApp = null;
    private void DragOver(object sender, DragEventArgs args)
    {
        if (!args.DataView.Contains(InternalDrag)) return;
        args.AcceptedOperation = draggedTile.HasValue ? DataPackageOperation.Move :
            draggedApp is not null ? DataPackageOperation.Copy : DataPackageOperation.None;
        args.Handled = true;
    }

    private void DropOnGroup(TileGroup group, Canvas canvas, DragEventArgs args)
    {
        if (!args.DataView.Contains(InternalDrag)) return;
        args.Handled = true;
        var point = args.GetPosition(canvas);
        int col = Math.Max(0, (int)(point.X / Win10TileMetrics.CellPitch));
        int row = Math.Max(0, (int)(TileFolderLayout.ToLogicalY(group, point.Y) / Win10TileMetrics.CellPitch));
        if (draggedTile is { } tile) Run(() => session.Move(tile.Group, tile.Folder, group, tile.Tile, col, row));
        else if (draggedApp is { } app) Run(() => session.Pin(app, group, col, row));
    }

    private void WorkspaceDragOver(object sender, DragEventArgs args)
    {
        if (args.DataView.Contains(InternalDrag))
        {
            if (FindDropCanvas(args) != null) DragOver(sender, args);
            return;
        }
        if (draggedGroup == null || !args.DataView.Contains(GroupDrag)) return;
        args.AcceptedOperation = DataPackageOperation.Move;
        args.Handled = true;
    }

    private void WorkspaceDrop(object sender, DragEventArgs args)
    {
        if (args.DataView.Contains(InternalDrag) && FindDropCanvas(args) is { Tag: TileGroup group } canvas)
        {
            DropOnGroup(group, canvas, args);
            return;
        }
        if (draggedGroup is not { } source || !args.DataView.Contains(GroupDrag)) return;
        var point = args.GetPosition(Groups);
        int row = 0;
        foreach (var band in Groups.Children.OfType<Canvas>())
        {
            row = (int)band.Tag;
            if (point.Y < band.TransformToVisual(Groups).TransformPoint(default).Y + band.ActualHeight) break;
            row++;
        }
        int column = Math.Max(0, (int)(point.X / TileWorkspaceMetrics.ColumnPitch));
        Run(() => session.MoveGroup(source, new TileGroupCell(column, row), TileWorkspaceMetrics.ColumnsForWidth(Workspace.ViewportWidth)));
        args.Handled = true;
    }

    private Canvas? FindDropCanvas(DragEventArgs args)
    {
        foreach (var row in Groups.Children.OfType<Canvas>().Reverse())
        foreach (var canvas in row.Children.OfType<StackPanel>().SelectMany(panel => panel.Children.OfType<Canvas>()))
        {
            var position = args.GetPosition(canvas);
            if (position.Y >= 0 && position.X >= 0 && position.X < canvas.Width) return canvas;
        }
        return null;
    }

    private void ScrollDuringDrag(object sender, DragEventArgs args)
    {
        if (draggedGroup == null && draggedTile == null && draggedApp == null) return;
        long now = Environment.TickCount64;
        if (now - lastScroll < 24) return;
        var p = args.GetPosition(Workspace);
        static double Step(double point, double end) => point < 32 ? -12 : point > end - 32 ? 12 : 0;
        double x = Step(p.X, Workspace.ActualWidth), y = Step(p.Y, Workspace.ActualHeight);
        if (x == 0 && y == 0) return;
        lastScroll = now;
        Workspace.ChangeView(Workspace.HorizontalOffset + x, Workspace.VerticalOffset + y, null, true);
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) => ApplySearchQuery();

    private void ApplySearchQuery()
    {
        string query = Search.Text.Trim();
        if (query != appliedQuery) RefreshCatalog(query);
    }
    private void OpenSettings(object sender, RoutedEventArgs args) { HideMenu(); settings(); }

    private void UpdateAppMenu(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.InRecycleQueue)
        {
            args.ItemContainer.ContextFlyout = null;
            return;
        }
        if (args.Phase != 0 || args.Item is not StartMenuAppRow row) return;
        args.ItemContainer.ContextFlyout = null;
        if (row.Entry.IsFolder) return;
        var app = row.Entry;
        var menu = new MenuFlyout();
        var pin = new MenuFlyoutItem { Text = Text("PinToStartTiles") };
        pin.Click += (_, _) => Run(() => session.Pin(app));
        menu.Items.Add(pin);
        if (app.CanOpenFileLocation)
        {
            var location = new MenuFlyoutItem { Text = Text("OpenFileLocation") };
            location.Click += (_, _) => Launch(() => AppLauncher.OpenFileLocation(app), app.Name);
            menu.Items.Add(location);
        }
        if (TaskbarPinner.CanPin(app))
        {
            var taskbar = new MenuFlyoutItem { Text = Text("PinToTaskbar") };
            taskbar.Click += async (_, _) => await PinTaskbarAsync(() => TaskbarPinner.RequestPinAsync(app));
            menu.Items.Add(taskbar);
        }
        if (AppUninstaller.CanUninstall(app))
        {
            var uninstall = new MenuFlyoutItem { Text = Text("Uninstall") };
            uninstall.Click += (_, _) => Launch(() => AppUninstaller.Open(app), app.Name);
            menu.Items.Add(uninstall);
        }
        args.ItemContainer.ContextFlyout = menu;
    }
    private void LaunchApp(object sender, ItemClickEventArgs args)
    {
        if (args.ClickedItem is not StartMenuAppRow row) return;
        if (row.Entry.IsFolder) ToggleAppFolder(row);
        else Launch(() => AppLauncher.Launch(row.Entry), row.Entry.Name, () => session.RecordAppLaunch(row.Entry));
    }

    private void LaunchTile(TileItem tile, Func<bool> start) => Launch(start, tile.Name, () =>
    {
        if (RecentAppLists.FindTarget(session.Apps, tile.LaunchTarget) is { } app)
            session.RecordAppLaunch(app);
    });

    private void Launch(Func<bool> start, string name, Action? launched = null) => Run(() =>
    {
        if (start())
        {
            HideMenu();
            launched?.Invoke();
        }
        else Status.Text = Text("LaunchFailed") + " " + name;
    });

    private void Run(Action action)
    {
        try { action(); }
        catch (Exception error) { Status.Text = StartMenuErrors.Describe(error, Text); }
    }

    internal void RefreshPresentation()
    {
        Title = Text("Title");
        Search.PlaceholderText = Text("SearchAppsAndTiles");
        AutomationProperties.SetName(AddGroupButton, Text("CustomGroup"));
        AutomationProperties.SetName(ListDivider, Text("ResizeAppList"));
        RefreshRail();
        presentation.ApplyTo(Root);
        RefreshAppList();
        RenderTiles();
    }

    internal void ReloadPreferences()
    {
        savedSize = sizeStore.Load();
        RefreshRail();
    }

    private string Text(string key) => presentation.Text("StartMenu_" + key);
    private static SolidColorBrush? TryBrush(string value)
    {
        if (!value.StartsWith('#') || value.Length is not (7 or 9) ||
            !uint.TryParse(value.AsSpan(1), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb)) return null;
        byte alpha = value.Length == 9 ? (byte)(rgb >> 24) : (byte)255;
        return new SolidColorBrush(Windows.UI.Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    }
}
