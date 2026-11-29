# YequToolCollection

YequToolCollection hosts clipboard history, a Start menu and the Screenshot module scaffold in one Windows desktop process. Modules share the Host's tray icon, settings window and input services.

## Build and run

Use Windows, the .NET 10 SDK with Windows Desktop support, Visual Studio 2022 x64 C++ build tools and a Windows SDK. The Start Menu project builds the shell hook and watcher into `StartMenu/native` in the Host output. From the repository root run

```powershell
dotnet build YequToolCollection.sln
dotnet test YequToolCollection.sln
dotnet run --project src/YequToolCollection.Host -- --profile "$env:TEMP\YequToolCollection-dev"
```

The first launch opens Settings. Use `--background` for tray-only startup. The default profile is `%LOCALAPPDATA%\YequToolCollection`. General settings are saved to `host.json` when you choose Apply. Autostart applies to the Windows user. Its Run entry or interactive logon task starts the Host with the chosen profile.

## Install, update, and uninstall

Run `.\publish.ps1` to build the framework-dependent Windows x64 Release under `publish\YequToolCollection`. Install the x64 .NET 10 Windows Desktop Runtime on the target machine. Distribute the entire directory, which contains `YequToolCollection.exe`, `Uninstall.exe`, `StartMenu\`, and `Licenses\`. The app bundles its managed dependencies and extracts the native SQLite library to the .NET bundle cache on startup.

Launch `YequToolCollection.exe` from the published directory to install into `%LOCALAPPDATA%\Programs\YequToolCollection`, register with Windows Installed Apps, and add a Start Menu shortcut. Launch a newer published copy the same way to replace the installed payload, or pass `--update`. Use `--install-dir <path>` to select a dedicated alternate directory. An explicit `--profile <dir>` or `--no-install` keeps an external copy portable, and `--install` overrides that choice. Installed launches repair their Windows registration.

Uninstall from Windows Installed Apps, run the installed `Uninstall.exe`, or run `YequToolCollection.exe --uninstall`. Add `--quiet` for silent removal. The default profile is retained unless you add `--purge-profile`.

## Activation

There is one Host per Windows user and interactive session, including when a different profile is supplied. For an isolated smoke test, close any running Host before starting with a temporary profile. A second invocation forwards its command to the primary instance.

| Argument | Action |
| --- | --- |
| `--settings` | Open or focus General settings |
| `--about` | Open About & Licenses in the same window |
| `--activate <module-id> <command>` | Route a command to a running module |
| `--shutdown` | Stop modules and close the Host |

The current-user message pipe is named `YequToolCollection.{SID}.{SessionId}`. Send one UTF-8 JSON message, such as `{"Kind":"OpenSettings","Command":"about"}`. A byte of 1 acknowledges queueing. A byte of 0 rejects an invalid command. The packaged shell hook uses `YequToolCollection.StartMenu.{SessionId}`. When the legacy name `TileStart.Host` is available, the Host also serves `OPEN` and the short `SHELL_OPEN` acknowledgment/confirmation handshake there. It accepts legacy opens only while the module is running.

## Adding a feature

1. Implement `IUtilityModule` in the feature assembly and reference Contracts. Return an instance from `BuiltInModules.Create()` in the Host composition root. Built-in module IDs are `clipboard`, `startmenu` and `screenshot`. Each supports `open`.
2. Keep `ModuleContext` from initialization. Acquire keyboard bindings and other subscriptions in `StartAsync` and release them in `StopAsync`. Pause and resume call these same methods. Register bare Win and Win+V through `IKeyboardArbitrator.Bind` and suspend arbitration while recording a shortcut. Use `IHotkeyService.RegisterBatch` for ordinary chords.
3. Implement `ISettingsPageProvider` for settings sections and their Apply callbacks. Use globally unique section IDs. Implement `ITrayMenuContribution` for status and action entries. The Host supplies a pause toggle for each registered module.
4. Use the shared `ShellWindow` style, `ProductIcon` resource and `UsePresentation(context.Theme)` for module windows. Freeze the foreground target before opening a popup and call `IsValid` again before using it. Register internal editable WPF controls or native child HWNDs explicitly and dispose their registrations on teardown.

The dispatcher owns the message-only HWND for hotkeys and clipboard notifications, and a hidden top-level HWND receives Explorer broadcasts. Clipboard notifications signal the feature to enqueue work on its STA worker. The Clipboard module owns its clipboard-owner HWND and data access. The Host profile keeps module data in the `clipboard`, `startmenu` and `screenshot` subdirectories alongside Host settings and diagnostics.

## Licensing

The project carries Tier's GPLv3 license. The About & Licenses page reads the same notices and license texts that ship with the executable. See [NOTICE](NOTICE), [LICENSE](LICENSE) and [LICENSES](LICENSES/).
