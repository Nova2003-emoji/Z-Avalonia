# ZCode Avalonia 客户端

基于 **.NET 10 + Avalonia 12.2.2 + TKCode.Arc 1.3.4** 的低内存商业级 ZCode 桌面客户端。后端宿主已全量收敛为进程内纯 C# 实现（`ZCode.Host`），默认零 Rust 依赖运行。

## 目录与分层

```text
zcode-avalonia/
├── ZCode.sln
├── Directory.Build.props          # net10.0 / nullable / AOT 分析器 / 编译绑定 / Workstation GC
└── src/
    ├── ZCode.Domain/              # Domain RPC v1 DTO、错误码、领域模型、ZCodeJsonContext（零反射源生成）
    ├── ZCode.Rpc/                 # IHostTransport、RpcClient、NDJSON 分帧
    ├── ZCode.Services/            # I*Service + RPC 适配 + MockHostTransport / ReplayHostTransport
    ├── ZCode.Host/                # 进程内纯 C# 宿主（SQLite/凭据/OAuth/Agent托管/CAS/Git/PTY/SSH/用量/扩展）
    ├── ZCode.ViewModels/          # CommunityToolkit.Mvvm，无 Avalonia 依赖，全量可单测
    ├── ZCode.Controls/            # ThemeTokens / ControlThemes / Lucide Icons / ArcTranscriptRenderer
    ├── ZCode.App/                 # WinExe、组合根（默认 InProcessHostTransport）、主壳与独立工作区视图
    ├── ZCode.Host.Tests/          # 进程内宿主测试（SQLite、凭据互解、v4/CAS、Git/PTY/SSH 等）
    ├── ZCode.Tests/               # 客户端单元测试（VM、RPC、会话分页、流式合并、Provider/用量等）
    └── ZCode.GuiTests/            # Avalonia.Headless.XUnit 真实视觉树 GUI 回归测试
```

依赖方向：`App → ViewModels → Services → Rpc → Domain`；`App → Host → Rpc → Domain`；`Controls` 只依赖 `Domain` / `ViewModels`。

## 核心能力与 UI 架构

- **纯 .NET 10 进程内宿主（`ZCode.Host`）**：默认通过 `InProcessHostTransport` 在进程内直接路由 Domain RPC v1，省去 `zcode-hostd` 子进程与中间 stdio IPC；直接托管 `zcode-agent.exe` / `zcode.cjs`（支持多工作区、空闲回收、退出零孤儿进程）。
- **流式对话与生命周期**：首字 0ms 直刷 + 33ms 合并，`reasoning` 与 `assistantText` 严格分轨（`{entityId}:reasoning:{rowId}`），CAS（`baseRevision`）冲突自动重试，`row.removed` 截断与 `streamRecovery` 断流重连横幅，滑动窗口常驻 ≤300 行，支持拖拽附加文件/图片与一键导出 Markdown。
- **1:1 左侧栏与动画**：统一「项目 → 嵌套会话」折叠树、置顶/时间线/未读视图、前进后退历史、左栏/右抽屉/底部终端/内联搜索均带 `CubicEaseOut` 平滑过渡动画。
- **独立主工作区视图（左栏常驻）**：
  - **扩展中心**（`PluginsWorkspaceView`）：`插件 / MCP / 技能` 零位移标签切换、`已安装 / 内置` 分组、行内黑底胶囊 `ToggleSwitch`、`浏览插件市场` 与市场源管理。
  - **自动化**（`AutomationWorkspaceView`）：定时任务卡片网格、折叠式新建/编辑（含模型下拉选择）与 Off-Peak 队列。
  - **上下文洞察**（`InsightsWorkspaceView`）：多维用量 KPI、模型/会话/项目/工具拆解、7 日趋势与 CSV/JSON 导出。
- **窗内嵌入式设置（打开时自动隐藏左栏）**：
  - **外观与工作台**：界面主题 + 界面字号、5 浅 + 5 深共 10 套代码高亮主题、显示行号、长行自动换行、代码字号，以及浅/深色并排实时代码预览（联动 Markdown 代码块、文件预览与差异视图）。
  - **账号与模型 / 自定义 Provider**：14 个常见供应商一键预设、`zcode-builtin.json` + `models.dev` 智能能力匹配（支持上下文/最大输出/推理档位/PDF/音视频/工具调用/结构化输出等全套编辑）、输入框推理强度选择器，以及官方 OAuth 账号下的 Coding Plan 实时额度展示。
  - **MCP 服务器**（`McpSectionView`）：与扩展中心共用组件，支持 `stdio`/`http`/`sse` 结构化表单与 Raw JSON 双模式切换、作用域过滤、实时搜索与行内启停开关。
  - **快捷键与更新检查**：支持 9 项全局快捷键（含 `Ctrl+F` 会话搜索）可视化录制与动态徽章同步；诊断页提供手动检查 GitHub Releases 最新版本入口。
- **原生状态栏指标**：状态栏与单轮回复脚注原生展示 `tok/s`、`TTFT`、上下文占比环与费用估算。

## 工程铁律

- **0 NativeAOT 警告**：所有 JSON 序列化走 `ZCodeJsonContext` 源生成，`AvaloniaUseCompiledBindingsByDefault=true`，100% 视图与模板声明 `x:DataType`。
- **UI 线程安全**：`ZCode.ViewModels` 中变更 `ObservableCollection` 或 UI 绑定属性前禁止 `.ConfigureAwait(false)`。
- **中文 IME 安全**：所有文本输入不放进 `Flyout`，输入框保留完整 Fluent2 输入法模板。
- **无孤儿进程**：Windows 通过 `ProcessTreeGuard`（Windows Job Object kill-on-close）、Unix 通过进程树守卫保证退出时清理子进程。

## 构建与测试

```bash
# 运行全部单元测试、宿主测试与无头 GUI 测试（详见根目录 .github/workflows/ci.yml）
dotnet test ZCode.sln -c Release

# Linux x64 NativeAOT 发布（0 警告）
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r linux-x64 \
  -p:PublishAot=true -p:StripSymbols=true -o artifacts/linux-aot

# Windows x64 自包含发布（0 警告）
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r win-x64 \
  --self-contained true -o artifacts/win-x64
```
