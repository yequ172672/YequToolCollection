# YequToolCollection

YequToolCollection provides clipboard history, a Start menu, Screenshot and the Yanzi launcher. In the unpackaged WinUI 3 distribution, the C++ Runner owns the tray, global input and Windows integration. It supervises UIHost, which presents settings and feature windows and runs the Screenshot workflow.

## Build and run

Use Windows, the .NET 10 SDK with Windows Desktop support, Visual Studio 2022 x64 C++ build tools and a Windows SDK. The publish script builds and stages the Start Menu shell hook and watcher under `StartMenu/native`. From the repository root run

```powershell
dotnet build YequToolCollection.sln
dotnet test YequToolCollection.sln
.\native\Build-Native.ps1 -Configuration Release -Test
.\publish.ps1 -WinUI
.\publish\YequToolCollection\YequToolCollection.exe --no-install --profile ".tmp\YequToolCollection-dev"
```

The first launch opens Settings. Use `--background` for tray-only startup. The default profile is `%LOCALAPPDATA%\YequToolCollection`. General settings are saved to `host.json` when you choose Apply. Autostart applies to the Windows user. Its Run entry or interactive logon task starts the Host with the chosen profile.

## Install, update, and uninstall

Run `.\publish.ps1` to build the unpackaged x64 release under `publish\YequToolCollection`. Distribute the entire directory. The root launcher starts `UI\YequToolCollection.UIHost.exe`, and installer commands use `Maintenance\YequToolCollection.Maintenance.exe`. WinUI uses the bundled Windows App SDK and the x64 .NET 10 Runtime. The Screenshot bridge ships at `UI\Screenshot\native\Screenshot.Native.dll`.

Run `.\tests\Test-WinUIPublish.ps1` to verify the package layout, launch UIHost with disposable profiles, exercise its supervised startup against a private Control.v1 test server, and check the root uninstaller’s Maintenance handoff.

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

The current-user message pipe is named `YequToolCollection.{SID}.{SessionId}`. Send one UTF-8 JSON message, such as `{"Kind":"OpenSettings","Command":"about"}`. A byte of 1 acknowledges a valid activation. A byte of 0 rejects an invalid command. The packaged shell hook uses `YequToolCollection.StartMenu.{SessionId}`. The compatibility name `TileStart.Host` serves `OPEN` and the short `SHELL_OPEN` acknowledgment/confirmation handshake when it is available. The [Runner v1 protocol](src/YequToolCollection.Contracts/protocol/v1/README.md) documents the control connection and all four endpoints.

## Adding a feature

UIHost composes feature sessions and routes Runner activation by module ID. The current IDs are `clipboard`, `startmenu`, `screenshot` and `yanzi`. Register settings routes with the Settings window and pass an Apply callback for pages with editable preferences. Publish tray commands and keyboard bindings through Runner, and release subscriptions when a session stops.

Use `--activate yanzi open` or Alt+Space to open the launcher. Yanzi uses the Start Menu scanner and shell launcher for application results. The other commands are `panel`, `radial`, `extensions` and `settings`. Yanzi settings control the launcher shortcut, right-button hold timing, exclusions and menu assignments. Local C# and PowerShell extensions run in `UI\ScriptHost\YequToolCollection.Yanzi.ScriptHost.exe`.

WinUI windows use the shared `Presentation` and `WindowChrome`. Freeze the foreground target before showing a paste popup and validate it before sending input. UIHost routes Screenshot commands to the native capture service and exports PNGs using the user's clipboard and save-folder settings.

The Runner's message-only HWND handles hotkeys and clipboard notifications. Its hidden top-level HWND receives Explorer broadcasts. Clipboard notifications signal the feature to enqueue work on its STA worker. The Clipboard module owns its clipboard-owner HWND and data access. The Host profile keeps module data in the `clipboard`, `startmenu`, `screenshot` and `yanzi` subdirectories alongside Host settings and diagnostics.

## Licensing

The project carries Tier's GPLv3 license and includes the upstream GPLv3 text for luoluoluo22/yanzi. The About & Licenses page reads the notices and license texts shipped in the distribution's `Licenses/` directory. See [NOTICE](NOTICE), [LICENSE](LICENSE) and [LICENSES](LICENSES/).
