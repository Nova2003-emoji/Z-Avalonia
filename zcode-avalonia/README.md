# ZCode Avalonia 客户端

基于 **.NET 10 + Avalonia 12.2.2 + TKCode.Arc 1.3.4** 的低内存商业级 ZCode 桌面客户端，通过 NDJSON stdio 协议（Domain RPC v1）与 Rust 无头后端 `zcode-hostd` 通信。

## 目录与分层

```text
zcode-avalonia/
├── ZCode.sln
├── Directory.Build.props          # net10.0 / nullable / AOT 分析器 / 编译绑定 / Workstation GC
└── src/
    ├── ZCode.Domain/              # RPC v1 DTO、错误码、领域模型、ZCodeJsonContext（零反射源生成）
    ├── ZCode.Rpc/                 # IHostTransport、StdioHostTransport、RpcClient、NDJSON 分帧
    ├── ZCode.Services/            # I*Service + RPC 实现 + MockHostTransport / ReplayHostTransport
    ├── ZCode.ViewModels/          # CommunityToolkit.Mvvm，无 Avalonia 依赖，全量可单测
    ├── ZCode.Controls/            # ThemeTokens / ControlThemes / Lucide Icons / ArcTranscriptRenderer
    ├── ZCode.App/                 # WinExe、主壳与独立工作区视图、Platform/ 抽象
    ├── ZCode.Tests/               # 252 个单元测试（VM、RPC、会话分页、流式合并、Provider/用量等）
    └── ZCode.GuiTests/            # 30 个 Avalonia.Headless.XUnit 真实视觉树 GUI 回归测试（~12s）
```

依赖方向：`App → ViewModels → Services → Rpc → Domain`；`Controls` 只依赖 `Domain` / `ViewModels`。

## 核心能力与 UI 架构（截至 M94b）

- **流式对话与生命周期**：首字 0ms 直刷 + 33ms 合并，`reasoning` 与 `assistantText` 严格分轨（`{entityId}:reasoning:{rowId}`），滑动窗口常驻 ≤300 行，向上按 `beforeRowId` 分页。
- **1:1 左侧栏与动画**：统一「项目 → 嵌套会话」折叠树、置顶/时间线/未读视图、前进后退历史、左栏/右抽屉/底部终端/内联搜索均带 `CubicEaseOut` 平滑过渡动画。
- **独立主工作区视图（左栏常驻）**：
  - **扩展中心**（`PluginsWorkspaceView`）：统一 `插件 / MCP / 技能` 零位移标签切换、`已安装 / 内置` 分组、行内黑底胶囊 `ToggleSwitch`、`浏览插件市场` 与市场源管理。
  - **自动化**（`AutomationWorkspaceView`）：定时任务卡片网格、折叠式新建/编辑与 Off-Peak 队列。
  - **上下文洞察**（`InsightsWorkspaceView`）：多维用量 KPI、模型/会话/项目/工具拆解、7 日趋势与 CSV/JSON 导出。
- **窗内嵌入式设置（打开时自动隐藏左栏）**：
  - **模型设置（自定义 Provider）**：1:1 Master-Detail 左右分栏卡片、供应商三色状态点、`API Key` 内嵌明暗文切换、结构化模型列表（上下文窗口芯片、`视觉` 胶囊、单模型连通性测试/行内编辑/删除/开关）与折叠式「拉取模型」多选面板。
  - **MCP 服务器**（`McpSectionView`）：与扩展中心共用组件，支持作用域过滤、实时搜索、折叠式 JSON 编辑与行内启停开关。
  - **全局视觉主题**：明/暗双主题语义 Token（Views 零硬编码色值）、统一 `TextBox`/`ComboBox`/`Border.searchBox`、黑底胶囊 `ToggleSwitch` 与 `6px` 细滚动条。
- **原生 ZCodeBox 指标**：状态栏与单轮回复脚注原生展示 `tok/s`、`TTFT`、上下文占比环与费用估算。

## 工程铁律

- **0 NativeAOT 警告**：所有 JSON 序列化走 `ZCodeJsonContext` 源生成，`AvaloniaUseCompiledBindingsByDefault=true`，100% 视图与模板声明 `x:DataType`。
- **UI 线程安全**：`ZCode.ViewModels` 中变更 `ObservableCollection` 或 UI 绑定属性前禁止 `.ConfigureAwait(false)`。
- **中文 IME 安全**：所有文本输入不放进 `Flyout`，输入框保留完整 Fluent2 输入法模板。
- **无孤儿进程**：Windows 通过 `WindowsJobObject`（kill-on-close）、Unix 通过 stdin EOF + `PR_SET_PDEATHSIG` 保证退出时清理 `zcode-hostd`。

## 构建与测试

```bash
# 单元测试（252 passed）
dotnet test src/ZCode.Tests/ZCode.Tests.csproj -c Release

# Avalonia 无头真 GUI 回归测试（30 passed，~12s）
dotnet test src/ZCode.GuiTests/ZCode.GuiTests.csproj -c Release

# Linux x64 NativeAOT 发布（0 警告）
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r linux-x64   -p:PublishAot=true -p:StripSymbols=true -o artifacts/linux-aot

# Windows x64 自包含发布（0 警告）
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r win-x64   --self-contained true -o artifacts/win-x64
```

## Windows 本地运行

项目根目录 `dist/win-x64/` 包含可直接运行的 Windows x64 发布包（`app/ZCode.App.exe` + `app/zcode-hostd.exe`）：

- 双击 `dist/win-x64/launch-my-zcode.cmd`：使用本机默认 `%USERPROFILE%\.zcode` 启动。
- 双击 `dist/win-x64/launch-isolated-real.cmd`：使用独立隔离目录启动真实 `zcode.cjs` 环境。
- 双击 `dist/win-x64/launch-mock-demo.cmd`：离线 Mock 演示模式启动。
