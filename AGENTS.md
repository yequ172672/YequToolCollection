# YequToolCollection

Build and test the root `YequToolCollection.sln` on Windows using the .NET 10 SDK. Shared framework, language and nullable settings live in `Directory.Build.props`.

Store task caches, temporary scripts and disposable test data under the worktree's `.tmp/` directory. Set `TEMP` and `TMP` for build and test processes. Use the resolved worktree path for clipboard fixtures so the profile reparse-point guard stays enabled.

- `src/YequToolCollection.Contracts` defines framework-free module lifecycle and IPC contracts. Keep it independent of desktop frameworks and feature implementations.
- `src/YequToolCollection.Windows` owns the managed Runner transport and Windows autostart configuration. The shared tests still exercise the original WPF Contracts, UI resources and Windows services in `src/Compatibility.Wpf`.
- `src/YequToolCollection.UI` owns shared WinUI Fluent resources, presentation, the shortcut recorder and window chrome. `Directory.WinUI.props` pins the Windows App SDK and x64 unpackaged configuration. `src/YequToolCollection.UIHost` owns the WinUI settings window, preferences, localization and Runner connection.
- `src/YequToolCollection.Maintenance` owns the installer. `publish.ps1` builds the WinUI distribution with the native Runner at its root.
- `native/YequToolCollection.Runner` builds the x64 `YequToolCollection.exe` launcher and owns tray, input, clipboard notifications, the pipe servers and child supervision. The solution builds Runner through UIHost. The distribution places Runner at the root, UIHost under `UI/` and the installer under `Maintenance/`.
- `src/YequToolCollection.Features.Clipboard` owns clipboard history and its profile. `src/YequToolCollection.Features.StartMenu` owns the catalog, tile layout and WinUI Start Menu. The publish script builds its x64 shell integration from `native/`.
- `src/YequToolCollection.Features.Screenshot` owns screenshot commands, settings, capture/editor services and the native DXGI/D2D bridge. UIHost owns its settings page, capture workflow and PNG export. See the Screenshot AGENTS.md for coordinate conventions.
- `src/YequToolCollection.Features.Yanzi` owns local launcher search, menu layout and the extension profile. UIHost embeds its WinUI settings, adapts the Start Menu application catalog and merges Yanzi hotkey and mouse-hold contributions with the other Runner bindings. Publish the local script worker and its dependencies under `UI/ScriptHost/`.
- UIHost owns GitHub release checks and download staging. Maintenance validates and replaces the installed payload. Keep the Release asset filename and version contract in [README.md](README.md) aligned with `publish.ps1`. The root solution includes the Clipboard, StartMenu, Screenshot and Yanzi test projects.
- `tests/YequToolCollection.Tests` exercises the shared layers and Host installation. Use disposable profiles, private test pipe names, disposable registry subkeys and temporary shortcut directories for integration checks.

Treat ClipboardPlus, TileStart and Tier as read-only reference repositories. Keep upstream attributions in NOTICE and package the corresponding LICENSES texts with the Host. Module integration and activation contracts are described in [README.md](README.md).
