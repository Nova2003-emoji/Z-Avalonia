# ZCode Avalonia 工作区

面向低内存占用与高响应速度重构的 **ZCode 桌面客户端**（Avalonia 12 / .NET 10 NativeAOT + Rust 无头后端 `zcode-hostd`）。

## 目录结构

- `zcode-avalonia/` — **.NET 10 + Avalonia 12.2.2 + TKCode.Arc** 桌面客户端（含 `ZCode.App`、`ZCode.Controls`、`ZCode.ViewModels`、`ZCode.Services`、`ZCode.Rpc`、`ZCode.Domain`、`ZCode.Tests`、`ZCode.GuiTests`）。详见 [`zcode-avalonia/README.md`](zcode-avalonia/README.md)。
- `zcode-gui-rs/` — Rust 工作区，核心包含复用 `zcode-core` 的无头守护进程 `zcode-hostd`（Domain RPC v1 / NDJSON stdio / CAS 并发控制 / SQLite 本地用量统计 / Git / PTY）。
- `dist/win-x64/` — （本地产物，`.gitignore` 忽略）Windows x64 可运行发布包，含 `app/ZCode.App.exe`、`app/zcode-hostd.exe` 与三个启动脚本：
  - `launch-my-zcode.cmd` — 连接本机默认 ZCode 数据目录启动。
  - `launch-isolated-real.cmd` — 使用隔离目录连接真实 `zcode.cjs` 启动，不影响现有数据。
  - `launch-mock-demo.cmd` — 离线 Mock 模式演示启动。
- `zcode-agent-control.md` — 通过外部 Agent 控制 ZCode 服务端的方案记录（app-server / stdio JSON-RPC）。
- `.zcode/plans/` — 实施计划归档。

## 当前进度（M94b）

- **架构闭环**：Avalonia 12 + `zcode-hostd` 完整打通真实 `zcode.cjs` 流式输出（首字 0ms 直刷 + 33ms 合并）、思考过程与正文分离、CAS 并发切换模型/模式、会话切换与历史分页。
- **官方 ZCode UI 对齐**：
  - 1:1 左侧栏（项目→嵌套会话折叠树、置顶/时间线/未读切换、历史前进后退、面板平滑过渡动画）。
  - 独立主工作区视图：**扩展中心**（聚合 `插件 / MCP / 技能` 零位移标签切换 + 插件市场浏览）、**自动化**、**上下文洞察**（用量统计与 CSV/JSON 导出），切换时左栏常驻高亮。
  - 窗内嵌入式 **设置**（零弹窗，打开时自动隐藏左栏）：1:1 Master-Detail **模型设置** 卡片（黑底胶囊 `ToggleSwitch`、API Key 内嵌显示切换、每模型上下文/视觉徽章与行内测试/编辑/删除/开关）、重构后的 **MCP 服务器**、全局统一输入框/下拉框/细滚动条主题。
- **原生 ZCodeBox 指标**：底部状态栏与每轮回复脚注原生展示 `tok/s`、`TTFT`、上下文占比环、本地 SQLite 费用/用量聚合与 CSV/JSON 导出。

## 质量门禁

- Rust 单元测试：**455 / 455**（Clippy 0 警告）
- C# 单元测试（`ZCode.Tests`）：**252 / 252**（0 警告）
- Avalonia 无头真 GUI 测试（`ZCode.GuiTests`，`Avalonia.Headless.XUnit`）：**30 / 30**（0 警告）
- Linux x64 NativeAOT 发布：**0 警告**；Windows x64 自包含发布：**0 警告**

## 许可证与归属

本仓库除 `vendor/` 外按 Apache-2.0 发布，见 `LICENSE` 与 `NOTICE`。
`vendor/zcode-renderer/` 来自官方 ZCode 项目（`zai-org/ZCode`，Apache-2.0），保留其原有 `LICENSE` / `NOTICE.md`。
