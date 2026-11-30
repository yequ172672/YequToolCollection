# Start Menu module

- The runtime project builds the application catalog, tile layout, persistence, backup and shell integration. Stores use the `startmenu/` subdirectory of the UIHost profile and retain existing on-disk formats.
- `WinUI/` provides the menu, settings, backup and tile editor. `StartMenuSession` preloads the hidden panel, catalog and icons on the UI dispatcher. Only an open request may show or activate the panel. Keep window placement in physical pixels and the tile workspace in XAML DIPs.
- `Windowing/WindowSizeStore` and `Navigation/NavigationPreferencesStore` retain TileStart's window and rail preferences in the module profile. WinUI resolves manifest logos by application and tile size, then decodes shell icons through WIC.
- During open and close, cloak the interactive HWND and animate its client thumbnail on the composition-only popup. A change to this path needs a composited desktop frame check with a visible background around the moving menu.
- The native pin watcher debounces Windows Start data and shortcut changes. It updates the persisted layout without constructing a menu window and retains imported tiles when Windows unpins them.
- Runner owns the shell activation pipe and bare Win registration. Keep the shell acknowledgement and confirmation within its native 75 ms budget.
- The package and native test fixture place the x64 `TileStart.ShellHook.dll` and `TileStart.Injector.exe` together in `StartMenu/native`. The watcher exits on the module stop event or UIHost exit.
- Run the solution build and `tests/YequToolCollection.StartMenu.Tests/YequToolCollection.StartMenu.Tests.csproj` for runtime tests. The published WinUI smoke checks the panel, and the native Runner suite exercises the shell handshake on private pipes.
- Keep TileStart attribution in `NOTICE` and retain its Apache-2.0 license and Microsoft AcrylicNoise attribution in build and publish outputs.
