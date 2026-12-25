# Host stdio 本机完整验证（Linux，2026-11-24）

- 仓库：`/path/to/repo`，分支 `main`
- 目标：在 Linux 上把「Tauri 壳 → 官方 agent `app-server --stdio`」的 host 模式完整跑通，
  不依赖本地 server/daemon；同时确认 daemon 模式无回归。
- 隔离环境：
  - `HOME=/tmp/zcode-host-home`（host 冒烟）或 `/tmp/zcode-test-home`（tasks-index 冒烟）
  - workspace `/tmp/zcode-host-ws` / `/path/to/workspace/bridge-test`
  - 未写入主 `~/.zcode`，未启停主 daemon；主 daemon 全程 `state=ready`、`runningTaskCount=1`
    （仅当前会话自身）。
- 被测 agent：`~/.zcode/server/releases/3.19.0-linux-x64-60f71efd6a01/runtime/zcode.cjs`
  （`zcode 0.17.3`），node `v26.12.1`。

## 1. 启动方式

```bash
HOME=/tmp/zcode-host-home \
ZCODE_GUI_BACKEND=host \
ZCODE_AGENT_ENTRY=$HOME_REAL/.zcode/server/releases/3.19.0-linux-x64-60f71efd6a01/runtime/zcode.cjs \
ZCODE_AGENT_NODE=$HOME_REAL/.nvm/versions/node/v26.12.1/bin/node \
ZCODE_HOST_WORKSPACE=/tmp/zcode-host-ws \
ZCODE_TRAY=0 \
  src-tauri/target/debug/zcode-gui --server-root /tmp/zcode-no-daemon
```

- `--server-root` 指向不存在的目录，用于证明 host 模式没有读写 daemon 的 `run/`；
  日志中只有 `[zcode-agent]`，没有 `daemon bridge` / `daemon connect`。
- `ZCODE_GUI_BACKEND` 缺省为 `daemon`，因此原有路径不变；`host|stdio|agent` 等价。
- `ZCODE_AGENT_ENTRY` / `ZCODE_AGENT_NODE` 未设置时，会按
  `~/.zcode/server/releases/*/runtime/zcode.cjs` 找最新 release，并使用同目录 `runtime/node`。

## 2. v4 协议补充（Phase 0 后续发现）

Phase 0 笔记只覆盖了 `session/*`。Rust host 采用官方 Window Host 的 **v4 协议**，实测结论：

1. `v4/command` 的 `createSession`：
   - envelope 的 `sessionId` **必须为 `null`**；否则 `decide` 直接返回
     `status:"rejected", reasonCode:"proto.sessionNotFound"`。
   - `payload.workspaceId` 是 **workspace path**（agent 内部
     `resolveWorkspaceRefFromId` 处理），不是 host 的 project id。
   - 若 renderer 先给了 draft sessionId，把它移到 `payload.sessionId`，agent 会沿用该 id。
   - 成功 ack：`{"status":"accepted","result":{"type":"createSession","sessionId":"sess_..."}}`。
2. `sendText`：envelope `sessionId` 为真实会话 id；`payload.text` 即可。之前用
   `session/create` 建的会话再发 `sendText` 会 `FOREIGN KEY constraint failed`，改用
   v4 `createSession` 后正常。
3. 订阅：
   - 会话 topic：`conversation/<sessionId>`。
   - 会话索引 topic：`sessions-index/<workspaceId>`（workspace path）。
   - 两者都走 `v4/conversation/subscribe`，参数
     `{topic, connectionId, clientMode:"desktop-continuous", workspace:{...}, historyFirst:true}`，
     ack 为 `{ack:{subscriptionId,mode,logEpoch,openTiming?}}`。
   - 通知统一是 `v4/conversation/frame`，`params` 就是 renderer 可直接消费的
     **wireVersion-3** envelope（`kind:"complete"`、`frame.payload.kind:"snapshot"|"deltas"`）。
4. `v4/commands/query` 只接受 `{commands, clock?}`；不能带 `workspaceId`/`workspace`。
5. 模型清单：用 `session/create`（`persistence:"deferred"`、`titleGenerationEnabled:false`）
   拿 `settings.model`，随后 `session/close`。deferred 会话不会进入 sessions-index
   （probe #7 实测），因此不会在 UI 留下垃圾任务。
6. sessions-index 快照/增量已经包含 sessionId/title/phase/lastOutcome 等，host 无需再轮询
   `session/list` 生成会话列表；`session/list` 仍用于项目树的历史任务合并。
7. host 必须响应的 agent server→client 请求与 Phase 0 一致；Rust 侧统一在
   `agent.rs` 的 reader 里处理（runtime preferences / official MCP auth / reply language）。

## 3. 实现落点

| 文件 | 内容 |
|---|---|
| `src-tauri/src/agent.rs` | agent 发现/启动、JSON-line transport、pending+超时、server request 响应、storageState gate、deferred 模型 bootstrap、通知 broadcast、进程退出清理 |
| `src-tauri/src/hostsvc.rs` | settings 读取/合并/写回；tasks-index SQLite 只读项目/任务；合成当前 workspace 项目；模型 selection 视图；task-groups 顺序 |
| `src-tauri/src/channelserver.rs` | `Backend::Host`；renderer `zcode-agent`/`zcode-session`/`model-selection`/`project`/`zcode-task`/`task-groups`/`window-controller` 映射；v4 命令 envelope 变换；agent 通知 → `onDynamicConversationFrame`/`onDynamicSessionsIndexFrame`/lifecycle 事件；controller 快照从 agent 会话生成 |
| `src-tauri/src/main.rs` | `ZCODE_GUI_BACKEND=host` 后端选择、workspace/agent env、host 模式不连 daemon |

关键映射：

- `sendConversationCommandV4` → `v4/command`（`prepare_host_command` 处理 createSession）。
- `subscribeConversationV4` → `v4/conversation/subscribe` topic `conversation/<sid>`。
- `subscribeSessionsIndexV4` → 同一方法 topic `sessions-index/<workspacePath>`。
- `queryConversationCommandsV4` → `v4/commands/query`（丢弃 workspacePath）。
- `getSessionLifecycle` → `session/lifecycle/getState`。
- `readWorkspacePresentation` → `workspace/readPresentation`。
- `conversationPlansV4` / `conversationWorkflowRunsV4` / `conversationFileChangesV4` /
  `conversationContextCompositionV4` / `conversationUsageV4` / `conversationRowsRangeV4` /
  `conversationResyncV4` / `conversationInputPredictionV4` → 对应 `v4/conversation/*`。
- agent 的 `v4/conversation/frame` 通知按 topic 前缀分发给 renderer 的两个监听：
  `onDynamicConversationFrame`（`conversation/`）与
  `onDynamicSessionsIndexFrame`（`sessions-index/`）。

## 4. 验证结果

### 4.1 Rust 单元测试

```text
cargo test host_bridge_tests
running 2 tests
test channelserver::host_bridge_tests::send_text_keeps_session_and_payload ... ok
test channelserver::host_bridge_tests::create_session_moves_draft_id_and_forces_workspace ... ok
```

覆盖 createSession 的 `sessionId:null`/draft id 迁移/workspaceId 覆盖，以及 sendText 不改写。

### 4.2 真实 agent 的 Rust 传输层端到端

```text
ZCODE_TEST_AGENT=1 ZCODE_AGENT_ENTRY=... ZCODE_AGENT_NODE=... \
ZCODE_TEST_HOME=/tmp/zcode-host-home ZCODE_TEST_WORKSPACE=/tmp/zcode-host-ws \
cargo test host_stdio_streams_reply -- --ignored --nocapture
```

结果：

```text
[zcode-agent] ready (client tauri-host-..., workspace /tmp/zcode-host-ws)
[rust host test] session=sess_rusttest_... capturedAssistantBytes=4647
test agent::host_stdio_tests::host_stdio_streams_reply ... ok
```

即：真实 agent 经 Rust `AgentHandle` 完成 `createSession → subscribe → sendText`，
收到 assistant 流式帧（4647 字节）。

### 4.3 Host 模式 UI（无 daemon）

截图：`docs/screenshot-host-stdio-main.png`

- 窗口完整挂载，项目 `zcode-host-ws`、3 个历史会话、模型选择器均来自 agent；
- 自动恢复/打开历史会话，渲染出用户消息「用三个字回答：你好吗」与回复「很好呀」；
- 日志中有 `sendV4 createSession`、`subscribeConversationV4`、
  `fire onDynamicConversationFrame`，没有 daemon 连接；
- `--server-root /tmp/zcode-no-daemon` 证明未触碰 daemon 运行态。

### 4.4 tasks-index SQLite 项目读取

截图：`docs/screenshot-host-stdio-tasks-index.png`

- 使用测试 HOME（`/tmp/zcode-test-home`）里的 `tasks-index.sqlite`，侧栏显示
  `Agent / Surveillance / workspace / HA / bridge-test` 5 个项目；
- 历史任务来自 SQLite + `session/list` 合并，`bridge-test` 项目下已显示 4 条历史任务；
  项目级任务归属通过 projectId/roots 补齐；
- 证明 host 模式可以在 Windows 上直接复用官方桌面的项目索引，不需要 server。

### 4.5 daemon 模式回归

- `cargo build` 通过；
- 隔离 daemon + `tests/official/tauri-smoke.sh`：`[tauri-smoke] ok`，daemon bridge 连接正常，
  `sendV4 createSession` 正常（仅保留原有 `credential.inspectStore` / `extensions` 预期错误）；
- 官方 E2E `ZCODE_OFFICIAL_ONLY=all`：**13 passed, 0 failed**（4 spec / 13 用例），
  日志 `/tmp/zcode-e2e-all.log`。

## 5. 已解决 / 仍待补

已解决：

- `session/create` 后 `sendText` 的外键错误 → 改用 v4 `createSession`；
- createSession envelope sessionId 语义；
- sessions-index 订阅与帧转发；
- 模型清单（deferred 探测、不污染会话索引）；
- 打开历史会话（cold resume + snapshot 帧）；
- 项目/任务/设置/模型的最小 host 服务；
- UI 打开历史时的 `conversationPlansV4`、`conversationWorkflowRunsV4`、
  `supportsConversationQuoteComment`、`zcode-task.getTaskSessionFilePath` 等调用。

仍待补（非本次 MVP 门槛）：

1. **UI 内实际发送**：按既有约束未做自动化 UI 输入；链路已由 4.2 的真实 agent 测试覆盖，
   最终 UI 发送/流式验收留给手动一次。
2. 项目/任务的写操作（新建项目、归档、置顶、任务组持久化）目前多为只读/空实现；
   tasks-index 的写回与官方 host 的 `reserveCreatedTask` 尚未移植。
3. provider-settings 的完整模板/编辑视图（当前只投影 agent 的模型清单）。
4. 插件 UI、自动化、workflow、voice、extension 等 host 扩展能力。
5. Windows 实机：安装目录发现、`ZCode.exe resources/glm/zcode.cjs` 启动、
   同 profile 锁、Job Object 清理（见 §6）。
6. host 模式下 SSH/远端 workspace 的 scoped 后端（当前远端仍走 daemon/scoped 路径）。

## 6. 只能由 Windows 实机确认的项

1. 官方安装目录 / `ZCode.exe` 发现（NSIS 可改目录、注册表/进程路径兜底）。
2. `ELECTRON_RUN_AS_NODE=1 ZCode.exe resources/glm/zcode.cjs app-server --stdio
   --surface desktop` 的实际行为、Node 版本与路径。
3. Windows 打包 agent 的协议版本与 3.19.0 是否一致（v4 帧/错误码）。
4. 同一 `%USERPROFILE%\.zcode` profile 与官方桌面并发的 SQLite/锁冲突；
   tasks-index 在 host 模式下只读，写操作需谨慎。
5. agent 进程树退出清理（Job Object；Linux 侧当前是直接子进程 + kill_on_drop）。
6. Windows 下 UI 首次启动、托盘、WebView2 渲染与 `--server-root` 兼容。

## 7. 复现命令摘要

```bash
# 单元测试
cargo test --manifest-path src-tauri/Cargo.toml host_bridge_tests

# 真实 agent 传输测试（会产生一次模型调用）
ZCODE_TEST_AGENT=1 ZCODE_AGENT_ENTRY=... ZCODE_AGENT_NODE=... \
ZCODE_TEST_HOME=/tmp/zcode-host-home ZCODE_TEST_WORKSPACE=/tmp/zcode-host-ws \
cargo test --manifest-path src-tauri/Cargo.toml host_stdio_streams_reply -- --ignored --nocapture

# host UI 冒烟
HOME=/tmp/zcode-host-home ZCODE_GUI_BACKEND=host ... zcode-gui --server-root /tmp/zcode-no-daemon

# daemon 回归（隔离）
ZCODE_TEST_FORCE=1 tests/official/run-isolated.sh --exec \
  'ZCODE_TAURI_LOG=/tmp/zcode-tauri-daemon-regress.log xvfb-run -a tests/official/tauri-smoke.sh'
ZCODE_TEST_FORCE=1 ZCODE_OFFICIAL_ONLY=all tests/official/run-isolated.sh
```
