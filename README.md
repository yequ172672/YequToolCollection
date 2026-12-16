<div align="center">

# YequToolCollection

**集剪贴板历史、磁贴开始菜单、截图标注与效率启动器于一体的 Windows 桌面效率工具集**

**简体中文** | [English](README.en.md)

[![Status](https://img.shields.io/badge/status-Early%20Beta-orange.svg)](https://github.com/yequ172672/YequToolCollection)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6.svg)](https://github.com/yequ172672/YequToolCollection)
[![Tech](https://img.shields.io/badge/stack-C%2B%2B20%20%7C%20.NET%2010%20%7C%20WinUI%203-512BD4.svg)](https://github.com/yequ172672/YequToolCollection)
[![License](https://img.shields.io/badge/license-GPL--3.0-blue.svg)](LICENSE)
[![Stars](https://img.shields.io/github/stars/yequ172672/YequToolCollection?style=flat)](https://github.com/yequ172672/YequToolCollection/stargazers)
[![Issues](https://img.shields.io/github/issues/yequ172672/YequToolCollection)](https://github.com/yequ172672/YequToolCollection/issues)
[![PRs Welcome](https://img.shields.io/badge/PRs-welcome-brightgreen.svg)](https://github.com/yequ172672/YequToolCollection/pulls)

</div>

> [!WARNING]
> **早期测试版说明（Early Beta Notice）**
>
> 本项目目前仍处于**早期测试阶段**，核心架构刚刚完成向 `C++20 Runner + .NET 10 / WinUI 3 UIHost` 的重构与多模块整合。部分功能在边界场景下可能存在 Bug、闪退或交互不完善的问题。
>
> 非常欢迎通过 [Issues](https://github.com/yequ172672/YequToolCollection/issues) 反馈问题或建议，**更欢迎对 Windows 桌面开发（C++ / Win32 / WinUI 3 / C#）感兴趣的开发者提交 PR、加入共同维护！**

---

## ✨ 核心功能

- **📋 剪贴板历史 (`clipboard`)**
  - 自动捕获文本、富文本（HTML / RTF）、图片、文件、链接、代码片段与视频等剪贴板内容，基于 SQLite 本地持久化存储。
  - 支持 `Win + V` 呼出后直接键入关键词搜索（支持拼音匹配以及 `tag:`、`note:` 过滤）。
  - 左键点击条目自动交还焦点给原窗口并粘贴，右键弹出操作菜单；右侧支持详情预览，识别网页链接时支持 **`Ctrl + 左键` 快捷粘贴网址**及**鼠标中键直接调用系统浏览器打开**。
  - 支持标签管理、置顶/收藏、条目编辑、备注、翻译与图标化快捷工具栏。

- **🪟 磁贴开始菜单 (`startmenu`)**
  - 原生 WinUI 3 Fluent 风格开始菜单，支持自定义磁贴分组、布局与桌面应用目录自动扫描。
  - 支持 `Win` 键接管与后台静默预加载（图标缓存与窗口预构建），配合 C++ 原生 Shell 集成减少呼出延迟与闪烁。

- **📸 截图与标注 (`screenshot`)**
  - 基于原生 `DXGI / Direct2D` 桥接的高性能屏幕捕获与编辑工作流。
  - 内置选择/移动、矩形、椭圆、箭头、直线、画笔、荧光笔、文字、步骤编号、马赛克、模糊、裁剪等丰富标注工具，支持记忆工具参数（颜色、粗细）与窗口大小。
  - 支持屏幕录制（MP4 / GIF 与多档画质预设）、静默全屏截图、取色放大镜、OCR 文字识别、翻译、条码/二维码识别、贴图到屏幕（Pin）、快捷键复制与 PNG 导出。

- **🚀 快搜与效率启动器 (`yanzi`)**
  - 支持 `Alt + Space` 呼出快速搜索，融合开始菜单应用检索与本地工作流。
  - 支持快捷面板（Panel）、径向菜单（Radial Menu）、鼠标右键长按触发，以及基于 `ScriptHost` 的本地 C# / PowerShell 扩展脚本。

- **⚙️ 统一原生宿主 (`Runner + UIHost`)**
  - **C++20 原生 Runner (`YequToolCollection.exe`)**：常驻系统托盘，统一接管全局热键、剪贴板事件通知与命名管道（Named Pipes）IPC，低内存开销并监管 `UIHost` 生命周期。
  - **WinUI 3 统一宿主 (`UIHost`)**：提供现代化的设置中心、功能窗口、应用内更新检查与自安装/卸载管理（`Maintenance`），同时支持便携模式（`--no-install` / `--profile`）。

---

## 🏗️ 架构与目录结构

| 目录 / 项目 | 职责说明 |
| --- | --- |
| `native/YequToolCollection.Runner` | x64 原生 C++20 启动器，负责托盘、全局热键/鼠标钩子、剪贴板监听、Named Pipes 服务端与子进程监管 |
| `src/YequToolCollection.Contracts` | 无框架依赖的模块生命周期契约与 Runner v1 IPC 协议定义 |
| `src/YequToolCollection.UIHost` | WinUI 3 主界面宿主，承载设置中心、本地化资源、更新检查与各模块会话编排 |
| `src/YequToolCollection.UI` | 共享 WinUI Fluent 样式资源、快捷键录制器与窗口 Chrome |
| `src/YequToolCollection.Windows` | 托管侧 Runner 管道客户端与 Windows 开机自启配置 |
| `src/YequToolCollection.Features.Clipboard` | 剪贴板历史记录、SQLite 存储与后台 STA 工作线程 |
| `src/YequToolCollection.Features.StartMenu` | 开始菜单应用目录扫描、磁贴布局与 WinUI 菜单界面（含 `native/` Shell Hook） |
| `src/YequToolCollection.Features.Screenshot` | 截图命令、编辑器服务与原生 DXGI/D2D 桥接（`Screenshot.Native.dll`） |
| `src/YequToolCollection.Features.Yanzi` | Yanzi 启动器、快捷面板、径向菜单与 `ScriptHost` 本地扩展运行环境 |
| `src/YequToolCollection.Maintenance` | 安装、更新与卸载程序（`Maintenance`） |
| `tests/` | 单元测试、集成测试与 WinUI 打包布局验证脚本（`Test-WinUIPublish.ps1`） |

---

## 🛠️ 构建、测试与安装

### 环境要求

- **操作系统**：Windows 10 / Windows 11 (x64)
- **SDK 与工具链**：
  - [.NET 10 SDK](https://dotnet.microsoft.com/)（含 Windows Desktop 支持）
  - Visual Studio 2022（x64 C++ 生成工具与 Windows SDK）

### 本地构建与开发运行

在仓库根目录执行以下命令：

```powershell
# 构建托管解决方案
dotnet build YequToolCollection.sln

# 运行单元测试
dotnet test YequToolCollection.sln

# 构建并测试原生 C++ 组件
.\native\Build-Native.ps1 -Configuration Release -Test

# 发布非打包（Unpackaged）WinUI 3 发行版到 publish\YequToolCollection
.\publish.ps1 -WinUI

# 使用隔离的配置目录进行本地开发试跑（不触发系统安装）
.\publish\YequToolCollection\YequToolCollection.exe --no-install --profile ".tmp\YequToolCollection-dev"
```

> [!TIP]
> 首次启动会默认打开设置窗口；如需仅驻留系统托盘静默启动，可附加 `--background` 参数。默认用户数据目录为 `%LOCALAPPDATA%\YequToolCollection`。

### 打包验证、安装与卸载

- **验证发布包布局**：运行 `.\tests\Test-WinUIPublish.ps1` 可校验目录结构、隔离配置启动、私有 `Control.v1` 管道握手及卸载交接流程。
- **安装 / 覆盖更新**：直接双击运行 `publish\YequToolCollection\YequToolCollection.exe` 即可自动安装至 `%LOCALAPPDATA%\Programs\YequToolCollection`，并注册 Windows 已安装应用与开始菜单快捷方式；使用新版程序启动或传入 `--update` 可完成更新，传入 `--install-dir <path>` 可指定安装目录。
- **应用内更新**：已安装版本默认每 4 小时检查一次 [GitHub Releases](https://github.com/yequ172672/YequToolCollection/releases)，也可在「常规」手动检查和安装。「闲置自动更新」默认关闭，开启后在至少 1 小时无输入且 Windows 未检测到全屏或演示活动时安装并重启。
- **发布资产**：在 `Directory.Build.props` 设置 `YequProductVersion`，以匹配的 `v<版本>` 标签发布。把 `publish.ps1` 生成的 `publish/YequToolCollection-win-x64.zip` 和 `publish/YequToolCollection-win-x64.zip.sha256` 上传到同一个 Release。
- **卸载**：可通过 Windows「已安装的应用」卸载，或运行安装目录下的 `Uninstall.exe` / `YequToolCollection.exe --uninstall`（附加 `--quiet` 可静默卸载，附加 `--purge-profile` 将一并清理用户配置数据）。

### 命令行激活参数

每个 Windows 用户会话仅运行一个主 Host 实例，重复启动会将指令通过命名管道（`YequToolCollection.{SID}.{SessionId}`）转发至主实例：

| 参数 | 说明 |
| --- | --- |
| `--settings` | 打开或聚焦通用设置页面 |
| `--about` | 打开「关于与开源协议」页面 |
| `--activate <module-id> <command>` | 向指定模块路由命令（支持 `clipboard`、`startmenu`、`screenshot`、`yanzi`） |
| `--shutdown` | 停止所有模块并退出 Host |

例如可通过 `--activate yanzi open` 呼出 Yanzi 启动器，其支持的子命令包括 `open`、`panel`、`radial`、`extensions` 与 `settings`。关于 IPC 协议细节请参阅 [Runner v1 协议文档](src/YequToolCollection.Contracts/protocol/v1/README.md)。

---

## 📝 维护记录 (Maintenance Log)

| 日期 | 里程碑 / 变更摘要 | 状态 |
| --- | --- | --- |
| `2026-12-16` | 发布 `v1.1.0` 预览版：新增录屏（MP4/GIF 与画质预设）、静默全屏截图、取色放大镜与剪贴板内联链接高亮/`Ctrl+左键`快捷粘贴；重构原生 Win 键独立钩子线程与按键状态对账，修复开始菜单泄露、单按 `V` 误弹剪贴板及截图文本框 `Ctrl+C` 冲突 | ✅ 已完成 |
| `2026-11-30` | 完成仓库公开化与中英双语 README、维护说明整理 | ✅ 已完成 |
| `2026-11-30` | 完成架构重构合并至 `main`：C++20 原生 Runner + WinUI 3 UIHost 落地，整合 Clipboard、StartMenu、Screenshot 与 Yanzi 模块，并修复高优先级交互与渲染问题 | ✅ 已完成 |
| `2026-11-29` | 确立 `C++ + C# + WinUI 3` 技术选型方案与模块化契约（`Contracts` / `Runner v1`） | ✅ 已完成 |
| `2026-11-28` | 初始化 Screenshot 模块架构与 Host 接入脚手架 | ✅ 已完成 |
| `2026-11-27` | 项目初始化：完成基础宿主安装、更新、数据库迁移与开始菜单同步原型 | ✅ 已完成 |

---

## 🤝 维护者与参与贡献

### 维护者 (Maintainers)

| 头像 | 开发者 | 角色 |
| :---: | --- | --- |
| <img src="https://github.com/yequ172672.png" width="48" height="48" alt="yequ172672" /> | [@yequ172672](https://github.com/yequ172672) | 项目发起人 & 核心维护者 |

> **诚邀共同维护者！** 如果你在使用过程中修复了某个 Bug、优化了 WinUI 3 动画或 C++ 原生桥接性能，非常欢迎提交 Pull Request 或在 Issue 中认领待办事项。

### 贡献者 (Contributors)

<a href="https://github.com/yequ172672/YequToolCollection/graphs/contributors">
  <img src="https://contrib.rocks/image?repo=yequ172672/YequToolCollection" alt="Contributors" />
</a>

### 参与方式

1. Fork 本仓库并从 `main` 创建你的特性或修复分支（例如 `fix/clipboard-preview`）。
2. 确保本地 `dotnet test YequToolCollection.sln` 与原生构建测试通过。
3. 提交结构清晰的 Commit，并发起 Pull Request 描述改动背景与验证方式。

---

## ⭐ Star 记录 (Star History)

[![Star History Chart](https://api.star-history.com/svg?repos=yequ172672/YequToolCollection&type=Date)](https://star-history.com/#yequ172672/YequToolCollection&Date)

---

## 📄 开源协议与致谢

本项目遵循 **GNU General Public License v3.0 (GPL-3.0)** 开源协议，完整协议文本见 [LICENSE](LICENSE)。

各集成模块与第三方依赖的版权声明及上游致谢（包括 Tier、TileStart、Snow Shot、Yanzi 等优秀开源项目与资源）请参阅 [NOTICE](NOTICE) 与 [LICENSES](LICENSES/) 目录。
