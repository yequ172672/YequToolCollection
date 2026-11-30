# YequToolCollection 技术选型与重构方案（C++ + C# + WinUI 3）

## 1. 背景与目标

当前 `YequToolCollection` 采用单进程 **.NET 10 + WPF + WinForms（托盘）** 架构（`YequToolCollection.Host` 统一承载 `Clipboard`、`StartMenu`、`Screenshot` 等模块）。

为获得更原生的 Windows 11 视觉体验（Fluent Design / Mica / Acrylic）、更低的后台常驻内存以及更稳健的系统级底层能力，拟参考 **Microsoft PowerToys** 的混合架构模式，将项目重构为：

- **C++（Win32 / C++/WinRT / COM）**：负责常驻后台调度、全局钩子、Shell 扩展及高性能屏幕采集/遮罩渲染。
- **C#（.NET 10 + WinUI 3 / Windows App SDK）**：负责主要 UI 界面与核心业务逻辑。

---

## 2. 架构对比

| 维度 | 当前架构 | 目标架构（类 PowerToys） |
| :--- | :--- | :--- |
| **进程模型** | 单一 Host 进程承载所有模块与 UI | 多进程隔离：轻量常驻 Runner + 按需/独立 UI 子进程 |
| **主 UI 框架** | WPF + WinForms（托盘） | **WinUI 3**（Settings、剪贴板、开始菜单等主面板） |
| **底层/系统集成** | P/Invoke + 部分 `native/` | **C++**（Win32 / C++/WinRT / Direct2D / COM） |
| **模块通信** | 进程内接口直调（`Contracts`） | **Named Pipes（命名管道）** / Win32 消息 / COM |
| **分发方式** | `publish.ps1` 框架依赖绿色安装 | Unpackaged（`WindowsPackageType=None`）或 MSIX |

---

## 3. 目标进程与分层设计

```text
+-------------------------------------------------------+
|  YequToolCollection.Runner (C++ / Win32)              |
|  - 系统托盘、全局热键、前台窗口监听、进程生命周期管理   |
|  - 剪贴板变化监听 (WM_CLIPBOARDUPDATE)                |
+-------------------------------------------------------+
          | (LoadLibrary / COM)         | (CreateProcess + Named Pipes)
          v                             v
+--------------------------+  +------------------------------------+
| 原生 C++ 模块            |  | WinUI 3 UI / 业务进程 (C# .NET 10) |
| - StartMenu Shell 扩展   |  | - 主设置中心 & 主题/多语言         |
| - Screenshot 采集与遮罩  |  | - Clipboard 历史面板与数据存储     |
|   (DXGI / WGC + D2D)     |  | - StartMenu 主界面                 |
+--------------------------+  +------------------------------------+
```

### 各模块职责划分

1. **Runner 常驻核心（C++，替代现 `Host` 后台部分与 `Windows` 钩子）**
   - 极低内存常驻，接管系统托盘、全局快捷键注册、低级键鼠钩子与前台窗口追踪。
   - 负责拉起、唤醒、保活或重启各 UI 子进程。

2. **`YequToolCollection.UI` & 主界面（C# + WinUI 3）**
   - 设置窗口、剪贴板历史悬浮面板、开始菜单主体界面迁移至 **WinUI 3**。
   - 统一使用 Windows App SDK 的 Fluent 控件、原生深浅色主题与材质。

3. **`YequToolCollection.Features.Clipboard`（C# + C++ 监听）**
   - C++ Runner 监听系统剪贴板事件并推送通知；C# 侧保留 SQLite 历史存储、文本/图片处理与同步逻辑，UI 由 WinUI 3 呈现。

4. **`YequToolCollection.Features.StartMenu`（C# WinUI 3 + C++ Shell）**
   - `native/` 下的 x64 Shell 集成保持 C++ COM/Win32 实现；开始菜单主面板迁移为独立 WinUI 3 窗口进程。

5. **`YequToolCollection.Features.Screenshot`（C++ 采集渲染 + C# 编辑/配置）**
   - 全屏选区遮罩、跨多显示器 Per-Monitor DPI 像素对齐、屏幕取色与抓帧使用 **C++（DXGI / `Windows.Graphics.Capture` + Direct2D/DirectComposition）**，确保毫秒级冷启动与透明通道精度。
   - 截图工具栏、标注设置或历史管理可由 WinUI 3 承担。

---

## 4. 关键技术约束与应对策略

1. **WinUI 3 与 WPF / WinForms 必须进程隔离**
   - 两者消息循环、线程模型与 DPI 管线不兼容，禁止在同一进程内混用。
   - 拆分为独立 Runner + 独立 WinUI 3 子进程，同时解决旧版框架与 WinUI 3 共存的过渡期问题（可逐个模块迁移）。

2. **Screenshot 透明遮罩不强求 WinUI 3**
   - WinUI 3 对无边框全屏透明分层窗口（Layered Window）及极致冷启动支持较弱，截图选区遮罩保留 C++ Win32 + Direct2D 实现。

3. **打包与分发选择（Unpackaged vs MSIX）**
   - 若沿用现有的 `publish.ps1` 每用户安装与 `Uninstall.exe`，WinUI 3 需配置 `<WindowsPackageType>None</WindowsPackageType>` 并随包携带 Windows App SDK 运行时。
   - 若后续需要深度接入 Windows 11 现代右键菜单或 Explorer 扩展，建议评估迁移至 MSIX 分发。

4. **跨进程通信（IPC）**
   - 拆分进程后，原 `Contracts` 中的进程内调用需抽象为 IPC 协议（推荐 **Named Pipes + JSON / 二进制协议**），用于热键唤起、配置同步与剪贴板事件分发。

---

## 5. 建议重构演进路线

1. **阶段一：IPC 契约抽象**
   - 在 `Contracts` 中将“热键触发 / 窗口激活 / 配置变更”抽象为可跨进程传输的消息契约。
2. **阶段二：建立 C++ Runner 骨架**
   - 将托盘、全局热键、剪贴板/前台窗口监听抽离到 C++ Runner，通过 Named Pipes 唤起现有 `Host`。
3. **阶段三：UI 进程迁至 WinUI 3**
   - 新建 WinUI 3 UI 宿主，依次迁移 `Settings`、`Clipboard` 面板、`StartMenu` 面板，旧 WPF 模块可平滑下线。
4. **阶段四：Screenshot 原生采集遮罩落地**
   - 使用 C++ + DXGI/Direct2D 实现低延迟全屏选区与取色，完成纯正 C++ + C# 混合架构闭环。
