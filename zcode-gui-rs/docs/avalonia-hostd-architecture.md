# ZCode Avalonia 12 + zcode-hostd 目标架构（Phase 2 设计草案）

- 状态：**设计草案（未改任何业务代码）**
- 日期：2026-12-23
- 范围：Rust Core 抽离、UI↔Host 通信、Domain RPC v1、Agent 内存治理、Avalonia 工程骨架
- 依据：本仓库 `zcode-gui-rs/src-tauri/src`（30 个模块 / 43,957 行）、`docs/` 中已逆向的协议资料、以及本机实测数据
- 并行关系：`avaloniaui测试` 会话负责 Phase 1（Avalonia 12 控件 / IME / 1000 会话 / AOT Spike）；本文只做架构结论与接口设计，Phase 1 的实测结果用于回填参数

---

## 0. TL;DR

| 问题 | 结论 |
|---|---|
| Rust 能否抽离 | **能，而且成本很低**：30 个模块中 23 个对 `tauri` 零代码依赖；只有 3 个模块（`terminal`/`filewatch`/`remote`）需要 `EventSink` 解耦，`daemon` 仅需替换 runtime；`main.rs`/`channelserver.rs`/`deeplink.rs` 属于壳层、不进入 `zcode-hostd` |
| Cargo 拆分方式 | 新增 workspace，`crates/zcode-core` + `crates/zcode-hostd`；**先用 `#[path]` 引用现有文件（零 diff）**，再 `git mv`。现有 `backend/` 测试壳已经把这条路验证过（308 passed / 0 failed） |
| UI↔Host 通信 | **stdio NDJSON JSON-RPC 2.0 + 单向事件通知**。Named Pipe 仅作为未来多客户端/断线重连的扩展；UniFFI / C ABI 不推荐（失去崩溃隔离、AOT 反向回调复杂、生命周期耦合） |
| RPC 规模 | 从 145 个 `window.zcode` 方法 / 144 个 IPC 通道 / 61 个 `*Service` 收敛为 **71 个方法（MVP 53）+ 11 类事件**，并直接复用官方 v4 conversation frame 作为会话流载荷 |
| Agent 进程模型 | 现状是 **每个 GUI 进程 1 个 agent，仅服务启动时的那一个 workspace**；实测 **单个 agent 进程可以同时服务多个 workspace**（第二个 workspace `createSession` 返回 accepted，RSS 仅 +25 MB） |
| 内存大头 | 单个空闲 agent 实测 **364 MB**（Linux/Node 26/4.2.1），调优后 **303 MB**；Avalonia 桌面参考实测空闲 **139 MB**（TKCode）。因此 16 个 agent 的 2.5 GB 可压到 1 个 agent 的 ~0.3 GB |
| 300–450 MB 目标 | **空闲态可达（120–180 MB）**；活跃态（agent 常驻 + UI）现实区间 **460–540 MB**。要严格守住 450 MB，必须靠「agent 空闲回收 + UI ≤120 MB + agent 调优」，详见 §6.6 与 §9 待拍板项 |

核心数字对比：

| 方案 | UI/Host | Agent 进程 | 合计 |
|---|---|---|---|
| 官方 Electron | 5.15 GB（UI+Host 多进程） | 16 × ~156 MB ≈ 2.5 GB | **~7.6 GB** |
| 本方案（冷空闲） | UI 130–170 + hostd 25–40 | 0（已回收） | **~0.16–0.21 GB** |
| 本方案（活跃） | 同上 | 1 × 300–330 | **~0.46–0.54 GB** |

---

## 1. 现状盘点

### 1.1 现有进程与数据流

```
Tauri 2 (Rust, 单进程)
├── main.rs            窗口/托盘/深链/命令注册（68 处 tauri 引用）
├── channelserver.rs   MessagePort 协议适配层：145 个 window.zcode → 144 个 channel
│     ├── Backend::Host  → agent.rs  → 官方 zcode agent（stdio NDJSON）
│     ├── Backend::Local → daemon.rs → 官方 daemon（WS + 13 字节二进制帧）
│     └── Backend::Remote→ remote.rs → SSH 转发 + scoped daemon
├── hostsvc/hostdb      本地项目/任务/设置/模型视图（读 tasks-index.sqlite）
├── git / worktree / terminal / files / filewatch / mcp / skills / subagents
└── oauth / credsec / automation / offpeak / instance
```

关键事实：

1. **每个 GUI 进程只持有一个 agent**：`Router.agent: Mutex<Option<Arc<AgentHandle>>>`，`main.rs:593` 的循环只按启动参数里的单个 `workspace` 派生。
2. agent 的 workspace 在 `AgentConfig` 中固化为 `cwd`；GUI 侧没有「切换 workspace 时重启 agent」的能力，多开窗口 = 多进程 = 多 agent（官方 16 个 `zcode.cjs` 的来源）。
3. agent 生命周期治理已经相当完整：`SPAWNED_AGENTS` 注册表、`SPAWN_GATE` 退出竞态门、stdin EOF 优雅退出 + 1.8 s 宽限、Unix 进程组 `kill(-pgid)`、Windows Job Object `KILL_ON_JOB_CLOSE`（`winjob.rs`）。
4. 传输层是 **NDJSON over stdio**，与官方 CLI 一致；`proto.rs` 的二进制帧只服务于旧 renderer/daemon 路径，新协议不需要。
5. `backend/` 已是「无 Tauri、无 build.rs、无 WebView2」的测试壳，用 `#[path = "../../src-tauri/src/x.rs"]` 直接编译同一份源码，并用 `harness_tests::covers_every_module_declared_by_main` 防止模块漂移。这是拆 crate 的现成脚手架。

### 1.2 30 个模块的 tauri 耦合盘点

> `src-tauri/src/` 下共 30 个 `.rs` 文件（含壳层 `main.rs`）；下表的「去向」即拆分后的归属。

`tauri` 代码引用总数 89 处，其中 `main.rs` 78 处；领域模块几乎为零。

| 模块 | LOC | tauri 依赖形态 | 复用结论 | 去向 |
|---|---:|---|---|---|
| `agent.rs` | 1817 | 0（仅字符串 `tauri-host-` 前缀） | **零耦合** | core |
| `automation.rs` | 1795 | 0 | **零耦合** | core |
| `commitmsg.rs` | 416 | 0 | **零耦合** | core |
| `crash.rs` | 215 | 0 | **零耦合**（崩溃写盘） | core（panic hook 由 hostd 装） |
| `credsec.rs` | 2789 | 0 | **零耦合** | core |
| `files.rs` | 733 | 0 | **零耦合** | core |
| `git.rs` | 3360 | 0 | **零耦合** | core |
| `hostdb.rs` | 1627 | 0 | **零耦合** | core |
| `hostsvc.rs` | 3213 | 0 | **零耦合** | core |
| `instance.rs` | 143 | 0 | **零耦合**（profile 锁） | core（hostd 单实例） |
| `mcp.rs` | 1182 | 0 | **零耦合** | core |
| `oauth.rs` | 4037 | 0 | **零耦合**（本地回环回调） | core |
| `offpeak.rs` | 416 | 0 | **零耦合** | core |
| `pathutil.rs` | 317 | 0 | **零耦合** | core |
| `projectdata.rs` | 518 | 0 | **零耦合** | core |
| `proto.rs` | 478 | 0 | 零耦合，但新协议不需要 | core（`daemon` feature 下） |
| `skills.rs` | 2910 | 0 | **零耦合** | core |
| `subagents.rs` | 1733 | 0 | **零耦合** | core |
| `taskgroups.rs` | 994 | 0 | **零耦合** | core |
| `wininstall.rs` | 494 | 0 | **零耦合** | core（Windows 发现逻辑） |
| `winjob.rs` | 70 | 0 | **零耦合** | core（hostd 直接复用） |
| `worktree.rs` | 2085 | 0 | **零耦合** | core |
| `dialogs.rs` | 1971 | 0（PowerShell/zenity 子进程） | 领域无关，UI 专用 | **不进 hostd**；Avalonia 原生对话框替代 |
| `daemon.rs` | 489 | `tauri::async_runtime::{spawn, JoinHandle}` 4 处 | **机械替换**（换 `tokio`） | core（`daemon` feature，非 MVP） |
| `terminal.rs` | 430 | `AppHandle` + `Emitter` + `channelserver::frame_pair` | **需 EventSink 解耦** | core + hostd |
| `filewatch.rs` | 276 | `AppHandle` + `Emitter` + `channelserver::frame_pair` | **需 EventSink 解耦**（并建议换 `notify`） | core + hostd |
| `remote.rs` | 2002 | `AppHandle` + `Emitter` + 反向依赖 `channelserver::Router` | **需 EventSink + Router 抽象**，工作量大 | P3，MVP 不做 |
| `deeplink.rs` | 1311 | `AppHandle` + `Emitter` + `Manager` + 全局 `OnceLock` | 属 UI 壳层 | **Avalonia 重写**（队列逻辑可照搬） |
| `channelserver.rs` | 4910 | `AppHandle` + `Emitter` ×7 + `async_runtime` ×6 | 旧 renderer 适配层 | **不迁移**，由 hostd RPC 层取代 |
| `main.rs` | 1226 | 78 处（窗口/托盘/命令/深链） | Tauri 壳 | 保留 `src-tauri` 兼容版；新增 hostd 入口 |

统计口径（可复现）：

```bash
cd zcode-gui-rs/src-tauri/src
grep -c tauri *.rs                  # 89
grep -n 'AppHandle\|Emitter' *.rs   # 仅 channelserver/deeplink/filewatch/remote/terminal
```

**结论**：领域逻辑（约 2.6 万行）无需重写，抽离工作量集中在 3 个文件级适配点：

```rust
// crates/zcode-core/src/event.rs（新增，约 60 行）
pub trait EventSink: Send + Sync {
    /// topic 为 Domain RPC v1 事件名，payload 为已序列化的 JSON。
    fn emit(&self, topic: &str, payload: serde_json::Value);
    /// 连接是否仍然有效（UI 关闭后停止推送）。
    fn is_open(&self) -> bool { true }
}

/// 测试与 Tauri 兼容层使用。
pub struct NullSink;
impl EventSink for NullSink {
    fn emit(&self, _: &str, _: serde_json::Value) {}
}
```

- `terminal.rs`：`Manager::new(Arc<dyn EventSink>)`，把 `frame_pair + app.emit("zshim-frame")` 换成 `sink.emit("evt.pty.data", ...)`（6 处）。
- `filewatch.rs`：同上（5 处）。
- `remote.rs`：除 `AppHandle` 外还持有 `Arc<Router>` 做 scoped port；MVP 不迁移，P3 时把 `Router` 缩成 `RemotePorts` trait。
- `daemon.rs`：`tauri::async_runtime::spawn` → `tokio::spawn`，`JoinHandle` 类型替换即可（4 处）。

---

## 2. Cargo workspace 拆分

### 2.1 目标布局

```
zcode-gui-rs/
├── Cargo.toml                  # [workspace] members = crates/*, src-tauri, backend
├── crates/
│   ├── zcode-core/             # lib：领域逻辑 + 存储 + agent 客户端（无 tauri）
│   │   └── src/{agent,hostsvc,hostdb,git,worktree,oauth,credsec,
│   │              terminal,files,filewatch,mcp,skills,subagents,
│   │              automation,offpeak,taskgroups,projectdata,instance,
│   │              wininstall,winjob,pathutil,crash,event,...}.rs
│   ├── zcode-rpc/              # lib：Domain RPC v1 帧类型 + 方法/事件常量 + 校验
│   └── zcode-hostd/            # bin：JSON-RPC server + AgentSupervisor + 本地服务路由
│       └── src/{main,rpc_server,supervisor,router,events,metrics}.rs
├── src-tauri/                  # 兼容壳：改依赖 zcode-core，保留 Tauri 版一个 release
└── backend/                    # 测试门禁：改依赖 zcode-core（或保留 path 引用）
```

依赖方向（严格单向）：

```
zcode-hostd ──▶ zcode-rpc ──▶ (serde)
     │
     └────────▶ zcode-core ──▶ agent(stdio NDJSON) / sqlite / git / pty
src-tauri ─────▶ zcode-core（可选：兼容期仍编译旧模块）
```

### 2.2 最小改动路径（4 个提交，每步可回滚）

| 阶段 | 动作 | 代码 diff | 测试门禁 |
|---|---|---|---|
| **P0 影子 crate** | 新建 workspace；`crates/zcode-core/src/lib.rs` 用 `#[path = "../../../src-tauri/src/x.rs"]` 引入 22 个领域模块（`dialogs` 归 UI 层）；`crates/zcode-hostd` 用同样方式引入 `agent.rs` 等，先做一个 `--version`/`hello` 二进制 | 只新增文件，**src-tauri 零改动** | `cargo test -p zcode-core` 与 `backend` 同时跑；308 个测试保持通过 |
| **P1 EventSink** | 新增 `event.rs`；`terminal.rs`/`filewatch.rs` 构造参数改为 `Arc<dyn EventSink>`；`src-tauri` 提供 `TauriEventSink(AppHandle)` 适配器 | ~120 行，机械替换 | 同上 + `cargo check -p zcode-gui` |
| **P2 物理迁移** | `git mv src-tauri/src/{23 modules} crates/zcode-core/src/`；`src-tauri` 改 `pub use zcode_core::x;` 或依赖 crate；`backend` 改为依赖 `zcode-core`，删除 `#[path]` | 纯路径/`use` 变更 | **同一测试集**（`cargo test --workspace`）；提交前对比测试数量 ≥308 |
| **P3 壳退役** | `channelserver.rs` 不再演进；`src-tauri` 固定用 core，只发兼容版；新功能只进 `zcode-hostd` | 可选 | 兼容版冒烟通过后冻结 |

> 关键点：**P0/P1 阶段不移动任何文件**，`#[path]` 与 `backend/` 的既有做法一致，因此「301（现为 308）个单测零破坏」是结构性保证，而不是靠人工回归。
>
> P2 之后，`backend/` 保留为「无 Tauri 的快速测试门禁」，CI 跑 `cargo test --workspace`，`harness_tests` 继续校验模块清单不漂移。

### 2.3 依赖与 feature 划分

`zcode-core/Cargo.toml`：

```toml
[dependencies]
serde = { version = "1", features = ["derive"] }
serde_json = "1"
tokio = { version = "1", features = ["full"] }
rusqlite = { version = "0.32", features = ["bundled"] }
portable-pty = "0.9"
reqwest = { version = "0.13", default-features = false, features = ["json", "native-tls"] }
# daemon 兼容路径（非 MVP）
tokio-tungstenite = { version = "0.26", optional = true }
[features]
default = []
daemon = ["dep:tokio-tungstenite"]

[target.'cfg(windows)'.dependencies]
winreg = "0.56"
windows-sys = { version = "0.61", features = [ ... ] }
[target.'cfg(unix)'.dependencies]
libc = "0.2"
```

**不引入**：`tauri`、`tauri-build`、任何 WebView/窗口依赖。`zcode-hostd` 只额外依赖 `tokio` + `tracing`（或继续 `eprintln`，与现状一致）。

### 2.4 拆分风险

| 风险 | 说明 | 缓解 |
|---|---|---|
| 模块循环 | `hostdb → hostsvc` 仅测试代码；`filewatch/terminal/remote → channelserver` 是 `frame_pair` 借用的伪循环 | P1 先把 `frame_pair` 下沉到 `zcode-rpc`，循环自然消失；测试内引用改为 `zcode_core::` |
| 编译时间 | `rusqlite bundled` + 两套 crate 会拉长构建 | workspace 共享 `target/`；CI 用 `cargo test -p zcode-core` 代替全量 |
| 双份 glibc/musl | Linux 发布需要固定 target | 与现状一致，不新增 |
| `src-tauri` 兼容期双实现 | 新旧 RPC 同时存在，容易只改一边 | 新功能只进 hostd；Tauri 版只接受安全修复；冻结日期写进里程碑 |
| 测试计数漂移 | 迁移中 `#[cfg(test)]` 可能遗漏 | 以 `cargo test --workspace` 的 passed 数为硬门禁（当前基线 308 passed / 2 ignored） |

---

## 3. UI ↔ Host 通信边界

### 3.1 三方案对比

| 维度 | stdio NDJSON JSON-RPC（推荐） | Named Pipe / Unix Socket | UniFFI / C ABI DLL |
|---|---|---|---|
| Win11 + Linux 实现 | 完全相同：重定向 stdin/stdout，无平台分支 | Win 用 Named Pipe（ACL/SDDL）、Linux 用 UDS；两套代码与权限模型 | 需为两平台各出动态库；加载路径、符号导出、RID 打包 |
| 崩溃隔离 | **进程级**；hostd/agent 崩溃不影响 UI | 进程级（但常驻服务需自己管生命周期） | **无**：Rust panic/abort 直接带走 UI；内存安全边界消失 |
| 流式 token 吞吐/延迟 | 管道 ~GB/s，JSON 编码开销可忽略；实测 agent 已用同链路流式输出 | 与管道同量级；多一次内核对象 | 调用开销最低，但事件回调需跨 FFI，批次/线程模型复杂 |
| PTY 大块输出 | 16 KiB/帧 + 背压，足够（终端峰值 ~几 MB/s） | 同左 | 需处理回调重入与 UI 线程封送 |
| 防孤儿进程（Win Job Object） | UI 创建 kill-on-close Job 并 assign hostd；hostd 再为 agent 建 Job（现有 `winjob.rs`），**天然链式回收** | 同样可做，但服务可能被设计成「UI 关了还活着」，反而要额外策略 | 同进程，无孤儿概念，但 UI 崩溃 = agent 一起死 |
| Unix 防孤儿 | hostd 监听 stdin EOF → 退；再加 `PR_SET_PDEATHSIG` 兜底 | 需要 pidfile/心跳 | 无 |
| NativeAOT | 只用 `Process` + `Stream` + `System.Text.Json` source-gen，**零反射** | 需要 P/Invoke（`CreateNamedPipe`/`connect`），AOT 可做但代码量翻倍 | UniFFI 生成的 C# 绑定需 `UnmanagedCallersOnly`、GCHandle、回调生命周期，AOT 可行但最脆弱 |
| 多窗口/多客户端 | 1 UI 进程 = 1 hostd；多窗口共享同一连接 | **优势**：hostd 可被多个客户端连接、UI 重启可重连 | 进程内单例 |
| 断线重连/可观测 | UI 崩溃 → hostd 退出；重启即全新会话（配合 seq 快照恢复） | 可断线重连，但需 session token/认证 | 无连接概念 |
| 调试 | `stdin/stdout` 可直接 tee 成 NDJSON 日志；`stderr` 放日志（TKCode 同款约定） | 需管道工具 | 需 native 调试器 |
| 安全面 | 无监听端口、无文件系统命名对象、无防火墙弹窗 | 命名管道需 ACL；UDS 需 0600；仍可能被同用户进程连接 | 同进程，攻击面取决于 DLL 加载 |
| 实现工作量 | **最低**（现有 `agent.rs` 的 reader/writer 模式可直接复用） | 中（两套 transport + 认证 + 重连） | 高（IDL、生成、回调、打包、版本矩阵） |

### 3.2 推荐：stdio NDJSON JSON-RPC 2.0

理由（按权重）：

1. **与 agent 传输同构**：`agent.rs` 已经验证了「spawn → 逐行 JSON → pending map → 通知广播 → EOF 优雅退出」的全套语义，hostd 对 UI 复用同一套模式，测试与故障处理只需维护一份心智模型。
2. **AOT 最省心**：Avalonia 端只做 `ProcessStartInfo`（`RedirectStandardInput/Output/Error`）+ `JsonSerializerContext`，无 COM/P/Invoke/反射。
3. **孤儿回收最直接**：UI 死 → 管道关闭 → hostd 读到 EOF → 关闭 agent stdin（优雅）→ Job/进程组兜底。Windows 上再叠一层 kill-on-close Job，双保险。
4. **没有「服务化」需求**：Avalonia 是单进程多窗口；托盘、深链都在 UI 进程内。hostd 不需要在 UI 退出后继续活。
5. **独立佐证**：TKCode（Avalonia 12 + NativeAOT）采用的就是 `Desktop → JSON-RPC 2.0 / stdio → AgentHost`，并明确「Host 的 stdout 只走 RPC，日志走 stderr」。

保留扩展点：

```csharp
public interface IHostTransport : IAsyncDisposable {
    ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(CancellationToken ct);
}
```

- 默认 `StdioTransport`；
- 将来若需要「UI 重启不丢 hostd」「多客户端共享」，再加 `NamedPipeTransport`（hostd `--listen <pipe>`），协议层零改动；
- 不建议为了「少一次序列化」上 UniFFI：省下的 CPU 在 token 流场景可忽略，却要用崩溃隔离和 AOT 复杂度交换。

### 3.3 进程树与退出协议

Windows：

```
Avalonia UI (ZCode.App.exe)
  └─ Job Object #1 (KILL_ON_JOB_CLOSE)   ← UI 创建，CreateProcess(SUSPENDED) 后 assign 再 Resume
       └─ zcode-hostd.exe
            └─ Job Object #2 (KILL_ON_JOB_CLOSE)  ← hostd 创建（现有 winjob.rs）
                 └─ zcode-agent.exe / node zcode.cjs
                      └─ MCP servers / tool subprocesses
```

- 最稳做法是用 `CREATE_SUSPENDED`：先 assign Job 再 `ResumeThread`。.NET `Process.Start` 不支持 suspended，可改用 P/Invoke `CreateProcess`；若暂不引入 P/Invoke，则依赖 **hostd 的冷启动设计**：hostd 启动后不立即派生 agent，必须等到 UI 的 `rpc.hello`/首个 agent 请求才 spawn，因此「assign 前派生 agent」的竞态窗口实际为零。
- 句柄继承：只允许 stdin/stdout/stderr 三个管道句柄可继承；高级加固可用 `PROC_THREAD_ATTRIBUTE_HANDLE_LIST` 限定继承列表。
- 退出顺序：`rpc.shutdown` → hostd 关闭 agent stdin → 等 1.8 s（现有宽限）→ `TerminateJobObject(#2)` → hostd exit 0（≤3 s）→ UI 关闭 Job #1。UI 超过 3 s 未退出则 `TerminateJobObject(#1)`。

Unix：

- hostd 主循环 `read_line(stdin)` 返回 EOF → 触发与 `RunEvent::Exit` 相同的 shutdown（复用 `agent::shutdown_all_agents`）。
- hostd 启动时对自身 `prctl(PR_SET_PDEATHSIG, SIGTERM)`；agent 仍用 `process_group(0)` + `kill(-pgid)`（现状）。
- 额外兜底：hostd 每 5 s 检查 `getppid() == 1` 则退出。

### 3.4 分帧、背压与吞吐

| 项 | 取值 | 说明 |
|---|---|---|
| 编码 | UTF-8 NDJSON，`\n` 分隔 | 与 agent 一致；禁止在 JSON 内出现裸换行 |
| 最大帧 | 1 MiB（与官方 `maxFrameBytes` 一致） | 超限断开并报 `frame.too_large` |
| 二进制 | `{"b64":"..."}` 字段，单块 ≤512 KiB | 附件上传分块；PTY 输出按 UTF-8 文本，非法序列才用 b64 |
| PTY 分块 | 16 KiB/帧，最多 64 帧未确认 | 超出则合并/丢弃中间态（保留尾部），并发 `evt.pty.exit` |
| token 合并 | 16–33 ms 或 4 KiB 触发一次 flush | 避免逐 token 唤醒 UI；`part.delta` 允许合并 |
| 背压 | `flow` 信用窗口：UI 每消费 64 帧回 `rpc.flow {credit:64}` | agent 侧已有 `v4/connection/flow` 语义，可映射 |
| 顺序 | 单连接内严格 FIFO；事件带 `seq` | 断线后按 `epoch + seq` 判断快照/增量 |

### 3.5 NativeAOT 兼容清单（UI 侧）

- `JsonSerializerContext` 源生成，所有 DTO 用 `record` + `[JsonPropertyName]`；
- 不使用 `System.Text.Json` 的 `object`/`JsonElement` 动态树作为主路径（仅事件透传帧保留 `JsonElement`，因为 v4 frame 结构会演进）；
- 不使用 `Assembly.Load`、反射 DI、`Activator.CreateInstance`；DI 用源生成或手写工厂；
- XAML 编译绑定（`x:DataType` + `CompiledBinding`），禁用 `ReflectionBinding`；
- `PublishAot=true`、`InvariantGlobalization` 按需（中文排序需要 ICU，**不要**为了体积开 invariant）；
- 日志写 stderr/文件，**stdout 只给 RPC**（否则污染协议流）。

---

## 4. Domain RPC v1（精简契约）

### 4.1 设计原则

1. **面向 Avalonia MVVM，不兼容官方 React renderer**：不再模拟 61 个 `*Service` 的成员语义，也不再走 MessagePort 的 `[type,id,...]` 二进制帧。
2. **一个方法做一件事**：取消 `dispatch` 里的位置参数/对象参数双形态（`rpc_arg`/`rpc_str`），全部改为具名对象。
3. **会话流直接复用官方 v4 frame**：`snapshot` / `deltas` / `fragment` 的语义已经过官方验证，hostd 只做转发与序号管理，避免自研增量模型。
4. **事件可恢复**：所有事件带 `epoch + seq`；订阅可带 `since`，epoch 不一致回快照。
5. **错误可判定**：JSON-RPC `code` + 领域 `data.code` + `retryable` + `retryAfterMs`。
6. **MVP 之外的方法不提前设计**：插件 UI、workflow、voice、CUA、remote SSH 一律不进 v1。

### 4.2 握手与帧格式

握手：

```json
→ {"jsonrpc":"2.0","id":1,"method":"rpc.hello","params":{
     "protocol":"zcode.domain/1",
     "client":{"name":"ZCode.Avalonia","version":"0.1.0"},
     "capabilities":["session.frames.v3","pty.binary.v1","git.worktree"]}}
← {"jsonrpc":"2.0","id":1,"result":{
     "protocol":"zcode.domain/1","hostd":"0.1.0","pid":1234,
     "agent":{"state":"cold","pid":null},
     "limits":{"maxFrameBytes":1048576,"ptyChunkBytes":16384,"eventBuffer":4096},
     "capabilities":["session.frames.v3","pty.binary.v1","git.worktree","memory.metrics"]}}
```

请求 / 响应 / 错误：

```json
→ {"jsonrpc":"2.0","id":"6f1c","method":"session.send",
   "params":{"sessionId":"sess_x","text":"你好","clientId":"ui-1","attachments":[]}}
← {"jsonrpc":"2.0","id":"6f1c","result":{"turnId":"turn_7","accepted":true}}

← {"jsonrpc":"2.0","id":"6f1c","error":{"code":-32010,"message":"agent not ready",
   "data":{"code":"agent.starting","retryable":true,"retryAfterMs":800}}}
```

事件：

```json
{"jsonrpc":"2.0","method":"evt.session.frame","params":{
  "v":1,"epoch":"h-1234-1","seq":42,
  "topic":"conversation/sess_x","subscriptionId":"sub_9",
  "fromSeq":41,"toSeq":42,
  "payload":{"kind":"deltas","wireVersion":3,"deltas":[
     {"kind":"part.delta","sessionId":"sess_x","partId":"p1","delta":"你"}]}}}
```

约定：

- `id` 用字符串（UI 生成的 UUID/序号），hostd 原样回显；
- 事件方法名统一 `evt.*`，请求方法名统一 `域.动作`；
- 服务端**不主动发 JSON-RPC request**（交互用「事件 + resolve 命令」，见 §4.6），保持单向请求模型，简化 MVVM；
- `params` 必须为对象；缺字段回 `-32602`，不做隐式默认。

### 4.3 方法分组（MVP 53 / v1 共 71）

| 分组 | 方法 | MVP | 数据来源 |
|---|---|:--:|---|
| `rpc` | `hello`, `ping`, `shutdown`, `metrics` | 3 | hostd |
| `app` | `info`, `capabilities` | 1 | hostd |
| `project` | `list`, `tree`, `create`, `update`, `delete`, `reorder`, `measure` | 5 | `hostsvc` + `hostdb`（tasks-index） |
| `task` | `list`, `get`, `groups`, `group.save`, `move`, `archive`, `delete`, `meta` | 6 | `hostsvc`/`taskgroups`/`hostdb` |
| `session` | `create`, `resume`, `read`, `messages`, `rename`, `fork`, `archive`, `pin`, `delete`, `send`, `stop`, `compact`, `set`, `subscribe`, `resync` | 12 | `agent.rs` v4 + `hostdb` |
| `interaction` | `resolve`, `cancel` | 2 | `agent.rs`（permission/userInput/plan） |
| `model` | `list`, `view`, `select` | 3 | `hostsvc` + agent 模型清单 |
| `provider` | `test`, `refresh` | 1 | `hostsvc` + `reqwest` |
| `auth` | `status`, `start`, `poll`, `cancel`, `logout` | 4 | `oauth.rs` + `credsec.rs` |
| `git` | `status`, `diff`, `changes`, `stage`, `unstage`, `commit`, `log`, `commitMessage` | 6 | `git.rs`/`commitmsg.rs` |
| `worktree` | `list`, `create`, `remove`, `prune` | 4 | `worktree.rs` |
| `pty` | `create`, `write`, `resize`, `dispose` | 3 | `terminal.rs` |
| `fs` | `read`, `write`, `list`, `watch`, `unwatch` | 3 | `files.rs`/`filewatch.rs` |
| `attachment` | `put`, `read` | 0（P1） | `files.rs` + v4 attachment |

合计：MVP 53，v1 含 P1 共 71。

刻意**不设计**的方法（相对旧接口）：

- 所有 `window.*` 壳能力（窗口控制、托盘、缩放、截图、浏览器 BrowserView、CUA）→ 归 Avalonia 平台层；
- `extensions*`/`plugin*`/`genUi*`/`voiceInput*`/`marketing*`/`highspeed*`/`bots*`/`cloudContent*` → v2 再议；
- `zcode-agent` 的 31 个 `*V4` 方法不逐个暴露，合并为 `session.*` + `session.subscribe/resync`；
- 位置参数、`subscriberScope`、`onDynamic*` 监听器 ID 等 renderer 细节全部消失。

### 4.4 关键方法语义

```text
project.list          → {projects:[{id,name,roots[],primaryRoot,updatedAt,archived}], revision}
task.list             → {items:[{taskId,projectId,title,phase,lastOutcome,updatedAt,pinned,archived}],
                         nextCursor?, revision}          # 分页，禁止一次拉全量
task.groups           → {groups:[{id,name,taskIds[],order}], revision}
session.create        → 入参 {projectId|workspacePath, draftSessionId?, title?}
                        出参 {sessionId, workspacePath, model, mode}   # hostd 内部强制 workspaceId
session.send          → 入参 {sessionId, text, clientId, attachments[], delivery?}
                        出参 {turnId, accepted}          # 文本增量走 evt.session.frame
session.stop          → {sessionId, reason?} → {stopped:true}
session.set           → {sessionId, model?, mode?, thoughtLevel?}
session.subscribe     → {topic, since?:{epoch,seq}, visibility?}
                        → {subscriptionId, mode:"snapshot"|"resume", logEpoch, seq}
session.resync        → {topic, fromSeq, toSeq} → {frame}   # 缺口补齐
interaction.resolve   → {requestId, kind:"permission"|"userInput"|"plan",
                         optionId?, answers?, modifiedInput?}
model.select          → {providerId, modelId, scope:"session"|"global", sessionId?}
auth.start            → {provider} → {flowId, verificationUrl, expiresAt}
auth.poll             → {flowId} → {state:"pending"|"done"|"failed", account?}
git.diff              → {workspacePath, path?, staged?, contextLines?} → {patch, truncated}
git.commit            → {workspacePath, message, paths?} → {commit, summary}
worktree.create       → {sourcePath, startRef?, taskId?} → {creationId}
pty.create            → {cwd, cols, rows, shell?} → {ptyId}
```

### 4.5 事件（11 类）

| 事件 | 载荷要点 | 频率/备注 |
|---|---|---|
| `evt.agent.status` | `{state:"cold|starting|ready|degraded|exited", pid, rssMb, workspaces, lastError}` | 状态变化 + 10 s 心跳 |
| `evt.session.frame` | v4 wire frame：`topic, subscriptionId, fromSeq, toSeq, payload.kind=snapshot|deltas` | token 流主通道，允许合并 |
| `evt.session.index` | `{revision, upserted[], removed[]}` 或 v4 `sessions-index` 帧 | 任务列表/侧栏 |
| `evt.session.title` | `{sessionId, title}` | 标题生成 |
| `evt.interaction.requested` | `{requestId, kind, sessionId, toolName?, riskLevel?, question?, options[]}` | 权限/AskUser/Plan |
| `evt.interaction.resolved` | `{requestId, decision, by}` | 多窗口同步 |
| `evt.pty.data` | `{ptyId, seq, data|b64}` | 16 KiB 分块 |
| `evt.pty.exit` | `{ptyId, code, signal?}` | — |
| `evt.fs.changed` | `{watchId, paths[], overflow?}` | 120 ms 去抖 |
| `evt.task.index` | `{revision, changedTaskIds[]}` | tasks-index 写回后 |
| `evt.host.shutdown` | `{reason, deadlineMs}` | UI 据此禁用输入 |

事件序号：

- 每个 topic 一个单调 `seq`，`epoch = hostd-<pid>-<startedAt>`；
- 重连/重订阅带 `since`：同 epoch 且 `since.seq+1 >= firstAvailable` → `mode:"resume"`，否则 `mode:"snapshot"`；
- hostd 只保留最近 N 条（默认 4096）事件用于补洞，更早的用 `session.resync` 从 agent 拉快照。

### 4.6 权限与 AskUserQuestion

现状（`agent.rs` reader）：agent 以 **server→client request** 发 `interaction/requestPermission` / `interaction/requestUserInput`，当前实现故意不回复，交给 renderer 的 v4 `resolveInteraction` 命令。

hostd 承接方式：

```
agent ── request(id=77, interaction/requestPermission) ──▶ hostd
hostd: 记录 pending[77] = {sessionId, toolName, ...}
       emit evt.interaction.requested {requestId:"77", ...}
UI:    用户点「允许」→ session/interaction.resolve {requestId:"77", optionId:"allow_once"}
hostd: 发 v4 命令 {type:"resolveInteraction", payload:{requestId, optionId, clientId}}
       emit evt.interaction.resolved
       （不直接回 agent 的 JSON-RPC request，避免与 v4 路径竞态——与现有注释一致）
```

超时/取消：`interaction.cancel` 或 UI 断开 → hostd 以拒绝语义 resolve，避免 agent 永久挂起。

### 4.7 旧接口 → 新接口映射（示例）

| 旧（channel / method） | 新 |
|---|---|
| `zcode-agent` / `sendConversationCommandV4`（`sendText`） | `session.send` |
| `zcode-agent` / `subscribeConversationV4` | `session.subscribe` |
| `zcode-agent` / `conversationResyncV4` | `session.resync` |
| `zcode-agent` / `onDynamicConversationFrame` | `evt.session.frame` |
| `window-controller` / `subscribeControllerV4` | `task.list` + `evt.task.index` |
| `project` / `readProjects` | `project.list` |
| `project` / `readTree` / `prepareSession` | `project.tree` / `session.create` |
| `zcode-task` / `listTasks` / `getTaskMeta` | `task.list` / `task.meta` |
| `git` / `getRepositorySummary` | `git.status` |
| `git` / `getChanges` / `getDiff` / `stagePaths` | `git.changes` / `git.diff` / `git.stage` |
| `managed-worktrees` / `listWorktrees` / `forkToWorktree` | `worktree.list` / `worktree.create` |
| `terminal` / `create` / `write` / `resize` / `dispose` | `pty.create` / `pty.write` / `pty.resize` / `pty.dispose` |
| `oauth` / `startOAuthWithPolling` / `pollPendingOAuth` | `auth.start` / `auth.poll` |
| `model-selection` / `getView` | `model.view` |
| `provider-settings` / `resolveModelConfig` | `model.list` |
| `file-watcher` / `watch` / `onDynamicChange` | `fs.watch` / `evt.fs.changed` |

### 4.8 版本演进规则

1. `protocol` 采用 `zcode.domain/<major>`；`major` 变化才允许删改字段。
2. 只做加法：新增方法、新增可选字段、新增事件；**禁止**改字段语义/类型、禁止复用方法名。
3. 事件必须带 `v`（事件载荷版本）；未知事件忽略，未知字段忽略。
4. 能力协商：`rpc.hello.capabilities` 双向声明；hostd 不支持的能力不注册方法（UI 用 `capabilities` 隐藏入口）。
5. 废弃流程：标注 `deprecatedSince` → 保留 2 个 minor → 删除需 major。
6. 错误码固定：`-3260x` 标准；`-32000..-32099` 领域错误（`agent.*`, `git.*`, `auth.*`），`data.code` 稳定可判定。
7. 契约单一来源：`crates/zcode-rpc` 里用 Rust 结构体 + 常量定义，生成 C# DTO 与文档；CI 校验方法表与 `docs/domain-rpc-v1.md` 一致。

---

## 5. Agent 子进程内存治理

### 5.1 现状审查

| 问题 | 现状 | 证据 |
|---|---|---|
| 单进程还是按 workspace 派生 | **每个 GUI 进程 1 个 agent**；多 workspace 靠多开 GUI（=多 agent） | `main.rs:593` 单次 `agent::spawn`；`Router.agent: Mutex<Option<_>>` |
| workspace 绑定 | `AgentConfig.cwd = workspace_path`，启动参数 `app-server --stdio --surface desktop` | `agent.rs:335`、`agent.rs:781` |
| 退出治理 | stdin EOF → 1.8 s 宽限 → 进程组/Job 强杀；`SPAWNED_AGENTS` + 退出门 | `agent.rs:651`、`agent.rs:275`、`winjob.rs` |
| 空闲回收 | **无**：agent 随 UI 生命周期常驻 | — |
| 内存观测 | **无**：只有 `process/childProcesses`、`process/resourceSample` 通知未消费 | `protocol.md` §5 |
| 多 workspace 能力 | GUI 未使用；但 agent v4 `createSession` 的 `workspaceId` 是**路径**，不是 project id | `host-stdio-linux-validation.md` §2 |

现有可复用资产：`AgentHandle::request/command/conversation_subscribe`、`shutdown(grace)`、`is_shutting_down`、`SPAWN_GATE`。这些直接决定「回收」是否安全。

### 5.2 实测数据（Linux，本机，2026-12-23）

环境：`zcode.cjs` 4.2.1 + Node v26.12.1，全新 `HOME`，`app-server --stdio --surface desktop`，读取 `/proc/<pid>/VmRSS`。

| 场景 | RSS | 备注 |
|---|---:|---|
| 默认启动，8 s | 385 MB | 启动瞬时峰值 |
| 默认启动，25–30 s 稳定 | 329–364 MB | 11 threads |
| `--max-old-space-size=192` | ~308–320 MB | 长时间大会话有 OOM 风险 |
| `--max-old-space-size=128 --max-semi-space-size=2` | 314 MB | 同上 |
| 再加 `MALLOC_ARENA_MAX=1 UV_THREADPOOL_SIZE=2`（192 MB heap） | **303 MB** | 9 threads，推荐起点 |
| 第二个 workspace `createSession` | **+25 MB**（→ ~394 MB） | 单进程多 workspace 可行 |
| 再建 10 个会话（同一 workspace） | **+6 MB**（→ ~400 MB） | 空会话内存占用很低 |
| 冷启动到 `startup/storageState: ready` | **1006 / 1021 ms** | 回收后唤醒成本约 1 s |

重要结论：

1. **不需要为每个 workspace 派生 agent**：单进程可服务多个 workspace（`workspaceId` 传路径即可）。这是把 16 × agent 降到 1 的前提。
2. agent 的 RSS 主体是**匿名内存（约 250 MB）+ 60 MB 文件映射**，V8 heap cap 只能省 ~50 MB；`MALLOC_ARENA_MAX` 再省 ~10 MB。
3. 冷启动仅 ~1 s，**空闲回收的体验代价可接受**（配合 UI 骨架屏/乐观输入）。

> Windows 的 `zcode-agent.exe`（SEA/Electron-as-node）RSS 必须由 Phase 1 实机测量；本节的调优参数与状态机不依赖具体数值。

### 5.3 AgentSupervisor 设计（hostd 内）

```
        ┌──────────────┐  spawn   ┌──────────────┐  ready   ┌──────────────┐
        │    Cold      │─────────▶│   Starting   │─────────▶│     Warm     │
        └──────────────┘          └──────────────┘          └──────┬───────┘
               ▲                         │ fail                  │ idle > TTL
               │                         ▼                       ▼
        ┌──────┴───────┐          ┌──────────────┐          ┌──────────────┐
        │    Dead      │◀─────────│   Degraded   │◀─────────│   Draining   │
        └──────────────┘  retry   └──────────────┘  crash   └──────────────┘
```

策略参数（建议默认值，可配置）：

| 参数 | 默认 | 说明 |
|---|---|---|
| `pool.maxLocal` | **1** | 本地 profile 只保留 1 个 agent；v2 可调 1–2 |
| `pool.maxRemote` | 1 / SSH source | MVP 不做远端；P3 每个 source 1 个，LRU 淘汰 |
| `idle.ttl` | **10 min** | 无活跃 turn、无订阅者、无待处理交互、无排队自动化 |
| `idle.ttlActiveWindow` | 30 min | 窗口在前台但无操作时放宽，减少「看一眼就回收」 |
| `grace.shutdown` | 1.8 s | 沿用现有 `shutdown(grace)` |
| `wake.timeout` | 30 s | 超过则 `evt.agent.status=degraded` |
| `restart.backoff` | 1/2/5/15/30 s | 5 次后进入 degraded，等待用户重试 |
| `mem.softCap` | 600 MB | 超限且空闲 → 立即回收；活跃 → 只告警 |
| `mem.hardCap` | 900 MB | 超限且空闲 → 强杀；活跃 → 拒绝新 turn，提示重启 |
| `mem.sample` | 10 s | Linux `/proc`；Windows `K32GetProcessMemoryInfo` |
| `reap.minAge` | 60 s | 防止刚启动就被回收（抖动） |

状态机规则：

- **Warm → Draining**：`now - max(lastTurnEnd, lastRequestAt) > TTL`，且 `activeTurns == 0`、`pendingInteractions == 0`、`subscribers == 0`、`automationQueue == 0`。
- **活跃保护**：每个 session 维护 `activeTurns`；权限弹窗未决时 `pendingInteractions > 0`，绝不回收（否则用户看到弹窗但 agent 已死）。
- **回收动作**：先 `session.stop`（若有）→ 关闭 stdin（EOF 优雅退出）→ 等 1.8 s → 进程组/Job 强杀 → 标记 `epoch` 失效。
- **唤醒**：任何需要 agent 的方法（`session.send/create/resume`、`project.tree` 合并）→ `ensure_agent()`；并发请求共享同一个 `Starting` future，避免惊群。
- **多 workspace**：`session.create` 时把 `workspaceId=workspacePath` 写入 v4 envelope；hostd 不因 workspace 变化重启 agent。仅当 agent 报 `proto.workspaceUnsupported`（Phase 1 需验证的边界）才降级为「每 workspace 一个 agent + LRU 1」。
- **崩溃隔离**：agent 退出 → 所有 session 标记 `agent-lost` → 保留 UI 会话列表（来自 `hostdb`）→ 下一次发送时自动重启并从 `hostdb`/快照恢复。
- **观测**：`rpc.metrics` 返回 `{agent:{state,pid,rssMb,children,uptime}, hostd:{rssMb,threads}, uiHint:{...}}`；UI 状态栏可显示（调试模式）。

### 5.4 端到端内存预算

| 组件 | 冷空闲 | 活跃 | 峰值（含 MCP/工具） | 依据 |
|---|---:|---:|---:|---|
| Avalonia UI（1 窗口，AOT，虚拟化） | 100–140 | 130–170 | 180–220 | TKCode 实测空闲 139 / 峰值 267 MiB（含 AtomUI） |
| `zcode-hostd` | 20–35 | 30–50 | 60–90 | Rust + sqlite + git diff（已有 1 MiB diff 上限） |
| `zcode-agent`（1 个，调优） | 0 | 300–330 | 330–380 | 实测 303 调优 / 364 默认 |
| agent 子进程（MCP/工具） | 0 | 20–120 | 120–200 | 随 MCP server 数量；空闲 MCP 应关闭 |
| **合计** | **120–175** | **480–570** | **620–780** | |

如何把「活跃态」压到 450 以内：

1. **UI 硬预算 ≤120 MB**：AOT + 编译绑定 + 虚拟化 + Workstation GC + `ConserveMemory`；禁止 WebView、禁止全量 Markdown 控件树。TKCode 的 139 MB 是含重型 UI 库的上限参考，ZCode 首版可更省。
2. **agent 调优默认开启**：`MALLOC_ARENA_MAX=1`、`UV_THREADPOOL_SIZE=2`、`--max-old-space-size=192`（实测 364→303，-17%）。
3. **空闲回收**：用户不操作时 agent 不存在，常驻只剩 UI+hostd。
4. **Windows 优先原生 `zcode-agent.exe`**（若 Phase 1 测得比 Electron-as-node 低 50 MB 以上）；否则考虑 `EmptyWorkingSet` 在空闲 60 s 后修剪工作集（只降 RSS，不降提交内存，需实机验证）。
5. **MCP 治理**：默认不启动未使用的 MCP server；每个 server 计入子进程预算；空闲 10 min 关闭（agent 侧或 hostd 侧 `mcp` 配置控制）。

> 结论：**「总常驻 300–450 MB」应定义为稳态/空闲预算**；单轮活跃期间 480–550 MB 属合理超调。若产品要求「任意时刻 ≤450」，需要额外拍板（见 §9）：限制 MCP、降低 UI 预算、或接受 agent 冷启动按需拉起。

---

## 6. Avalonia 客户端工程骨架

### 6.1 参考项目结论（只取对本项目有约束的部分）

| 参考 | 可复用结论 | 不照搬 |
|---|---|---|
| **TKCode**（Avalonia 12.1.3 + .NET 11 RC2 + NativeAOT） | Desktop → JSON-RPC 2.0/stdio → AgentHost；PTY 独立 Host；stdout 只走 RPC、日志走 stderr；编译绑定 + `JsonSerializerContext`；首帧 ~383 ms；桌面进程空闲 139 MiB | 它自带 Agent 内核；ZCode 复用官方 agent，不需要 |
| **StreamMark** | 流式 Markdown：不可变快照 + 冻结前缀 + 尾部增量；`TranscriptView` 做行级虚拟化；跨块选择/复制独立于控件实例 | alpha 阶段，需固定版本并做 AOT/长会话压测 |
| **TKCode.Arc** | Avalonia 12 原生控件库（设计令牌、DataGrid、Monaco 风格编辑器、终端、Dock），NativeAOT-ready | 组件多、依赖重；首版只取必要控件，避免拖大内存/裁剪问题 |
| **Avalonia-Assistant** | 布局范式：左侧任务/空间，中间对话，输入框内嵌模型/权限/工作区选择；MVVM + DI | 其 Agent 循环（pi.net）不用；仅借鉴信息架构 |
| **Octopus** | 分层 MVVM、服务接口化、主题/设置分离的工程组织方式 | 具体业务模型不适用 |

### 6.2 解决方案分层

```
zcode-avalonia/
├── ZCode.sln
├── Directory.Build.props            # net10.0, PublishAot, nullable, warnings-as-errors
├── src/
│   ├── ZCode.App/                   # WinExe, Avalonia 12, 组合根/DI/窗口/托盘/深链
│   │   ├── App.axaml(.cs)
│   │   ├── Views/{MainWindow,SettingsWindow,ComposerWindow,PermissionWindow}.axaml
│   │   ├── Platform/{WindowsJob,WindowsIme,Tray,SingleInstance,DeepLink}.cs
│   │   └── app.manifest / runtimeconfig.template.json
│   ├── ZCode.ViewModels/            # CommunityToolkit.Mvvm, 无 Avalonia 引用（可单测）
│   │   ├── Shell/{MainViewModel,ProjectTreeViewModel,TaskListViewModel}
│   │   ├── Session/{SessionViewModel,TranscriptViewModel,ComposerViewModel}
│   │   ├── Interaction/{PermissionViewModel,AskUserViewModel}
│   │   └── Settings/{ModelsViewModel,ProvidersViewModel}
│   ├── ZCode.Domain/                # DTO + 领域枚举 + 错误码（无依赖）
│   ├── ZCode.Rpc/                   # IHostTransport, StdioTransport, RpcClient, EventBus, seq/resume
│   ├── ZCode.Services/              # IProjectService/ISessionService/IGitService/...
│   ├── ZCode.Controls/              # 虚拟化消息流、Diff、终端、Composer（IME 承载）
│   └── ZCode.Tests/                 # ViewModel + 协议回放测试（NDJSON fixture）
└── tools/
    ├── ZCode.ProtocolGen/           # 从 crates/zcode-rpc 生成 DTO/常量（可选）
    └── ZCode.MemoryHarness/         # 启动→空闲→流式→长会话 的 RSS 采样
```

依赖方向：`App → ViewModels → Services → Rpc → Domain`；`Controls` 只依赖 `Domain`/`ViewModels` 的抽象，不反向依赖 `App`。

### 6.3 关键实现点

**消息流虚拟化**

- 使用 `TranscriptView`（StreamMark）或自研 `VirtualizingStackPanel` + `ItemsRepeater`；
- 禁止 `ScrollViewer > ItemsControl`（会实例化全部消息）；
- 每个 block 一个稳定 `Key`（partId），增量只更新尾部；历史页用 `session.messages` 分页加载（`before`/`limit`）；
- 代码块/表格/图片按需实例化；离屏内容只保留文本模型，不保留控件。

**Composer（输入框）**

- 使用原生 `TextBox`（多行、`AcceptsReturn`）或自绘 `TextPresenter` + `TextInputMethodClient`；
- IME 组合期间：`TextInput` 事件才进入文本模型，`KeyDown(Enter)` 在 `PreeditText` 非空时**不得发送**；
- 候选框定位依赖 `TextInputMethodClient.CursorRectangle`，Avalonia 12.1 修复了 Windows preedit 光标位置（12.1.0 release notes），**最低版本 12.1.x**；
- 不要在 `TextBox` 上叠 Flyout/Popup 承载候选/补全（见 §6.4）。

**GC / 运行时配置**

`runtimeconfig.template.json`：

```json
{
  "configProperties": {
    "System.GC.Server": false,
    "System.GC.Concurrent": true,
    "System.GC.RetainVM": false,
    "System.GC.ConserveMemory": 6,
    "System.GC.DynamicAdaptationMode": 0,
    "System.Runtime.TieredPGO": true,
    "System.Text.Json.JsonSerializer.IsReflectionEnabledByDefault": false
  }
}
```

- `ConserveMemory` 6：更积极压缩，换少量 CPU；Phase 1 用 0/3/6/9 做 A/B；
- 不开 Server GC（UI 单线程分配为主，Server GC 会按核数放大堆）；
- `RetainVM=false` 让空闲内存归还 OS；
- 发布后实测 `GC.GetTotalMemory` 与进程 RSS，不要只看 GC 堆（TKCode 的 GC 堆仅 21–28 MiB，RSS 却 139 MiB）。

**AOT / 裁剪**

- `PublishAot=true`、`PublishTrimmed=true`、`TrimMode=full`（库需标注 `IsTrimmable`）；
- Avalonia XAML 编译绑定 + `x:DataType`；`AvaloniaUseCompiledBindingsByDefault=true`；
- 不用 `CommunityToolkit.Mvvm` 的反射式 `ObservableValidator`（用源生成或手写）；
- `JsonSerializerContext` 覆盖所有请求/响应/事件 DTO；`JsonElement` 只用于 v4 frame 透传；
- 托盘/通知用 Avalonia 12 原生 API，避免 WinForms 互操作（会破坏裁剪）。

### 6.4 规避项（踩坑清单）

| 坑 | 现象 | 规避 |
|---|---|---|
| 用 `Flyout`/`Popup` 做输入相关弹层 | 中文候选框错位、焦点丢失、`WM_IME` 消息进错 HWND、点击外部即关闭 | 权限确认/AskUser/设置用 **独立 `Window` + `ShowDialog`** 或 `ContentDialog`；候选框交给系统 IME，不自绘 |
| `ItemsControl` 套 `ScrollViewer` | 1000 条消息全量实例化，内存/滚动爆炸 | `ItemsRepeater`/`ListBox` 虚拟化；分页加载 |
| 每个 token 更新整个 Markdown 文档 | CPU 飙高、滚动抖动 | `MarkdownStream` 追加 + 冻结前缀 + 后台解析（StreamMark 模式） |
| `Binding` 反射 | AOT 裁剪后运行时崩 | 编译绑定 + `x:DataType` |
| `DateTime.Now`/本地时区混用 | 会话排序错乱 | 统一 UTC + 展示层转换 |
| 在 UI 线程做 JSON/DB | 输入卡顿 | hostd 侧完成，UI 只做 DTO 反序列化 |
| 多窗口各自 new 一个 RPC 客户端 | 事件重复、seq 混乱 | `IHostConnection` 单例，窗口共享；订阅按 windowId 过滤 |
| 直接杀 hostd 进程 | agent 孤儿（尤其 Windows） | 只走 `rpc.shutdown`；异常退出依赖 Job Object 链 |
| 用 `Console.WriteLine` 调试 | 污染 stdout 协议流 | 日志走 stderr/文件；`ZCODE_RPC_TRACE=1` 时 tee 到文件 |

### 6.5 Windows 实机 IME 验收清单

环境矩阵：Win11 23H2/24H2 × (微软拼音 / 搜狗拼音) × (100%/150%/200% DPI) × (单屏/双屏) × (本地/RDP)。

| # | 用例 | 通过标准 |
|---|---|---|
| 1 | 中文输入法激活后输入 `nihao` | 候选框跟随光标，不偏移、不闪烁；上屏「你好」 |
| 2 | 组合期间按 `Enter` | **不发送消息**；仅上屏；再按 Enter 才发送 |
| 3 | 组合期间按 `Esc` | 取消组合，输入框内容回到组合前 |
| 4 | 组合期间按 `Backspace` | 只删组合串，不删已上屏文本 |
| 5 | 组合期间用方向键移动光标 | 组合串不丢、不重复上屏 |
| 6 | 组合期间点击窗口其他区域 | 组合正常提交或取消，不残留 preedit |
| 7 | 中文标点（，。？！）与全角符号 | 正常上屏，不被快捷键拦截 |
| 8 | 中英混输（Shift 切换） | 状态同步，无重复字符 |
| 9 | 在权限确认 `Window` 打开时输入 | 弹窗不抢 IME 焦点；关闭后焦点回到 composer |
| 10 | 在设置窗口/多窗口间切换 | 每个窗口独立 IME 状态，无串焦 |
| 11 | 150%/200% DPI + 双屏拖动 | 候选框位置/大小正确 |
| 12 | RDP 断线重连 | 输入法恢复，无卡死 |
| 13 | 长文本（>10k 字）+ 中文 | 输入延迟 <50 ms，无逐字卡顿 |
| 14 | 粘贴含 emoji/代理对的文本 | 不截断、不乱码；发送后 agent 收到一致内容 |
| 15 | 输入法候选框与补全/`@` 提及弹层同时出现 | 不重叠遮挡；Esc 只关一层 |
| 16 | 切换输入法（Win+Space）时正在组合 | 组合安全提交/取消，不崩溃 |

自动化建议：用 WinAppDriver/FlaUI 做 1–8 的冒烟；11–16 必须人工实机。Phase 1 的 IME Spike 结果回填本节。

### 6.6 内存验收方法

- `ZCode.MemoryHarness`：启动 → 空闲 60 s → 打开 1 个 1000 条会话 → 流式 2 min → 空闲 10 min，采样 `WorkingSet64`、`PrivateMemorySize64`、`GC.GetTotalMemory(true)`；
- 目标：空闲 ≤120 MB、1000 条会话 ≤180 MB、流式峰值 ≤220 MB（仅 UI 进程）；
- 同时采集 hostd/agent 的 RSS，输出总账；CI 只做回归阈值（相对基线 +15% 报警）。

---

## 7. 里程碑（Phase 2 之后）

| 阶段 | 内容 | 出口标准 |
|---|---|---|
| **M0（本设计）** | 文档 + RPC 表 + 风险清单 | 评审通过，参数拍板 |
| **M1** | `zcode-core` 影子 crate + `zcode-hostd` 骨架（hello/ping/shutdown） | `cargo test --workspace` 308+ 通过；hostd 可被 UI 启停 |
| **M2** | RPC：project/task/session(create/send/subscribe)/interaction + agent supervisor | 真实 agent 端到端：新建会话→发送→流式→中断→权限确认 |
| **M3** | Avalonia 骨架：项目树/任务列表/消息流/Composer（IME） | Windows 实机 IME 清单 1–8 通过；UI 空闲 ≤140 MB |
| **M4** | git/worktree/pty/auth/model + 空闲回收 + metrics | 活跃态总内存 ≤550 MB；空闲 ≤200 MB；孤儿进程 0 |
| **M5** | AOT 发布、安装包、深链/托盘/单实例 | 首帧 ≤500 ms；安装/升级/卸载干净；崩溃可恢复 |

---

## 8. 风险与待拍板项

| # | 决策/风险 | 选项 | 建议 |
|---|---|---|---|
| 1 | 450 MB 是「空闲」还是「任意时刻」 | A. 稳态 ≤450，活跃允许 550；B. 任意时刻 ≤450 | **A**；若必须 B，则限制 MCP + UI ≤100 MB + agent 冷启动按需 |
| 2 | agent 单进程多 workspace 的 Windows 行为 | A. 已验证 Linux；B. Windows 需 Phase 1 验证 | 先按 A 设计，保留「每 workspace 一个 + LRU 1」开关 |
| 3 | `src-tauri` 兼容版保留多久 | A. 1 个 release；B. 长期双轨 | **A**（安全修复除外），避免双实现漂移 |
| 4 | 是否保留 daemon 模式 | A. MVP 只做 host 模式；B. 同时保留 WS daemon | **A**；`daemon` 作为 core feature 保留，remote/SSH 到 P3 |
| 5 | 传输是否一步到位 Named Pipe | A. stdio 先行；B. 直接 Pipe | **A**；等出现「UI 重启不丢 hostd / 多客户端」需求再抽象 |
| 6 | 官方桌面与本应用共用 `~/.zcode` | 现有 profile 锁只保护本应用；官方桌面不取锁 | Phase 1 实机验证 SQLite 并发；hostd 写操作加 `busy_timeout` + 串行化 |
| 7 | Markdown 渲染选型 | StreamMark（alpha）vs 自研 | 先 StreamMark 固定版本 + 抽象 `ITranscriptRenderer`，保留替换 |
| 8 | agent heap cap | 128/192/不设 | 默认 192 + arena=1；大会话 OOM 时回退 256，并上报 |
| 9 | 权限弹窗形态 | `Window` vs `ContentDialog` vs Flyout | **Window**（独立 HWND，IME/焦点最稳） |
| 10 | 事件透传 vs 重新建模 | 直接转发 v4 frame vs 转成领域事件 | **直接转发**（省一层映射与回归）；只对 interaction 做领域化 |

---

## 9. 附录：可复现命令与数据

### 9.1 测试基线

```bash
cd zcode-gui-rs/backend && cargo test --offline
# test result: ok. 308 passed; 0 failed; 2 ignored
```

> 任务口径中的「301 个单测」是较早版本；当前基线为 **308 passed / 2 ignored**（另有 Windows-only 测试在 Linux 上不编译）。拆分过程中以该集合为硬门禁，只允许数量增加。

### 9.2 Agent RSS / 冷启动实测

```bash
# 空闲 RSS（默认）
( sleep 30 ) | HOME=/tmp/zc-h node ~/.zcode/server/releases/4.2.1-linux-x64-*/runtime/zcode.cjs \
  app-server --stdio --surface desktop &
sleep 25; grep VmRSS /proc/$!/status

# 调优
NODE_OPTIONS="--max-old-space-size=192 --max-semi-space-size=2" \
MALLOC_ARENA_MAX=1 UV_THREADPOOL_SIZE=2 ...   # 303 MB / 9 threads

# 冷启动：扫描 startup/storageState -> phase=ready，约 1.0 s
```

### 9.3 多 workspace 单进程验证（NDJSON 探针）

```
createSession(workspaceId=/tmp/zc-p-a) → accepted
createSession(workspaceId=/tmp/zc-p-b) → accepted   # RSS +25 MB
+10 sessions(workspaceId=/tmp/zc-p-b)  → accepted   # RSS +6 MB
```

探针需响应 agent 的 `session/requestRuntimePreferences`（严格 schema，5 个字段），否则 `createSession` 会以 `fault.command.executionFailed` 失败。

### 9.4 参考文档

- `docs/protocol.md`：daemon/host/CLI 协议、v4 方法表、25 类会话事件、135 个 stdio 方法
- `docs/channel-protocol.md`：MessagePort 二进制帧、61 个 `*Service`
- `docs/window-zcode-api.md` / `.json`：145 个 `window.zcode` 方法、144 个通道
- `docs/host-stdio-linux-validation.md`：host 模式 v4 语义（createSession/subscribe/frame）
- `docs/protocol-methods.json` / `docs/protocol-events.json`：机器可读契约
- `docs/windows-test-0.4.16.md`：Windows 实机已知问题
- TKCode / StreamMark / TKCode.Arc / Avalonia-Assistant：Avalonia 12 工程与内存参考

---

## 10. M1/M2 实施对齐（2026-12-23）

本节记录实际落地的契约与文档草案的差异，Avalonia 侧以本节 + `crates/zcode-rpc/src/lib.rs` 为准。

### 10.1 落地位置

```
zcode-gui-rs/Cargo.toml                       workspace（crates/*, backend, src-tauri）
zcode-gui-rs/crates/zcode-rpc/                Domain RPC v1 帧/错误码/方法/事件常量
zcode-gui-rs/crates/zcode-core/               25 个领域模块（#[path] 影子引入）+ event.rs
zcode-gui-rs/crates/zcode-hostd/              stdio server + AgentSupervisor + MVP 方法
zcode-gui-rs/src-tauri/src/main.rs            TauriEventSink 兼容适配器
```

- `zcode-core` 与 `src-tauri`、`backend` 共用同一份源码，无复制；
- `terminal`/`filewatch` 已改为 `Arc<dyn EventSink>`，`daemon` 已改用 `tokio`；
- `remote`/`deeplink`/`dialogs`/`channelserver` 仍留在 Tauri 壳（P3 再处理）。

### 10.2 已实现方法（canonical）

| 分组 | 方法 |
|---|---|
| host | `host.hello`, `host.ping`, `host.shutdown`, `host.metrics` |
| project | `project.list`, `project.tree`, `project.create`, `project.update`, `project.delete`, `project.reorder`, `project.measure` |
| task | `task.list`, `task.get`, `task.meta`, `task.move`, `task.archive`, `task.delete` |
| task group | `task.group.list`, `task.group.save` |
| session | `session.create`, `session.list`, `session.subscribe`, `session.unsubscribe`, `session.rowsRange`, `session.send`, `session.interrupt`, `session.close`, `session.set` |
| interaction | `interaction.resolve`, `interaction.cancel` |
| auth | `auth.status`, `auth.start`, `auth.poll`, `auth.cancel`, `auth.logout` |
| model | `model.list`, `model.view`, `model.select` |

兼容别名（保留给按草案实现的客户端）：

```
rpc.hello|ping|shutdown|metrics → host.*
task.groups                    → task.group.list
taskGroup.list|save|move       → task.group.list|save / task.move
```

事件：`evt.agent.status`（`cold|ready|exited`）、`evt.session.frame`、`evt.session.index`、`evt.interaction.requested|resolved`、`evt.task.index`、`evt.host.shutdown`；`evt.pty.*` / `evt.fs.changed` 由 core 的 EventSink 产生，hostd 侧对应方法排在 M4。

### 10.3 与第 4 节草案的微调

1. **握手方法名**：`rpc.hello/ping/shutdown/metrics` → `host.*`（草案名仍可调用）。
2. **taskGroup 命名**：canonical 用 `task.group.*`，`taskGroup.*` 作为别名。
3. **中断语义**：`session.interrupt` 映射 v4 命令 `stop`（payload 可带 `expectedForegroundExecutionId`），没有单独的 `session.stop`。
4. **关闭语义**：`session.close` 调用 agent stdio `session/close`，并清掉本地订阅；agent 已回收时返回 `closed:false` 而不是拉起进程。
5. **`session.rowsRange`**：直接透传 `v4/conversation/rowsRange`，自动补 `topic=conversation/<sessionId>` 与 `connectionId`。
6. **`model.select` 是会话级**：映射 `switchModelConfig`，必须带 `sessionId`；全局默认模型仍由 hostsvc/agent 启动探测维护，不在本方法内改 `setting.json`。
7. **`interaction.resolve` 载荷**：采用 v4 真实 schema `{interactionId, answer:{optionId|freeText|action|content}}`，同时接受平铺的 `optionId`；事件里额外带 `requestId`/`kind` 便于 UI 关联。
8. **`evt.session.index`**：`params = {topic, frame}`，`frame` 是 agent 原始 sessions-index wire frame；不在 hostd 重新建模。
9. **`project.measure`**：需要真实 agent 句柄（复用 `projectdata::measure`）；mock/无 agent 时返回 `agent.unavailable`。
10. **`evt.agent.status`** 增加 `exited` 状态，`lastError` 携带 agent 退出 status；`host.metrics` 的 `agent` 复用同一结构。
11. **单实例**：hostd 使用 `~/.zcode/hostd.lock`（与 Tauri 的 `gui-host.lock` 分离），第二个 hostd 以退出码 3 拒绝启动。

### 10.4 门禁结果

```bash
# 统一使用 rustup stable（cargo/clippy 版本必须一致；本机 /usr/bin/cargo 为 1.96，
# 与 ~/.cargo/bin/clippy-driver 1.100 混用会触发 E0514）
PATH="$HOME/.cargo/bin:$PATH" cargo test --workspace --offline
#   zcode-backend-tests 308 passed / 2 ignored
#   zcode-core          243 passed / 2 ignored
#   zcode-gui            69 passed
#   zcode-hostd          33 passed
#   zcode-hostd stdio     2 passed
#   zcode-rpc             6 passed
#   合计 661 passed / 4 ignored / 0 failed

PATH="$HOME/.cargo/bin:$PATH" cargo clippy --workspace --all-targets --offline -- -D warnings
#   Finished, 0 warnings
```

### 10.5 已知限制 / 下一步

- **真实 agent 启动未进 CI**：`ProcessAgentFactory` 复用 `AgentConfig::discover`，但门禁只测 mock + 协议；首次真机联调需设置 `ZCODE_AGENT_ENTRY/NODE` 并验证 `session.create → send → frame`。
- **Windows 指标**：`GetProcessMemoryInfo` 仅在 Windows 编译；Phase 1 实机确认字段与权限。
- **单客户端假设**：一个 stdout writer、一个 UI 连接；多客户端/UI 重启重连仍留给 Named Pipe 扩展。
- **PTY/FS 方法**：事件已就绪（core → EventSink），但 `pty.*`/`fs.*` RPC 排在 M4。
- **权限/AskUserQuestion**：依赖 agent 真实 v4 `resolveInteraction` 行为；mock 已覆盖往返，真实 agent 需在 M3 联调确认 `interactionId` 与 `answer` 形状。
- **空闲回收的会话连续性**：回收后 UI 需按 `evt.agent.status=exited/cold` 重新 `session.subscribe`；hostd 会对已知 topic 自动重订阅并拿 snapshot，但客户端仍应处理 `logEpoch` 变化。

---

## 11. Phase 3.1 双端契约收口 + 真实 Agent 端到端闭环（2026-12-23）

本节是 M1/M2 之后**唯一有效的对齐记录**：C# 客户端、`zcode-hostd`、单测与文档在同一批改动里
收口，`crates/zcode-rpc` 仍是单一事实源。`zcode-avalonia/docs/RPC-ALIGNMENT.md` 为客户端视角
的同版说明。

### 11.1 方法/事件收口对照

| 领域 | 草案/旧实现 | 收口后（canonical） | 关键行为 |
|---|---|---|---|
| 宿主 | `rpc.hello/ping/shutdown/metrics` | `host.hello/ping/shutdown/metrics` | 旧名保留为 alias；客户端只发 `host.*` |
| 会话分页 | `session.messages`（`rowsRange{start,count}`） | `session.rowsRange`（`beforeRowId?` + `limit`） | `beforeRowId=null` = 尾页；`start` 为绝对 `rowId`，`count`=items 数；`limit` 上限 300 |
| 中断 | `session.stop` | `session.interrupt` | 映射 v4 `stop`；`expectedForegroundExecutionId` 可带 |
| 重命名/切换 | `session.rename` | `session.set`（`title` / `providerId+modelId` / `mode`） | 成功即发 `evt.session.title` |
| 模型切换 | `model.select`（sessionId 可缺） | `model.select`（**sessionId 必填**） | 客户端缺少 sessionId 时本地直接报错 |
| 交互 | `{requestId, optionId, answers, modifiedInput}` | `{interactionId, answer:{optionId\|freeText\|action\|content}}` | `content{questionId:答案}` 承载多问题 AskUser |
| 事件载荷 | `evt.session.frame` 直接透传 agent 嵌套帧 | hostd **拍平**为 `{topic,subscriptionId,fromSeq,toSeq,payload}` | `payload.kind=snapshot\|deltas`；`deltas` 是 v4 操作序列 |
| 任务索引 | `evt.task.index {revision, changed}` | `evt.task.index {revision, changedTaskIds[]}` | 与索引帧、客户端字段一致 |
| 会话标题 | 仅索引帧内嵌 | `evt.session.title {sessionId,title}` | 来自 `session.set`、索引帧或 `state.updated.meta.title` |

### 11.2 真实 agent 联调暴露并修复的问题

1. **stdout 纯净性**：`agent.rs` 的 ready 日志用了 `println!`，污染 hostd 的 NDJSON stdout；
   改为 `eprintln!`。客户端此前会把它当非 JSON 行跳过，属于潜在协议断裂。
2. **`session.subscribe.visibility`**：v4 只接受 `foreground|background`，客户端传 `ui` 会被
   agent 拒绝；hostd 统一归一化为 `foreground`。
3. **帧形状**：agent 的 `v4/conversation/frame` 参数是 `{topic,subscriptionId,deliveryKind,epoch,seq,frame:{fromSeq,toSeq,payload}}`，
   不是草案的平铺结构；hostd 拍平后客户端才能按一份 schema 解析。
4. **deltas 不是 `part.delta`**：真实帧是 `row.appended / row.upserted / row.delta{rowId,path,append} /
   state.updated{control.phase} / row.removed`。客户端改为「整行 upsert + 文本增量」两路事件，
   `partId = entityId ?? toolCallId ?? row-<rowId>`，与 `userPartId` 去重一致。
5. **会话没有模型**：v4 `createSession` 不带 `config.modelSelection` 时，`sendText` 报
   `Session model must be provider-qualified`。hostd 用 `hostsvc` 的 `preferredSelection`
   （含 `reasoningLevel` 默认档）注入 create/send；缺 `options` 会触发
   `Reasoning level is required`。
6. **个人 provider 配置**：`~/.zcode/v2/provider_config.json` 的 `modelConfigRules` **必须同时**
   含 `providerModelRules` 与 `manualProviderModelRules`（哪怕空数组），否则 agent 判定整份
   配置非法并回退到空 registry（表现为 `Provider Registry 中不存在 Model`）。
7. **冷启动 guard**：回收后首次 `sendText` 会短时返回 `status=rejected, reasonCode=guard.runtimeInitializing`；
   hostd 现在在 30 s 内按 200 ms→1.5 s 退避重试，并把该 reason 标为 `retryable`。
8. **回收后空白**：hostd 的 pump 持有 agent 的 `Arc`，导致 agent 被优雅回收后通知通道不关闭、
   `evt.agent.status=cold` 永不发送。改为 reaper 由 Host 持有并在回收后主动发状态，pump 增加
   2 s 存活探针，客户端在 `ready` 后自动重新 `session.subscribe` + 拉首页，快照回放让会话不空白。
9. **重复权限请求**：agent 在未决期间会重发 `interaction/requestPermission`；hostd 按
   `interactionId` 去重，客户端 `InteractionCoordinator` 也按 id 去重，避免弹窗叠加。
10. **空白 profile 的 projectId**：`project.list` 合成的 `host-local-*` 项目未持久化，
    `session.create{projectId}` 曾返回 `project.not-found`；hostd 把它解析回默认 workspace。

### 11.3 三进程 E2E（`zcode-gui-rs` 之外，脚本在 `zcode-avalonia/tools/e2e/`）

隔离 `HOME=/tmp/zcode-avalonia-e2e-home`，`zcode-agent` 4.2.1（本机 release），LLM 由
`mock-provider.mjs`（OpenAI `chat/completions` SSE，纯本地）替代；`ZCODE_HOSTD_IDLE_TTL_SECS=5`。
`node run-e2e.mjs` 一次跑完 A（hostd 直连）与 B（NativeAOT `ZCode.App`）两段，**35/35 断言通过**：

| 段 | 覆盖 | 结果 |
|---|---|---|
| A | `host.hello`、`project.list`、`task.list`、`session.create`（`e2e-mock/mock-model`） | 通过 |
| A | `session.subscribe` + 首帧 `snapshot`（`payload.kind=snapshot`，`logEpoch` 一致） | 通过 |
| A | `session.send` → `row.appended/row.delta/row.upserted` → 350+ 字符 `deltas`（含 ```rust 代码块） | 通过 |
| A | `session.rowsRange` 尾页 `items=2, range=2+2, total=4, hasMoreBefore=true`，`totalRows` 单调 | 通过 |
| A | 权限：`evt.interaction.requested`（`kind=permission`, 2 options）→ `interaction.resolve{answer:{optionId:"allow_once"}}` → 工具 `success` | 通过 |
| A | `session.interrupt` → 流在 4.5 s 内停止，turnHeader 终态 `completedInterrupted` | 通过 |
| A | 空闲回收 → `evt.agent.status=cold`；再发消息冷启动，重订阅快照回放 `rows=8`，历史 `items=9/total=13` | 通过 |
| A | `host.shutdown` → hostd `exit=0`，agent 进程消失 | 通过 |
| B | AOT `ZCode.App` 拉起 hostd/agent，`host.hello` 0.1.0，无 mock 回退，建会话 | 通过 |
| B | 流式渲染（`rows=3`）+ 代码块（`stream.code_block=true`）+ 高亮命中（`renderer.matches=2`） | 通过 |
| B | 权限弹窗往返（`interaction.count=1`）、中断、空闲回收提示、冷启动自动恢复（`rows=9`） | 通过 |
| B | 退出码 0、hostd/agent 全部退出（**0 孤儿**） | 通过 |

### 11.4 内存实测（VmRSS / PSS，MB）

同一台机器（Linux x64，Node 26.12，agent 4.2.1），`ZCODE_HOSTD_IDLE_TTL_SECS=5`：

| 场景 | `ZCode.App`（AOT） | `zcode-hostd` | `zcode-agent` | 合计（RSS） |
|---|---:|---:|---:|---:|
| 活跃 · 流式+工具（A 段，无 UI） | — | 18 | **356 / PSS 314** | ~374 |
| 回收后冷启动（A 段，重新拉起） | — | 19 | **370 / PSS 327** | ~389 |
| 冷空闲 · agent 已回收（B 段空窗） | **207.8 / PSS 180.2** | 19.6 / PSS 13.8 | 0 | **~227** |
| 活跃 · AOT UI 峰值（B 段，流式+权限+中断+恢复） | **212.3 / PSS 184.5** | 19.6 | ~348（`evt.agent.status`） | **~580** |

- B 段 1 s 采样序列在 `reports/memory-phases.json`；agent 在 UI 段重启后采样会漏掉新进程的
  爬升期，因此活跃态 agent 以 `evt.agent.status.rssMb`（348）与 A 段 `/proc` 实测（356/370）为准。
- 冷空闲（UI+hostd）~227 MB 高于设计草案 120–175 MB 的乐观区间：高亮默认开启（+~11 MB）、
  Fluent2+Arc 主题与 StreamMark 文档 AST 是主要成本；作为编码客户端可接受，M4 再评估
  `MarkdownStream` 增量与主题精简。

### 11.5 门禁（Phase 3.1 完成时）

```bash
PATH="$HOME/.cargo/bin:$PATH" cargo test --workspace --offline      # 668 passed / 4 ignored
PATH="$HOME/.cargo/bin:$PATH" cargo clippy --workspace --all-targets --offline -- -D warnings  # 0
dotnet test ZCode.sln                                               # 39 passed
dotnet publish src/ZCode.App -c Release -r linux-x64 -p:PublishAot=true -p:StripSymbols=true   # 0 告警
dotnet publish src/ZCode.App -c Release -r win-x64 --self-contained -p:PublishAot=false        # 0 告警
```

### 11.6 遗留 / M4 事项

- **Windows 实机**：IME 16 项清单、`GetProcessMemoryInfo` 指标、Job Object 链式回收仍需实机复核
  （本机仅 Linux/Xvfb）。
- `session.resync` 仍未实现：同 epoch 内 seq 缺口的补洞依赖 agent 的 snapshot 重放；M4 补
  `session.resync` 或显式 gap 检测。
- `evt.agent.status` 心跳（10 s）未实现；目前只在状态变化时发送。

---

## 12. M4 交付摘要（Phase 3.3）

| 里程碑 | 交付 |
|---|---|
| M4.1 | `evt.task.index` / `evt.session.index`（hostd 归一化 `revision/upserted/removed`）/ `evt.session.title` 驱动侧栏 150 ms 合并刷新（`TaskListViewModel.RefreshAsync` 原位对账、`ProjectTreeViewModel` 保选中）；`auth.status/start/poll/cancel/logout/callback` 登录态与浏览器轮询 UI；`model.list` 增加扁平 `models[] + defaultModelId`，composer 模型选择器（`model.select` 必带 `sessionId`）与 build/edit/plan/guarded 模式（`session.set`）；独立 `SettingsWindow`（账号/模型/`host.metrics` 2 s 轮询）。 |
| M4.2 | `git.status/changes/diff/stage/unstage/discard/commit/branches/generateCommitMessage` 与 `worktree.list/create/remove`，全部复用 `zcode_core::git/worktree/commitmsg`；`zcode-avalonia` 右侧 Git & Worktree 面板（变更列表、高亮 Diff、暂存/提交/AI 生成、worktree 新建/删除）。 |
| M4.3 | `pty.open/write/resize/close` 对接 `zcode_core::terminal`（`portable-pty`：Linux PTY / Windows ConPTY），输出走 `evt.pty.data`（`chunkSeq` 与信封 `seq` 分开）、退出走 `evt.pty.exit`；`pty.close` 与 `host.shutdown` 均 `close_all()` 回收子进程；Avalonia 终端面板仅镜像 hostd（C# 不启动任何 shell）。 |
| M4.4 | Avalonia `TrayIcon`（显示/隐藏/退出，headless/无 StatusNotifier 自动跳过）；`SingleInstance`（应用数据目录文件锁 + 回环 TCP 交接）；`zcode://workspace/open` 校验（拒绝相对路径、UNC、设备路径、`..`）→ 独立确认 `OpenWorkspaceWindow`；`zcode://oauth/callback` → `auth.callback` 归因。 |

### 12.1 门禁（Phase 3.3 完成时）

```bash
PATH="$HOME/.cargo/bin:$PATH" cargo test --workspace --offline      # 682 passed / 4 ignored
PATH="$HOME/.cargo/bin:$PATH" cargo clippy --workspace --all-targets --offline -- -D warnings  # 0
dotnet test ZCode.sln                                               # 76 passed
dotnet publish src/ZCode.App -c Release -r linux-x64 -p:PublishAot=true -p:StripSymbols=true   # 0 告警
dotnet publish src/ZCode.App -c Release -r win-x64 --self-contained -p:PublishAot=false        # 0 告警
node tools/e2e/run-e2e.mjs                                          # 48/48（含 git/pty + 0 孤儿）
```

### 12.2 需 Windows 实机复测

- ConPTY 终端（`pty.open/write/resize/close`、退出码、0 残留）；
- 托盘图标（`TrayIcon` + StatusNotifier 缺失场景）、单实例 TCP 交接、Win 深链注册
  （`zcode://` 协议处理器）与 `workspace/open` 确认窗口；
- OAuth 浏览器回环回调（`auth.start` → 浏览器 → `zcode://oauth/callback` → `auth.callback`）；
- 中文 IME 在新增的 `OpenWorkspaceWindow` / `SettingsWindow` / `ModelPickerWindow` 中的组合输入。

---

## 13. M6.1 交付摘要（自动化 / Off-Peak / 桌面通知）

| 面 | 契约 |
|---|---|
| 定时任务 | `automation.list/create/update/delete/pause/resume/restart/runNow/runs/deleteRun`，复用 `zcode_core::automation` 的存储、cron/schedule-rule 计算与 dispatch；手动与定时 dispatch 都走 v4 `createSession` + `sendText` 命令信封，运行结果回写 `automation_runs`。 |
| 生命周期 | hostd 启动时 `automation::recover_stale_runs` 释放上一个进程遗留的 `running` 认领（hostd 持有 `hostd.lock`，启动时不可能有本进程在途 dispatch），避免重启后卡死在 stale `running` / `claimed`。 |
| 事件 | `evt.automation.updated {automationId, reason}`、`evt.task.index`（运行完成后带产生的 sessionId）；与既有侧栏「定时任务」系统分组投影（`cronAutomationId`）一致。 |
| Off-Peak | `offpeak.list/update/pause/resume/delete/support`，只管理 `tasks-index.sqlite` 中本地已有条目（`queued`/`paused` 可改标题/模型，全状态可删）；`offpeak.support` 诚实返回 `supported:false, ticketService:false, reason:"coding-plan-remote-unsupported"`，不伪造取号或额度。 |
| 通知判定 | `notification.focus {sessionId, focused}` 由 UI 上报；hostd 仅对「非当前会话」或「窗口失焦」的 turn 完成 / 权限 / AskUser 发 `evt.notification.task {id, kind, title, body, taskId, sessionId, workspacePath}`，同一 `kind:去重键` 10 s 节流。`kind = turn_completed | permission_required | ask_user | automation_completed`。 |
| 客户端 | `ZCode.App/Platform/INotificationService`：Windows 原生 `Shell_NotifyIcon` 气球/Toast（隐藏 message-only 窗口，`[UnmanagedCallersOnly]` 回调，点击聚焦主窗并 `session.create(draftSessionId)` 切回任务，NativeAOT 0 反射）；Linux `notify-send`（缺失或无守护静默降级）；`ZCODE_E2E=1` 走 probe 记录不弹窗。`SettingsWindow` 通知开关写 `setting.update {desktopNotifications}`。独立 `AutomationWindow`（零 Flyout）提供定时任务与 Off-Peak 最小 CRUD/启停/立即运行界面。 |

---

## 14. M6.3 交付摘要（对比原版补齐的 6 项高价值能力）

| 面 | 契约（Domain RPC v1 → agent） |
|---|---|
| Slash 命令 | `commands.query`。两种用法：① `{commands:[{"sessionId","commandId"}…] \| ["commandId"…], clock?}` → `v4/commands/query` 原样转发（1..=64 个 key，`clock` 仅限全局桶），返回 `{source:"agent", results, clock}`；② `{sessionId?, query?, limit?}` → 返回会话快照里的 `slashCommands` 目录（`{name, description, inputHint, source}`），`source:"snapshot"`，`cached:false` 表示该会话还没收到快照。目录由 hostd 的事件泵从 `evt.session.frame` 快照与 `session/compact` 返回的 snapshot 中缓存，不额外拉取。 |
| `@` 引用 | `mentions.query {sessionId?, query?, limit?, pluginId?, tool?}`。聚合三类来源：`fsservice::search`（工作区文件，`insertText:"@<相对路径>"`；空 query 不搜索，避免每次击键全树遍历）、`skills/referenceCatalog`（`insertText:"@<skill name>"`）、`plugins/referenceCatalog`（`insertText:"@<displayName\|name>"`）；给出 `pluginId`+`tool` 时额外转发 `plugins/mentionItems` 并使用 agent 自己的 `insertText`。每个来源独立失败并写入 `warnings[]`（agent 冷启动时仍可用文件候选）。 |
| 上下文构成 | `session.contextComposition {sessionId, modelSelection?}` → `v4/conversation/contextComposition`（agent schema 严格，只发这两个字段），返回 `{sessionId, composition}`；`composition` 结构与 agent 一致（`estimatedTokens/freeTokens/categories[{id,tokens,chars,items}]/phase/model/…`）。事件 `evt.session.contextComposition {sessionId, revision}` 转发 `v4/conversation/contextCompositionChanged`（该通知只带会话与 revision，客户端据此重读）。 |
| 手动压缩 | `session.compact {sessionId, instructions?, expectedRevision?}` → CLI `session/compact`（超时 330 s，CLI 允许 5 分钟）。返回 `{sessionId, state, alreadyRunning, inputId, operationId, response}`；agent 的整份 state snapshot 只用于刷新 slash 目录后丢弃，不进 Domain RPC 帧。 |
| Plans / Todo | `session.plans {sessionId}` → `v4/conversation/plans`（带 `workspace` + `sessionId`，与 agent 严格 schema 对齐；`plans` 是终态 ExitPlanMode 的 `toolCallRow[]`，`atSeq/atLogEpoch` 为水位）+ 快照里的 `plan:{items[{id,content,status}], updatedAt}`（Todo 清单）。 |
| 后台 Bash | `session.backgroundBashOutput {sessionId, workId?}`：带 `workId` → `v4/conversation/backgroundBashOutput`（`{kind:"output", workId, status, output≤8KiB, truncated, outputPath}` 或 `{kind:"unavailable"\|"unsupported"\|"read_failed", workId, code?}`），并附上快照里的 work 摘要；不带 `workId` → `{works}`（快照 `backgroundWorks`，`{workId, kind, title, status, cancellable, …}`），供 UI 选目标。`session.cancelBackgroundTask {sessionId, taskId \| workId}` → CLI `session/cancelBackgroundTask`，若 agent 已移除该方法（-32601）则退化为 v4 命令 `cancelBackgroundWork`，`path` 字段说明走了哪条。 |
| 插件管理 | `plugins.list/overview/describe/install/uninstall/update/setEnabled/configure/resetConfig/validate/restoreBuiltin/cancelOperation/referenceCatalog/marketplace.add/marketplace.remove/marketplace.update/workspaceTrust`，逐一对齐 CLI `plugins/*` 的严格参数（必填项在 hostd 先校验，避免 zod 报错串直出）；install/update/marketplace 变更使用 300 s 超时。插件 **UI 页面**（extension panel）不实现：需要 Chromium 沙箱，`plugins/overview.capability` 原样透传给设置页提示。 |
| 工作区信任 | `workspace.hooksTrustGrant {action:"list"\|"approve"\|"grant"}`：`list` 返回快照 `workspaceHookAdmission` + 待审 `workspaceHookReview` 交互（含 `reviewFlowId/generation/interactionId/bundleDigest/items`）；`approve` 以 v4 命令 `respondWorkspaceHookReview`（`decision{action:"trust_selected", reviewItemIds}`）回答该审核流；`grant` 直接转发 `workspace/hooks/trustGrant {bundleDigest, hookDeclarationDigest}`（两者必须是 64 位 sha256 十六进制）。`workspace.mcpTrust {action:"list"\|"set"}`：`list` 把用户配置翻译成 agent 严格声明形状（stdio `{name,command,args,env[]}` / http|sse `{name,type,url,headers[]}`）后调 `mcp/list mode:"status"`，返回每个服务的 `trusted/declarationDigest/workspaceTrust`；`set` 转发 `workspace/mcp/trust`。 |
| 能力声明 | `host.hello.capabilities` 追加 `commands.query`、`mentions.query`、`session.contextComposition`、`session.compact`、`session.plans`、`session.backgroundBash`、`plugins.manage`、`plugins.marketplace`、`workspace.hookTrust`、`workspace.mcpTrust`。 |
