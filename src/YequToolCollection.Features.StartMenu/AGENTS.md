# Start Menu module

- `StartMenuModule.cs` owns the menu window, bare Win arbitration lease, activation pipe and native watcher. Keep process lifetime, tray icon, host theme and language selection in the Host.
- The native pin watcher debounces Windows Start data and shortcut changes. Imports append to the workspace and retain imported tiles when Windows unpins them.
- `Controllers/`, `Tiles/`, `Applications/` and `Persistence/` contain the ported app pane, tile grid, layout and launch logic. Stores use the Start Menu directory under `ModuleContext.ProfileDirectory`.
- `Settings/` and `Backup/` provide settings pages. `Themes/` and `Localization/` scope module resources to its views. Use shared UI brush tokens and keep tile geometry independent of host theme.
- `Shell/OpenRequestServer.cs` uses `YequToolCollection.StartMenu.{SessionId}`. Keep the connection, acknowledgement and confirmation within the native 75 ms budget. Explorer only consumes the gesture after writing the confirmation.
- The project builds the x64 `TileStart.ShellHook.dll` and `TileStart.Injector.exe` with Visual Studio 2022 C++ build tools and a Windows SDK. Both are copied to `StartMenu/native` beside the managed build output. The watcher loads its sibling hook and exits on the module stop event or Host process exit.
- Run `dotnet build src/YequToolCollection.Features.StartMenu/YequToolCollection.Features.StartMenu.csproj` and `dotnet test tests/YequToolCollection.StartMenu.Tests/YequToolCollection.StartMenu.Tests.csproj` from the repository root. Tests use disposable directories and private pipe names.
- Keep TileStart attribution in `NOTICE` and retain its Apache-2.0 license and Microsoft AcrylicNoise attribution in build and publish outputs.
