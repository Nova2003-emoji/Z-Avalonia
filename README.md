# ZCode Avalonia

基于 **.NET 10 NativeAOT + Avalonia 12** 构建的轻量级、低内存 **ZCode 桌面客户端**。

后端宿主已全面迁移至进程内纯 C# 实现（`ZCode.Host`），默认运行时、CI 与 Windows 安装包均不再依赖 Rust 工具链，只需 `.NET 10 SDK` 即可完成构建、测试与发布。

## 核心特性

- **纯 .NET 10 进程内宿主（`ZCode.Host`）**
  - 内置 SQLite 宿主库（`Microsoft.Data.Sqlite`，兼容官方 `~/.zcode` 数据目录）、本地凭据加密容器与 OAuth 兼容层、Agent 生命周期管理（多工作区懒启动与空闲回收）、CAS 并发重试（`baseRevision`）、Git / Worktree、文件系统与监听、跨平台 PTY 终端（Windows ConPTY / Unix PTY）以及 SSH 远端主机管理。
  - 直接与 ZCode Agent（打包内置 `agent/zcode-agent.exe` 或本机官方安装 `zcode.cjs`）通信，无额外守护进程中转。
- **实时流式对话与生命周期**
  - 首字 0ms 直刷 + 33ms 合并渲染，`reasoning`（思考过程）与 `assistantText`（正文回复）严格分离，支持滑动窗口（常驻 ≤300 行）与向上历史分页。
- **商业级原生 UI（明/暗双主题）**
  - **1:1 左侧栏**：项目 → 嵌套会话折叠树、置顶/时间线/未读切换、历史前进后退、面板平滑过渡动画。
  - **独立主工作区视图**（左栏常驻）：
    - **扩展中心**：`插件 / MCP / 技能` 零位移标签切换、`已安装 / 内置` 分组管理与插件市场浏览。
    - **自动化**：定时任务卡片网格与 Off-Peak 队列管理。
    - **上下文洞察**：多维用量 KPI、模型/会话/项目/工具拆解、7 日趋势与 CSV/JSON 导出。
  - **窗内嵌入式设置**（打开时自动隐藏左栏）：1:1 Master-Detail **模型设置** 卡片（黑底胶囊 `ToggleSwitch`、`API Key` 内嵌显示切换、每模型上下文/视觉徽章与行内测试/编辑/删除/开关）、重构后的 **MCP 服务器**，以及全局统一的输入框/下拉框/细滚动条主题。
- **原生状态栏与轮次指标**：实时展示 `tok/s`、`TTFT`、上下文占比环与费用估算。

## 目录结构

- `zcode-avalonia/` — **.NET 10 + Avalonia 12.2.2 + TKCode.Arc** 客户端与进程内宿主源码（含 `ZCode.App`、`ZCode.Host`、`ZCode.Controls`、`ZCode.ViewModels`、`ZCode.Services`、`ZCode.Rpc`、`ZCode.Domain`、`ZCode.Tests`、`ZCode.Host.Tests`、`ZCode.GuiTests`）。详见 [`zcode-avalonia/README.md`](zcode-avalonia/README.md)。
- `packaging/` & `scripts/package-windows.ps1` — Windows x64 Inno Setup 安装包（Full / Slim 变体）打包脚本与配置。
- `.github/workflows/` — 纯 `.NET 10` CI（`ci.yml`）与 Windows 安装包构建工作流（`release-windows.yml`）。
- `zcode-gui-rs/` — 历史 Rust 后端参考源码（默认已不再编译或打包）。
- `vendor/zcode-renderer/` — 上游官方 ZCode 渲染器源码参考（Apache-2.0，不参与 Avalonia 客户端构建）。

## 快速构建与测试

需要 **.NET 10 SDK**：

```bash
cd zcode-avalonia

# 运行全部测试（ZCode.Host.Tests 50 + ZCode.Tests 252 + ZCode.GuiTests 30 = 332 passed）
dotnet test ZCode.sln -c Release

# Linux x64 NativeAOT 发布（0 警告）
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r linux-x64 \
  -p:PublishAot=true -p:StripSymbols=true -o artifacts/linux-aot

# Windows x64 自包含发布（0 警告）
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r win-x64 \
  --self-contained true -o artifacts/win-x64
```

Windows 安装包（Full / Slim）构建详见 [`scripts/package-windows.ps1`](scripts/package-windows.ps1)。

## 质量门禁

- 宿主进程内后端测试（`ZCode.Host.Tests`）：**50 / 50**（0 警告）
- 客户端单元测试（`ZCode.Tests`）：**252 / 252**（0 警告）
- Avalonia 无头真 GUI 测试（`ZCode.GuiTests`）：**30 / 30**（0 警告）
- Linux x64 NativeAOT & Windows x64 发布：**0 警告**

## 许可证与归属

本仓库除 `vendor/` 外按 Apache-2.0 发布，详见 [`LICENSE`](LICENSE) 与 [`NOTICE`](NOTICE)。
`vendor/zcode-renderer/` 来自官方 ZCode 项目（`zai-org/ZCode`，Apache-2.0），保留其原有 `LICENSE` / `NOTICE.md`。
