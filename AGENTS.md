# YequToolCollection

Build and test the root `YequToolCollection.sln` on Windows using the .NET 10 SDK. Shared framework, language and nullable settings live in `Directory.Build.props`.

- `src/YequToolCollection.Contracts` defines the module lifecycle and service interfaces. Keep it independent of feature implementations.
- `src/YequToolCollection.UI` owns shared WPF resources, localization, window chrome and backdrop handling.
- `src/YequToolCollection.Windows` owns native windows, input arbitration, hotkeys, foreground tracking and activation transport.
- `src/YequToolCollection.Host` builds `YequToolCollection.exe`, composes the services and modules, and owns the application, settings window, profile, tray icon and per-user installation. Use `publish.ps1` for the framework-dependent distribution, including `Uninstall.exe`.
- `src/YequToolCollection.Features.Clipboard` owns clipboard history and its profile. `src/YequToolCollection.Features.StartMenu` owns the Start menu and builds its x64 shell integration from `native/`.
- `src/YequToolCollection.Features.Screenshot` owns screenshot commands, settings and the capture/editor contracts. See its AGENTS.md for implementation ownership and coordinate conventions.
- The Host owns product update checks and references all three features. The root solution includes their Clipboard, StartMenu and Screenshot test projects.
- `tests/YequToolCollection.Tests` exercises the shared layers and Host installation. Use disposable profiles, private test pipe names, disposable registry subkeys and temporary shortcut directories for integration checks.

Treat ClipboardPlus, TileStart and Tier as read-only reference repositories. Keep upstream attributions in NOTICE and package the corresponding LICENSES texts with the Host. Module integration and activation contracts are described in [README.md](README.md).
