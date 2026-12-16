<div align="center">

# YequToolCollection

**An all-in-one Windows desktop productivity suite combining Clipboard History, Start Menu, Screenshot Annotation, and the Yanzi Launcher**

[简体中文](README.md) | **English**

[![Status](https://img.shields.io/badge/status-Early%20Beta-orange.svg)](https://github.com/yequ172672/YequToolCollection)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6.svg)](https://github.com/yequ172672/YequToolCollection)
[![Tech](https://img.shields.io/badge/stack-C%2B%2B20%20%7C%20.NET%2010%20%7C%20WinUI%203-512BD4.svg)](https://github.com/yequ172672/YequToolCollection)
[![License](https://img.shields.io/badge/license-GPL--3.0-blue.svg)](LICENSE)
[![Stars](https://img.shields.io/github/stars/yequ172672/YequToolCollection?style=flat)](https://github.com/yequ172672/YequToolCollection/stargazers)
[![Issues](https://img.shields.io/github/issues/yequ172672/YequToolCollection)](https://github.com/yequ172672/YequToolCollection/issues)
[![PRs Welcome](https://img.shields.io/badge/PRs-welcome-brightgreen.svg)](https://github.com/yequ172672/YequToolCollection/pulls)

</div>

> [!WARNING]
> **Early Beta Notice**
>
> This project is currently in an **early beta stage** following a major architectural refactor to `C++20 Runner + .NET 10 / WinUI 3 UIHost` and multi-module consolidation. Some features may still have bugs, rough edges, or edge-case instability.
>
> Bug reports and feature suggestions via [Issues](https://github.com/yequ172672/YequToolCollection/issues) are greatly appreciated. **Developers interested in Windows desktop engineering (C++ / Win32 / WinUI 3 / C#) are warmly invited to submit Pull Requests and join as co-maintainers!**

---

## ✨ Features

- **📋 Clipboard History (`clipboard`)**
  - Captures text, rich text (HTML / RTF), images, files, links, code snippets, and videos with local SQLite persistence.
  - Press `Win + V` and start typing immediately to search (with Pinyin matching and `tag:` / `note:` filters).
  - Left-click an entry to restore focus to the previous window and auto-paste; right-click for the context menu. Preview pane highlights web links with **`Ctrl + click` to paste URLs** and **middle-click to open in the default browser**.
  - Includes tag management, pinning, entry editing, notes, translation, and an icon-driven toolbar.

- **🪟 Tile Start Menu (`startmenu`)**
  - Native WinUI 3 Fluent Start Menu featuring custom tile groups, layouts, and automatic application catalog scanning.
  - Supports `Win` key interception, silent background preloading (icon caching and window pre-creation), and native Shell integration to minimize flicker and latency.

- **📸 Screenshot & Annotation (`screenshot`)**
  - High-performance screen capture and annotation editor powered by a native `DXGI / Direct2D` bridge.
  - Tools include Select/Move, Rectangle, Ellipse, Arrow, Line, Pen, Highlighter, Text, Step Numbering, Mosaic, Blur, and Crop, with persisted tool parameters (color, stroke width) and window size.
  - Supports screen recording (MP4 / GIF with quality presets), silent fullscreen capture, a color-picker loupe, OCR text recognition, translation, barcode/QR decoding, screen pinning, hotkey copy, and PNG export.

- **🚀 Yanzi Launcher (`yanzi`)**
  - Press `Alt + Space` for instant application and workflow search powered by the Start Menu catalog.
  - Includes Quick Panel (`panel`), Radial Menu (`radial`), right-mouse-button hold trigger, and local C# / PowerShell extension scripts running in `ScriptHost`.

- **⚙️ Unified Native Host (`Runner + UIHost`)**
  - **C++20 Native Runner (`YequToolCollection.exe`)**: Lives in the system tray, owns global hotkeys, clipboard notifications, and Named Pipes IPC with a minimal footprint while supervising `UIHost`.
  - **WinUI 3 Unified Host (`UIHost`)**: Provides centralized settings, feature windows, update checks, self-install/uninstall (`Maintenance`), and portable execution (`--no-install` / `--profile`).

---

## 🏗️ Architecture & Project Layout

| Path / Project | Responsibility |
| --- | --- |
| `native/YequToolCollection.Runner` | x64 native C++20 launcher owning tray icon, global input hooks, clipboard notifications, Named Pipes servers, and child supervision |
| `src/YequToolCollection.Contracts` | Framework-free module lifecycle contracts and Runner v1 IPC protocol definitions |
| `src/YequToolCollection.UIHost` | WinUI 3 host windowing, settings UI, localization, update checks, and feature session orchestration |
| `src/YequToolCollection.UI` | Shared WinUI Fluent styles, shortcut recorder, and window chrome |
| `src/YequToolCollection.Windows` | Managed Runner pipe transport and Windows autostart configuration |
| `src/YequToolCollection.Features.Clipboard` | Clipboard history engine, SQLite storage, and STA clipboard worker |
| `src/YequToolCollection.Features.StartMenu` | Start Menu catalog scanner, tile layout, and WinUI menu (including `native/` Shell hook) |
| `src/YequToolCollection.Features.Screenshot` | Screenshot commands, editor services, and native DXGI/D2D bridge (`Screenshot.Native.dll`) |
| `src/YequToolCollection.Features.Yanzi` | Yanzi launcher, quick panel, radial menu, and `ScriptHost` extension runtime |
| `src/YequToolCollection.Maintenance` | Installer, updater, and uninstaller (`Maintenance`) |
| `tests/` | Unit tests, integration tests, and WinUI publish layout verification (`Test-WinUIPublish.ps1`) |

---

## 🛠️ Build, Test & Install

### Prerequisites

- **OS**: Windows 10 / Windows 11 (x64)
- **Toolchain**:
  - [.NET 10 SDK](https://dotnet.microsoft.com/) with Windows Desktop support
  - Visual Studio 2022 (x64 C++ build tools and Windows SDK)

### Build & Run Locally

From the repository root:

```powershell
# Build managed solution
dotnet build YequToolCollection.sln

# Run test suite
dotnet test YequToolCollection.sln

# Build and test native C++ components
.\native\Build-Native.ps1 -Configuration Release -Test

# Publish unpackaged WinUI 3 distribution to publish\YequToolCollection
.\publish.ps1 -WinUI

# Launch with an isolated profile without installing
.\publish\YequToolCollection\YequToolCollection.exe --no-install --profile ".tmp\YequToolCollection-dev"
```

> [!TIP]
> The first launch opens Settings. Pass `--background` for tray-only startup. The default profile directory is `%LOCALAPPDATA%\YequToolCollection`.

### Verify, Install & Uninstall

- **Verify Package Layout**: Run `.\tests\Test-WinUIPublish.ps1` to validate the published directory layout, isolated profile startup, private `Control.v1` handshake, and Maintenance uninstall flow.
- **Install / Update**: Run `publish\YequToolCollection\YequToolCollection.exe` to install into `%LOCALAPPDATA%\Programs\YequToolCollection` and register with Windows Installed Apps and the Start Menu. Launch a newer build or pass `--update` to upgrade, or `--install-dir <path>` for a custom location.
- **Uninstall**: Uninstall via Windows Installed Apps, run `Uninstall.exe`, or invoke `YequToolCollection.exe --uninstall` (add `--quiet` for silent removal, and `--purge-profile` to delete user profile data).

### CLI Activation

One Host runs per Windows user session. Subsequent invocations forward commands to the primary instance over the `YequToolCollection.{SID}.{SessionId}` named pipe:

| Argument | Action |
| --- | --- |
| `--settings` | Open or focus General settings |
| `--about` | Open About & Licenses |
| `--activate <module-id> <command>` | Route a command to a running module (`clipboard`, `startmenu`, `screenshot`, `yanzi`) |
| `--shutdown` | Stop modules and close the Host |

For example, `--activate yanzi open` opens the Yanzi launcher (`open`, `panel`, `radial`, `extensions`, `settings`). See the [Runner v1 protocol documentation](src/YequToolCollection.Contracts/protocol/v1/README.md) for IPC details.

---

## 📝 Maintenance Log

| Date | Milestone / Summary | Status |
| --- | --- | --- |
| `2026-12-16` | Released `v1.1.0` Pre-release: added screen recording (MP4/GIF + quality presets), silent fullscreen capture, color-picker loupe, and inline Clipboard link highlighting with `Ctrl+click` transient paste; moved the Win-key hook to a dedicated thread with OS key-state reconciliation and fixed screenshot text-box `Ctrl+C` routing | ✅ Done |
| `2026-11-30` | Published repository to GitHub with bilingual README and early-beta maintainer callout | ✅ Done |
| `2026-11-30` | Merged `tech_selection_refactoring` into `main`: C++20 Runner + WinUI 3 UIHost, consolidated Clipboard, StartMenu, Screenshot, and Yanzi modules, and resolved UX/rendering issues | ✅ Done |
| `2026-11-29` | Finalized `C++ + C# + WinUI 3` architecture selection and `Contracts` / `Runner v1` IPC design | ✅ Done |
| `2026-11-28` | Scaffolded Screenshot module contracts, models, and Host wiring | ✅ Done |
| `2026-11-27` | Initial commit with self-install, general updates, DB migration, and Start Menu sync | ✅ Done |

---

## 🤝 Maintainers & Contributing

### Maintainers

| Avatar | Developer | Role |
| :---: | --- | --- |
| <img src="https://github.com/yequ172672.png" width="48" height="48" alt="yequ172672" /> | [@yequ172672](https://github.com/yequ172672) | Creator & Core Maintainer |

> **Co-maintainers wanted!** Whether you fix a bug, improve WinUI 3 animations, or optimize the C++ native bridge, Pull Requests and Issue discussions are always welcome.

### Contributors

<a href="https://github.com/yequ172672/YequToolCollection/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=yequ172672/YequToolCollection" alt="Contributors" />
</a>

### How to Contribute

1. Fork the repository and create a branch from `main` (e.g., `fix/clipboard-preview`).
2. Ensure `dotnet test YequToolCollection.sln` and native builds pass locally.
3. Submit a Pull Request with a clear description of your changes and verification steps.

---

## ⭐ Star History

[![Star History Chart](https://api.star-history.com/svg?repos=yequ172672/YequToolCollection&type=Date)](https://star-history.com/#yequ172672/YequToolCollection&Date)

---

## 📄 License & Acknowledgments

This project is licensed under the **GNU General Public License v3.0 (GPL-3.0)** — see [LICENSE](LICENSE) for details.

For upstream attributions and third-party license notices (including Tier, TileStart, Snow Shot, Yanzi, and bundled assets), see [NOTICE](NOTICE) and the [LICENSES](LICENSES/) directory.
