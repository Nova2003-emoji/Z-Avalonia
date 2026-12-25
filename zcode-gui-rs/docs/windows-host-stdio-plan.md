# Windows 本地 Host stdio 桥实施计划（MVP）

- 状态：**Phase 1–2 已实施并在 Linux 完整验证**（2026-11-24，host stdio 提交）；
  Windows 官方安装发现 + 最小启动接线已完成并通过 xwin 交叉检查
  （`docs/windows-host-install-discovery.md`）；P0.4 启动/退出诊断、Job Object、
  单实例 profile 锁与 Windows release 打包已完成；剩余 Windows 实机验证。
- 项目：`/path/to/repo/zcode-gui-rs`
- 基线：`main`，最近提交 `260d43d`（单仓库合并，详见 `STATUS.md` #74），此前
  `17405e8`（Windows 架构确认）、`6d81a21`（Windows daemon 路径/启动修复）。开始前确认
  工作树干净。
- 相关：`STATUS.md` #73（Windows 组件结构）、#74（Git 仓库结构）、记忆
  `zcode-windows-architecture.md`、`zcode-gui-rs-project-status.md`。

## 0. 仓库与基线（2026-11-24）

`zcode-gui-rs` 已并入工作区单仓库，不再是独立仓库：

- 仓库根 `/path/to/repo`，分支 `main`，远端 GitHub 私有库 `<repo>`
  （`https://github.com/<owner>/<repo>`）。
- 本目录在仓库中的前缀是 `zcode-gui-rs/`（79 个跟踪文件）。原独立仓库的 34 条提交已用
  `git-filter-repo --to-subdirectory-filter zcode-gui-rs` 重写保留；`git log -- zcode-gui-rs`
  和 `git blame` 可用；合并提交 `eafeb50`，当前 HEAD `260d43d`。
- `zcode-gui-rs/` 内**没有 `.git`**：所有 git 操作在仓库根执行，不要在此目录 `git init`
  或提交。原 `.git`（789MB，含不可达对象）备份在
  `/path/to/backup`。
- 未跟踪的本地产物：`src-tauri/target/`（9.2G）、`shell/renderer-copy/`、
  `node_modules/`、`dist/` 等；仓库 `.git` 约 4.1MB。跨机用
  `gh repo clone <owner>/<repo>`，克隆结果只有源码，构建产物需本地重建。

## 1. 目标与范围

官方 Windows 桌面安装包**不含本地 server/daemon**：本地链路是

```
Renderer → Window Host → zcode.cjs app-server --stdio
```

`zcode server` 是独立 R2 CLI/daemon，v4.0.0 release 只有桌面安装包，没有 Windows server 资产。
当前 Tauri Windows 版依赖 `%USERPROFILE%\.zcode\server\run\status.json`，因此不可用。

本计划在 Rust 侧实现与官方同款的 Window Host ↔ agent stdio 桥：

- Windows 默认走 **host 后端**（stdio agent）；
- Linux 保留现有 **daemon WS 后端**（`/ws/host`），不回归；
- 远程 SSH scoped 后端保持 `DaemonHandle` 不变。

### MVP 范围（用户已确认）

必须完成：

1. Windows 上启动本地官方 agent，UI 完整挂载；
2. 项目/会话列表来自真实本地数据；
3. 打开会话显示历史；
4. 发送消息并渲染流式回复；
5. 退出时清理 agent 进程树。

不承诺（后续里程碑）：

- 插件市场安装/技能/MCP 完整调用；
- 自动化/用量/任务高级操作；
- 插件 UI（MCP Apps 沙箱）；
- 多窗口、WSL/Docker、手机远控。

MVP 中这些通道允许返回确定性空值/`service_unavailable`，但不能阻塞 UI 挂载。

## 2. 已确认事实（不要重新逆向）

### 2.1 官方 Windows 包结构

- `packages/desktop/electron-builder.config.js` 的 Windows `extraResources` 仅包含：
  - `bundled-tools/<platform>/runtime-host/zcode-runtime-host.exe`
  - `bundled-agents/<platform>/glm`（agent 的 `zcode.cjs`）
  - ripgrep / native tools / 图标
  - **没有 server-core / zcode-server / server CLI**
- 配置注释原文：
  > Host 进程用 app 自带的 Electron Node runtime（`ELECTRON_RUN_AS_NODE`）执行
  > `zcode.cjs app-server --stdio`，不再随包内置独立 Node 二进制。远端 SSH/WSL 仍走原生二进制。
- 官方 R1 文档：`Renderer → WindowHostRuntime → Local CLI`；remote 才 → `zcode-server`。
- 官方 R2 文档：`zcode server` 是独立安装的 Server CLI（`serve --daemon`、标准目录
  `<dataRoot>/server`，支持 Windows 服务注册），不属于桌面安装包。
- GitHub v4.0.0 release 资产只有 `SHA256SUMS` + mac/win 桌面安装包，无 Windows server CLI。

### 2.2 Host ↔ agent 协议（从 `out/host` 确认）

- 传输：**newline-delimited JSON over stdin/stdout**。
  - 发送：`JSON.stringify(msg) + "\n"` 写入 child.stdin。
  - 接收：按 `\n` 切行，去掉行尾 `\r`，`JSON.parse`；空行忽略。
- 消息形状：
  - 请求：`{ "id": <number>, "method": "<string>", "params": {...}, "trace"?: ... }`
  - 成功响应：`{ "id": <number>, "result": <any> }`
  - 失败响应：`{ "id": <number>, "error": { "message": ..., "code"?: ..., "data"?: ... } }`
  - 通知：`{ "method": "<string>", "params": {...} }`
  - server→client 请求：`{ "id", "method", "params" }`，client 必须回
    `{id,result}` 或 `{id,error}`。
- 请求 id 从 1 递增；官方默认请求超时 60s。
- 特殊通知：
  - `startup/storageState`：存储准备状态，ready 前请求会被门控；
  - `pluginStartupDegraded`：插件降级标记。
- 存储准备子进程：
  - 启动：`app-server --stdio --prepare-storage --cwd <workspace>`
  - 子进程发 `startup/storagePath` → host 回 `startup/storagePathReady {reuse}`；
  - 进度 `startup/storageState`；完成 `startup/storagePrepared`；
  - 官方 storage prep 单行上限 65536 字节。
- 方法命名示例（官方 `ue` 表）：
  - `runtime/capabilities`
  - `workspace/readPresentation`
  - `appControlListProjects` / `appControlListSessions` / `appControlReadSession` /
    `appControlCreateSession` / `appControlSendToSession` 等
  - `session/create|read|messages|subscribe|send|events|stop|fork|compact|...`
  - `provider/*`、`plugins/*`、`skills/*`、`mcp/*`、`mcp/ui*`
  - `interaction/requestPermission|requestUserInput|requestProviderRuntimeHeaders|
    requestOfficialMcpAuthHeaders|requestCredentialCipher|...`
- 官方实现参考（只读）：
  - `~/tmp-zcode-gui/asar-out/out/host/chunk-O6MP7ZHZ.js`
    - `ZCodeStdioTransport`（JSON-line 发送/接收）
    - `ZCodeProtocolClient`（pending/timeout/notification/server-request）
    - `resolveDefaultZCodeAgentCommand`（agent 启动命令）
  - `~/tmp-zcode-gui/asar-out/out/host/chunk-IEBWXNOE.js`（方法常量表 `ue` / schema 表）
  - `~/tmp-zcode-gui/asar-out/out/host/index.js`（renderer-facing host 服务与映射）
- 官方仓库有 `scripts/dev/zcode-stdio-tap.mjs`（dev 代理，可记录 host↔agent 流量）。

### 2.3 Agent 启动方式（Windows 打包态）

- 可执行：官方安装目录的 `ZCode.exe`（Electron）。
- 环境：`ELECTRON_RUN_AS_NODE=1`。
- 参数：`<install>\resources\glm\zcode.cjs app-server --stdio --surface desktop`。
- cwd：workspace 路径。
- 官方还支持 env 覆盖：
  - `ZCODE_AGENT_SERVER_COMMAND`
  - `ZCODE_AGENT_SERVER_ARGS_JSON`
  - `ZCODE_AGENT_SERVER_CWD`
- 不要用 shell 拼接；Rust `Command` 参数数组启动。

### 2.4 当前 Tauri 代码接入点

- `src-tauri/src/channelserver.rs`
  - `Backend` enum：约 91–110 行（Local/Remote 都包 `DaemonHandle`）
  - `Router`：112 行起；`backend()` 145 行；`dispatch_request` 236 行；
    `dispatch_listen` 613 行
- `src-tauri/src/daemon.rs`
  - `DaemonHandle::request/listen/dispose_listen/bootstrap_hello`：50/71/98/139 行
- `src-tauri/src/main.rs`
  - setup/daemon 连接循环：约 207–255 行
  - `dirs_home()`、`read_daemon_status()`、`read_ingress_token()`、`connect_daemon()`：330–435 行
- `shell/browser-shim/zcode-shim.js`
  - Tauri 分支：`shim_ready` 等待、`shim_frame`、`zshim-frame`、
    `tauriSendStartupState` / `postTauriPorts`（约 1095–1180 行）
- 现有启动修复（保留）：
  - Windows 优先 `USERPROFILE`
  - 日志打印 `daemon root:` 与具体读取错误
  - daemon 未就绪时每秒 `starting_services`，不误报 30s 失败

## 3. 目标架构

```
官方 renderer（不改）
  ↕ MessagePort 二进制（现有 channelserver.rs 保持）
Tauri Rust Router
  ├─ Local backend 选择
  │   ├─ Linux: DaemonBackend（现有 WS /ws/host → zcode server）
  │   └─ Windows: HostBackend（JSON-lines stdio → 官方 agent）
  │         ZCode.exe (ELECTRON_RUN_AS_NODE=1)
  │         resources\glm\zcode.cjs app-server --stdio --surface desktop
  └─ Remote scoped backend: DaemonHandle（现有 SSH remote core，不动）
```

后端选择：

- `ZCODE_GUI_BACKEND=daemon|host` 显式覆盖；
- 未设置时：Windows 默认 `host`，Linux 默认 `daemon`；
- host 模式不读 `server/run/status.json`，`shim_ready` 以 host 握手成功为准。

## 4. 实施阶段

### Phase 0 — 协议/可行性 spike（先做）

目的：确认 MVP 方法、参数/结果、事件、storage 时序、交互请求，再动 Rust。

1. 解包官方 Linux AppImage（只读源料，不修改 `~/tmp-zcode-gui`）：
   ```bash
   mkdir -p /tmp/zcode-appimage
   cd /tmp/zcode-appimage
   /path/to/ZCode.AppImage --appimage-extract
   find squashfs-root -path '*resources/glm/zcode.cjs' -o -name zcode | head
   ```
2. 用 Electron-as-Node 启动 agent（路径按 find 结果调整）：
   ```bash
   export HOME=/tmp/zcode-host-home
   mkdir -p "$HOME/.zcode/v2" /tmp/zcode-host-ws
   # 测试用 provider 配置可复制现有副本；不要写主 ~/.zcode
   ELECTRON_RUN_AS_NODE=1 \
     /tmp/zcode-appimage/squashfs-root/zcode \
     /tmp/zcode-appimage/squashfs-root/resources/glm/zcode.cjs \
     app-server --stdio --surface desktop
   ```
   在 stdin 发一行：
   ```json
   {"id":1,"method":"runtime/capabilities","params":{}}
   ```
   确认 stdout 返回 `{id:1,result:...}`。
3. 依次探测并记录：
   - `workspace/readPresentation`（workspacePath）
   - `appControlListProjects` / `appControlListSessions`
   - `session/create`、`session/read`、`session/messages`、`session/subscribe`、`session/send`
   - `session/events` 通知形状
   - `startup/storageState` 何时出现、是否必须先跑 `--prepare-storage`
   - 是否会发 `interaction/requestPermission|requestUserInput|requestProviderRuntimeHeaders|
     requestOfficialMcpAuthHeaders|requestCredentialCipher`
4. 获取官方 `scripts/dev/zcode-stdio-tap.mjs`（GitHub API contents，raw 可能超时），
   对照真实 host 调用序列；若不可用，用 30 行 Node 代理记录 stdin/stdout。
5. 产出 `docs/host-protocol-notes.md`：每个 MVP 方法的请求/响应样例、事件、时序、错误。

**Gate**：

- 若 agent 自带可用的 `server serve --daemon`（且 Windows 可用），暂停 A，改用
  “启动本地 server + 现有 WS 桥”的 B 方案（工作量更小）。
- 若基本 `session/send` 必须依赖无法实现的官方认证交互，记录并调整 MVP 验收。

### Phase 1 — Rust agent 客户端与进程管理

新增 `src-tauri/src/agent.rs`：

1. `AgentStdioTransport`
   - 发送 `{id,method,params}\n`；
   - 读取线程/任务按行解析（`\r` 去除，空行忽略，单行上限 1 MiB，超限关闭并报错）；
   - 分流：响应 / 通知 / server 请求；
   - `on_message` 多播、`on_close`。
2. `HostClient`
   - pending map：`id -> oneshot`，默认 60s 超时，abort 支持；
   - `request(method, params)`、`notify`、`respond`、`respond_error`；
   - `startup/storageState` gate：ready 前挂起申请，failed 时 reject；
   - `listen`：注册事件过滤器，把 agent 通知转成 renderer 事件；
   - 关闭时 rejectAll，避免悬挂。
3. `AgentProcess`
   - 解析 agent 入口并启动；
   - stderr 环形缓冲（保留最近 N KB，启动失败时打印）；
   - 退出/崩溃：记录 code/signal，按需重启（MVP 可只报错，不自动重启）；
   - 退出清理：关 stdin → 等待 → 杀进程树；
     - Windows：Job Object（`windows` crate）或 `taskkill /PID <pid> /T /F` 兜底；
     - Unix：进程组 kill。
   - storage 准备：
     - 对每个 workspace 先跑 `--prepare-storage` 子进程；
     - 实现 `startup/storagePath` → `startup/storagePathReady`；
     - 等待 `startup/storagePrepared`；
     - 再启动主 agent，等待 `startup/storageState` ready。
4. 测试
   - JSON-line 编解码；
   - fake agent（Node 脚本）验证 request/response/notification/server-request/timeout/close；
   - 真实 agent 集成测试（Phase 0 的 AppImage）。

### Phase 2 — 抽象后端 + MVP 映射

1. `channelserver.rs`
   - 新增 trait：
     ```rust
     #[async_trait]
     pub trait AgentBackend: Send + Sync {
         fn client_id(&self) -> &str;
         fn kind(&self) -> BackendKind; // Daemon | Host
         async fn request(&self, channel: &str, method: &str, arg: Value) -> Result<Value, String>;
         async fn listen(&self, channel: &str, event: &str, arg: Value)
             -> Result<(u32, mpsc::UnboundedReceiver<Value>), String>;
         async fn dispose_listen(&self, id: u32);
         async fn is_ready(&self) -> bool;
     }
     ```
   - `Backend::Local { agent: Arc<dyn AgentBackend> }`；`DaemonHandle` 实现 trait；
   - `Router::backend()` 依据 `ZCODE_GUI_BACKEND`/平台返回 host 或 daemon；
   - 远程 `Backend::Remote` 保持 `DaemonHandle`。
2. 新增 `src-tauri/src/hostmap.rs`
   - `map_request(channel, method, params) -> HostCall`；
   - `map_event(agent_method, params) -> Vec<(topic, payload)>`；
   - 未映射方法返回 `service_unavailable: host method not mapped`，并记日志（不要静默成功）。
3. MVP 映射表（先用 Phase 0 结果校正）：

   | Renderer 需求 | Agent 方法 / 处理 |
   |---|---|
   | `workspace/readPresentation` | `workspace/readPresentation` |
   | 项目列表 | `appControlListProjects`（或 `workspace/readPresentation` 派生） |
   | 会话列表 | `appControlListSessions`（或 `session/list`） |
   | 打开会话 | `appControlReadSession` / `session/read` + `session/messages` |
   | 订阅会话 | `session/subscribe` |
   | 发送 | `session/send`；`zcode-agent.sendConversationCommandV4` 转 envelope |
   | 流式事件 | `session/events` → 现有 conversation/controller 投影 |
   | 模型/Provider | `runtime/capabilities` + `provider/*`（缺失给默认值） |
   | `setting` | agent 无对应则返回本地 setting/default，保证 UI 挂载 |
   | 插件/技能/自动化 | `plugins/list`、`skills/referenceCatalog` 只读；其余空列表 |
   | 权限/用户输入 | `interaction/requestPermission|requestUserInput` 转 renderer 事件 |
   | 官方认证/凭据 | Phase 0 决定；最小实现或明确报错 |

4. `zcode-agent` v4 握手
   - `helloConversationV4`：host 本地返回 `protocolVersion:3`、
     `clientMode: "desktop-continuous"`（与现有 daemon 特例一致）；
   - `initializeConversationV4`：记录并校验 clientId；
   - `sendConversationCommandV4`：复用现有 envelope/clientId 重写，再调 `session/send`；
   - `subscribeConversationV4`：映射到 `session/subscribe`，事件按原 topic/seq 推回；
   - `createSession` 后自动 subscribe/auto-sendText：沿用现有 `channelserver.rs` 逻辑。

5. 事件投影
   - 复用 `channelserver.rs` 现有 window-controller/tasks-index 投影代码；
   - 输入从 daemon 事件换成 agent `session/events`、`session/list` 快照；
   - 保持 `logEpoch`/`seq`/`subscriptionId` 语义；先保证顺序与去重。

### Phase 3 — Windows 安装发现与启动

1. 发现官方安装目录（按优先级）：
   1. `ZCODE_DESKTOP_EXE` 环境变量；
   2. 与本程序同目录的 `ZCode.exe`；
   3. `%LOCALAPPDATA%\Programs\ZCode\ZCode.exe`；
   4. `%ProgramFiles%\ZCode\ZCode.exe`、`%ProgramFiles(x86)%\ZCode\ZCode.exe`；
   5. 注册表卸载项（DisplayName=ZCode）的 `InstallLocation`；
   6. `HKCU\Software\Microsoft\Windows\CurrentVersion\App Paths\ZCode.exe`；
   7. 正在运行的 `ZCode.exe` 进程路径。
2. 校验 `<install>\resources\glm\zcode.cjs` 存在。
3. 启动命令（参数数组）：
   ```text
   <install>\ZCode.exe
   ENV: ELECTRON_RUN_AS_NODE=1
   ARGS: <install>\resources\glm\zcode.cjs app-server --stdio --surface desktop
   CWD: workspace
   ```
4. 与官方桌面并发：
   - 同一 `~/.zcode` profile 的 SQLite/任务锁会冲突；
   - MVP 检测到官方 `ZCode.exe` 正在运行 → 拒绝并提示“请先退出官方 ZCode”；
   - `ZCODE_HOST_ALLOW_CONCURRENT=1` 可显式跳过（仅调试）。
   - 注意区分我们启动的 agent（cmdline 含 `ELECTRON_RUN_AS_NODE` / `zcode.cjs app-server`）。
5. 失败可诊断：
   - 安装缺失/agent 缺失/storage 失败/握手失败，分别输出明确日志；
   - shim 启动状态不再 30s 超时；必要时显示启动失败页（沿用现有 `starting_services` 保活）。
6. 退出清理：
   - app `RunEvent::Exit` 时关闭 host、杀 agent 树；
   - Windows Job Object 确保子进程随主进程退出。

### Phase 4 — 验证与交付

1. Rust 单测：
   ```bash
   cd src-tauri && cargo test
   ```
   至少覆盖：JSON-line codec、pending/timeout/close、storage gate、映射表。
2. Linux host-mode 集成（不需要 daemon）：
   - 用 Phase 0 的 AppImage agent；
   - `ZCODE_GUI_BACKEND=host` + `ZCODE_AGENT_EXE`/`ZCODE_AGENT_ENTRY` 测试覆盖；
   - Xvfb 启动 Tauri，截图主界面；
   - 用 xdotool 发送“用三个字回答”，确认流式回复；
   - 确认没有连接 `/tmp/zcode-server-test`。
3. Linux daemon 回归：
   - 原 `tests/official/run-isolated.sh` 路径仍可用（或至少 Tauri daemon 冒烟）；
   - `ZCODE_OFFICIAL_ONLY=all` 13/13 不回归。
4. Windows：
   - `cargo xwin build --release --target x86_64-pc-windows-msvc -j 6`；
   - 重新打包 `dist/windows/ZCode-GUI-<version>-win-x64.zip`（构建前先
     `tools/bump-version.sh` 升版本）；
   - 用户在 Windows 实机（官方 ZCode 已安装、已退出）运行，确认：
     - 主界面完整挂载；
     - 项目/会话列表；
     - 打开会话显示历史；
     - 发送并流式回复；
     - 退出后无 agent 残留。
   - 收集日志：`host agent resolved: ...`、`host handshake ready`、`session/send ack`、
     `session/events`。
5. 文档：
   - `STATUS.md` 新增 Windows host 模式验收记录；
   - `dist/windows/.../README.txt` 更新前置条件（官方 ZCode 已安装并退出）；
   - `docs/host-protocol-notes.md` 保留协议样例；
   - 如移植官方 schema/常量，补 `NOTICE`/`LICENSE-APACHE-2.0`。

## 5. MVP 验收清单

- [ ] Windows 不再需要 `%USERPROFILE%\.zcode\server\run\status.json`
- [ ] 启动后日志出现 host agent 路径 + 握手成功
- [ ] 官方 renderer 主界面完整挂载，无启动失败页
- [ ] 真实本地项目/会话列表
- [ ] 打开会话显示历史消息
- [ ] 发送一条消息，出现流式回复
- [ ] 退出 app 后 agent 进程树清空
- [ ] Linux daemon 模式回归通过
- [ ] `cargo test` 通过；官方 E2E 13/13 不回归
- [ ] Windows zip 重新打包；SHA256 记录到 STATUS

## 6. 风险与边界

1. **Host 映射面大**：官方 host 是一个完整服务层；MVP 只做核心子集，其他明确报
   `service_unavailable`，不伪装成功。
2. **权限/官方认证交互**：agent 可能要求 host 提供 provider headers、官方 MCP auth、
   credential cipher、权限/用户输入；Phase 0 必须先确认，MVP 至少实现权限透传或明确报错。
3. **profile 锁冲突**：同一 `~/.zcode` 与官方桌面并发可能锁 DB；MVP 要求先退出官方 ZCode。
4. **Windows 安装路径不固定**：NSIS 允许改目录，必须注册表/进程路径兜底；找不到要给出
   明确提示和 `ZCODE_DESKTOP_EXE` 覆盖。
5. **无法自动化 Windows 实机**：最终验收依赖用户实机日志/截图；Linux 上用 AppImage agent
   做协议和 UI 验证。
6. **插件/自动化/插件 UI 不在 MVP**：插件市场安装、MCP 调用、MCP Apps 沙箱后续做；
   不要为了让插件入口“看起来能用”而返回假成功。
7. **版权/商标**：
   - 独立实现协议，不复制官方 host 代码；
   - 运行时调用用户已安装的官方 agent，不再分发；
   - 若移植 schema/常量表，按 Apache-2.0 保留 NOTICE；
   - ZCode 名称/图标是商标问题，公开分发前换名/换图标或取得授权。

## 7. 建议提交拆分

1. `docs: host stdio protocol notes`（Phase 0）
2. `feat: add host stdio agent client`（Phase 1）
3. `refactor: abstract local agent backend`（Phase 2 抽象）
4. `feat: map renderer core services to host agent`（Phase 2 映射）
5. `feat: discover and launch official Windows agent`（Phase 3）
6. `test/docs: Windows host mode verification`（Phase 4）
