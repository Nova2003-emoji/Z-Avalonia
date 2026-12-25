# Host ↔ agent stdio 协议验证（Phase 0）

- 日期：2026-11-24
- 仓库：`/path/to/repo`，分支 `main`
- 起点：`3e9f602`（单仓库结构记录后）
- 隔离环境：`HOME=/tmp/zcode-host-home`，workspace `/tmp/zcode-host-ws`；
  未写入主 `~/.zcode`，未启停主 daemon。
- 被测 agent：`~/.zcode/server/releases/3.19.0-linux-x64-60f71efd6a01/runtime/zcode.cjs`
  （`zcode 0.17.3`），用 `node v26.12.1` 直接运行（不需要 Electron）。
- 原始 transcript（本机临时，不入库）：
  `/tmp/zcode-host-probe/transcript{2,3,4,5}.jsonl` 与 `summary{2,3,4,5}.json`。

## 1. 启动与握手

```bash
HOME=/tmp/zcode-host-home \
  node <release>/runtime/zcode.cjs app-server --stdio --surface desktop
# cwd = /tmp/zcode-host-ws
```

- `zcode.cjs --help` 的命令列表包含 `app-server`，**没有 `server` / `serve` 子命令**；
  该 CLI 不能作为 B 方案的本地 server 入口。
- stdout 是 **newline-delimited JSON**；先收到 `startup/storageState` 通知，
  `phase` 依次为 `checking → committing → ready`（全新库还会经历 `migrating`，26 个 migration）。
  `ready` 之前不应发业务请求。
- 首次请求 `runtime/capabilities` 成功，返回能力标记：

```json
{"id":1,"method":"runtime/capabilities","params":{}}
→ {"id":1,"result":{
  "sessionLifecycleWorkspace":true,"sessionWorkspaceRouting":true,
  "independentPlanState":true,"highspeedCardOwner":true,"historyFirst":true,
  "pluginDiscoveryUi":true,"sessionDirectorySource":true,"residentRowsRange":true,
  "genUiContext":true,"worktreeCwd":true,"extensionInputSource":true,
  "conversationQuoteComment":true,"pluginExtensionSummary":true}}
```

`startup/storageState` 样例：

```json
{"method":"startup/storageState","params":{
  "schemaVersion":1,"attemptId":"...","sequence":5,
  "databaseId":"c8a0575d...","databaseKind":"session",
  "phase":"ready","elapsedMs":3,
  "migration":{"kind":"none","executedCount":0,"committedCount":0,
               "lastAppliedMigrationId":"0026_dwf_run_parent_session_index"}}}
```

## 2. workspace

`workspace` 参数是嵌套对象，**必须同时有 `workspacePath` 和 `workspaceKey`**；
`workspaceIdentity` 可选。传扁平 `workspacePath` 会得到 Zod `Unrecognized key` 错误。

```json
{"id":2,"method":"workspace/readPresentation",
 "params":{"workspace":{"workspacePath":"/tmp/zcode-host-ws",
                        "workspaceKey":"/tmp/zcode-host-ws"}}}
```

成功结果（节选）：

```json
{"workspace":{"workspacePath":"/tmp/zcode-host-ws",
              "workspaceKey":"/tmp/zcode-host-ws"},
 "mode":"build",
 "slashCommands":[{"name":"goal","source":"builtin",...}, ...]}
```

## 3. 会话生命周期（MVP 核心）

### 3.1 列表

```json
{"method":"session/list",
 "params":{"workspace":{"workspacePath":"/tmp/zcode-host-ws",
                        "workspaceKey":"/tmp/zcode-host-ws"}}}
→ {"sessions":[{"sessionId":"sess_905e...","title":"用三个字回答你好吗",
                "titleSource":"generated","status":"idle","mode":"build",
                "createdAt":1795514159178,"updatedAt":1795514164543,
                "workspace":{"workspacePath":"/tmp/zcode-host-ws",
                             "workspaceKey":"/tmp/zcode-host-ws"}}]}
```

### 3.2 打开已有会话：先 ensureReady

直接 `session/read` 未加载会话会返回：
`{"error":{"message":"Session is not active: sess_..."}}`。正确顺序：

```json
{"method":"session/lifecycle/getState","params":{"sessionId":"sess_905e..."}}
→ {"sessionId":"sess_905e...","state":"unloaded","generation":0,"revision":0,"lastError":null}

{"method":"session/lifecycle/ensureReady",
 "params":{"sessionId":"sess_905e...",
           "workspace":{"workspacePath":"/tmp/zcode-host-ws",
                        "workspaceKey":"/tmp/zcode-host-ws"}}}
→ {"completed":true}
```

`ensureReady` 期间会触发 `session/requestRuntimePreferences`（见 §6）。

### 3.3 历史

```json
{"method":"session/read","params":{"sessionId":"sess_905e..."}}
→ {"messages":[...], "session":{...}, "projection":{...},
   "settings":{...}, "protocol":{"name":"ZCode Protocol","version":1},
   "runtime":{...}}
```

`session/messages` 返回同样的 `{messages:[...]}`。
消息结构是 `{info:{role,messageId,semantics,model,...}, parts:[...]}`；
历史里包含注入的 system/user 上下文消息，最后一条 assistant 的 part 文本为实际回复
（本次为 `很好`）。UI 需要按 `info.role`/`semantics` 过滤展示。

### 3.4 订阅与回放

```json
{"method":"session/subscribe",
 "params":{"sessionId":"sess_905e...","deliveryKind":"desktop-continuous"}}
→ {"sessionId":"sess_905e...","eventSeq":3,"events":[]}
```

加 `"afterSeq":0` 会回放历史事件：

```json
→ {"eventSeq":3,"events":[
  {"seq":1,"type":"session.titleUpdated","payload":{...}},
  {"seq":2,"type":"session.resumed","payload":{...}},
  {"seq":3,"type":"session.updated","payload":{...}}]}
```

`deliveryKind` 必填，枚举：`desktop-continuous` / `web-remote-replayable`。

### 3.5 创建

```json
{"method":"session/create",
 "params":{"workspace":{"workspacePath":"/tmp/zcode-host-ws",
                        "workspaceKey":"/tmp/zcode-host-ws"}}}
→ {"messages":[], "projection":{...}, "protocol":{...}, "runtime":{...},
   "session":{"sessionId":"sess_f951...","mode":"build","status":"idle",
              "title":"","workspace":{...},"model":{...}},
   "settings":{"mode":{...},"model":{"available":[...],"current":{...}}}}
```

注意：`sessionId` 在 `result.session.sessionId`，不是顶层；初始 `projection.sessionId`
是 `"unknown"`，以 `session.sessionId` 为准。

### 3.6 发送

```json
{"method":"session/send",
 "params":{"sessionId":"sess_5aea...",
           "content":"请运行 Bash 命令 ls -la /tmp/zcode-host-ws 并告诉我输出"}}
→ {"accepted":true,"sessionId":"sess_5aea...","stateRevision":1}
```

发送后事件经 `session/event` 通知流式到达；完整一次简单问答的 `type` 序列：

```text
session.titleUpdated
turn.started
session.updated
model_request_started
model.streaming        (kind:"text_delta", delta:"很好", done:false)
model_request_completed
session.updated        (content:"很好", stopReason:"stop", usage:{...})
turn.completed         (response:"很好", tokenCount, usage, duration, resultType:"success")
session.titleUpdated   (自动生成标题)
```

带工具（Bash）的序列额外包含：

```text
model.streaming        (kind:"tool_input_start", toolName:"Bash", toolCallId)
model.streaming        (kind:"tool_input_delta", delta:"{\"command\":...}")
model.streaming        (kind:"tool_input_end")
model.streaming        (kind:"tool_call", input:{command,description})
session.updated        (stopReason:"tool-calls")
tool.updated           (kind:"scheduled" → "started" → "result" → "batch")
streamRecovery.updated (kind:"tool_result")
... 第二轮 model.streaming / turn.completed
```

`session/event` 通知信封：

```json
{"method":"session/event","params":{
  "deliveryKind":"desktop-continuous","eventId":"...","seq":5,
  "sessionId":"sess_...","timestamp":1795514164458,"traceId":"...",
  "turnId":"turn_...","type":"model.streaming",
  "payload":{"assistantMessageId":"msg_...","delta":"很好",
             "done":false,"kind":"text_delta"}}}
```

`type` 在 `params.type`（不是 payload 里）。

## 4. 状态/辅助通知

- `state.updated`（不要求订阅，随 session 推）：

```json
{"type":"state.updated","scope":"session","sessionId":"sess_...",
 "workspace":{...},"revision":1,"reason":"prompt_started",
 "patch":{"status":"running"}}
```

  prompt 完成后还会推 `patch:{mode,model,permission,thoughtLevel}`、
  `reason:"prompt_completed"`。
- `session/lifecycle/changed`：

```json
{"method":"session/lifecycle/changed","params":{
  "sessionId":"sess_...","state":"starting|ready|stopping|unloaded",
  "generation":1,"revision":1,"lastError":null}}
```

  失败时 `lastError:{operation:"ensureReady",code:"operationFailed",message:"..."}`。
- `v4/conversation/contextCompositionChanged`：`{"sessionId","revision"}`。
- MVP 可忽略的遥测/辅助：`v4/telemetry/event`、`v4/telemetry/model-request-metrics`、
  `process/mcpTelemetry`、`computer-use/operation-event`。

## 5. `--prepare-storage` 子进程协议

```bash
HOME=/tmp/zcode-host-prep-home \
  node <release>/runtime/zcode.cjs app-server --stdio \
  --prepare-storage --cwd /tmp/zcode-host-ws
```

时序：

1. 子进程发 `startup/storagePath`：

```json
{"method":"startup/storagePath",
 "params":{"path":"/tmp/zcode-host-prep-home/.zcode/cli/db/db.sqlite"}}
```

2. host 必须：
   - `mkdir -p` **父目录**（`dirname(path)`），不要把 `path` 本身建成目录；
   - 判断该文件是否已存在；
   - 发通知（不是 response）：

```json
{"method":"startup/storagePathReady","reuse":false}
```

   首次为 `reuse:false`；文件已存在为 `true`。
3. 子进程持续发 `startup/storageState`（checking/migrating/committing/ready），
   最后发：

```json
{"method":"startup/storagePrepared","params":{}}
```

4. host 关闭 stdin，子进程 exit 0。

踩坑：若把 `path` 建成目录，SQLite 报 `open_failed` / `sqliteCode:14`；
必须只建父目录。
主 agent 自身也会做 session DB 的 storageState（本次未先跑 prepare 也能 ready）；
官方 host 先跑 prepare 是为了 UI 阶段/锁控制，MVP 可先等主 agent ready，
再按需补 prepare。

## 6. server→client 请求（agent 向 host 要东西）

### 6.1 已实际出现且必须响应

`session/requestRuntimePreferences`：

```json
{"id":"server-1","method":"session/requestRuntimePreferences",
 "params":{"sessionId":"sess_...","scope":"runtime-materialization"}}
```

`scope` 还见过 `"user-execution"`。可用响应（本次实测被接受）：

```json
{"askUserQuestionAutoResolutionEnabled":true,
 "nativeSearchEnhancementsEnabled":true,
 "memoryEnabled":false,
 "subagentRuntimeConfigEnabled":false,
 "appControlEnabled":false}
```

`interaction/requestOfficialMcpAuthHeaders`（每个官方插件各一次）：

```json
{"method":"interaction/requestOfficialMcpAuthHeaders",
 "params":{"mcpKey":"sites","pluginId":"zcode-site@zcode-plugins-official",
           "requestId":"official-mcp-auth:2","targetOrigin":"https://zcode.z.ai",
           "workspace":{...}}}
```

无官方认证 resolver 时按官方 fallback 返回：
`{"ok":false,"reason":"official_auth_unavailable"}`；本次 create/send 继续成功，
仅官方插件能力降级。

`session/readReplyLanguage`：

```json
{"method":"session/readReplyLanguage","params":{"sessionId":"sess_..."}}
```

官方 3.18.2 host bundle 中未找到 handler；本次返回 error 后模型仍正常回复
（走默认语言）。**响应 schema 未知**，Rust 侧建议先返回 error 或可配置语言，
并在 Windows 实机复核（这是 Phase 0 的未知项）。

### 6.2 未出现（需后续/Windows 实机确认）

- `interaction/requestPermission`
- `interaction/requestUserInput`
- `interaction/requestProviderRuntimeHeaders`
- `interaction/requestCredentialCipher`

本次 Bash 工具在 `mode:"build"` 下直接执行（事件里 `permissionWaitMs:0`）；
provider 使用内联 key（Acme），没有触发 provider runtime headers。
权限/用户输入、官方 provider 头、credential cipher 需要：
- guarded/需要确认的权限模式；
- 官方登录 provider；
- 或 Windows 实机验证。

## 7. 错误样例

- Zod 参数错误：`code:-32602`，`data.name:"ZodError"`，`message` 含缺失/未知字段。
- 方法不存在（host 层方法）：`code:-32601`，
  `"Method not found: appControlListProjects"`。
  → `appControlListProjects/ListSessions/ReadSession/CreateSession/SendToSession`
  **不是 agent 方法**；它们是官方 Window Host 自己的服务。Rust 侧应映射到
  `session/list|read|create|send` 等（或自己实现 host 方法），不要直接请求 agent。
- 未 ensureReady：`"Session is not active: sess_..."`。
- 请求超时：`"Client request timed out: session/requestRuntimePreferences"`
  （host 未响应 server 请求时）。

## 8. Gate 结论

**A（Rust 实现 Window Host ↔ agent stdio 桥）可行。**

证据：

- 用 node 直接启动官方 agent，`runtime/capabilities` 往返成功；
- `session/create → session/send` 成功，收到完整流式 `session/event`：
  `model.streaming(text_delta)` → `turn.completed(response:"很好")`；
- 带 Bash 工具的第二轮也成功（工具 scheduled/started/result/completed）；
- 重新打开已有会话：`session/list → lifecycle/ensureReady → session/read/messages/
  subscribe(afterSeq)` 全部成功；
- `--prepare-storage` 协议完整跑通（storagePath → storagePathReady → storagePrepared）；
- agent **不需要 server daemon**，Windows 上只需 `ZCode.exe` + `resources/glm/zcode.cjs`。

**B（本地 server + WS）在本机 CLI 上不可用**：`zcode.cjs --help` 没有 `server/serve`
子命令；v4.0.0 release 也没有 Windows server CLI 资产。R2 server CLI 是独立发行物，
当前不作为备选。

## 9. 对实施计划（docs/windows-host-stdio-plan.md）的修正

1. workspace 参数是 `{workspace:{workspacePath,workspaceKey}}`，不是扁平路径。
2. `appControl*` 是 host 层方法，agent 上不存在；项目/会话列表用
   `session/list`（或 host 自己组合）；不要写进 agent 映射表。
3. 事件是 `session/event`（单数）通知；不是 `session/events` 请求。
4. 打开已有会话必须先 `session/lifecycle/ensureReady`，否则 `session/read` 报
   `Session is not active`。
5. `session/subscribe` 必须带 `deliveryKind`；`afterSeq` 可回放。
6. `session/create` 的 sessionId 在 `result.session.sessionId`。
7. `session/requestRuntimePreferences`、`interaction/requestOfficialMcpAuthHeaders`、
   `session/readReplyLanguage` 是必须处理的 server 请求；前两者本次已给出可用响应。
8. 工具调用在 build 模式下可无权限请求直接执行；权限/用户输入交互另行验证。

## 10. 只能由 Windows 实机验证的项

1. 官方 Windows 安装目录/`ZCode.exe` 路径发现（NSIS 可改目录、注册表/进程路径兜底）。
2. `ELECTRON_RUN_AS_NODE=1 ZCode.exe resources/glm/zcode.cjs app-server --stdio
   --surface desktop` 在 Windows 上的实际行为（Node 版本/路径/权限）。
3. Windows 打包 agent 的协议版本是否与本次 0.17.3 一致（官方桌面 3.18.2/4.0.0）。
4. 同一 `%USERPROFILE%\.zcode` profile 与官方桌面并发的 SQLite/锁冲突。
5. agent 进程树在 Windows 的退出清理（Job Object）。
6. 通知/托盘/插件 UI 等 host 侧能力（MVP 外，但影响最终体验）。
7. guarded 权限模式下的 `interaction/requestPermission` 形状与响应；
   官方登录 provider 下的 `requestProviderRuntimeHeaders`。

## 11. 建议下一步

1. 按本笔记修正计划映射表，开始 Phase 1（`agent.rs`：JSON-line transport +
   pending/超时 + server 请求 handler + storageState gate）。
2. 先用 **Linux + 本 agent** 跑 Rust 集成测试（不需要 daemon），再做 Tauri host-mode UI；
3. Windows 侧先做安装发现 + 启动 + 日志，再用实机验证 §10 的项。

## 12. 附录：v4 协议补充（2026-11-24 晚，host 实现阶段）

后续实现 Rust host 时发现官方 Window Host 使用 v4 协议（`v4/*`），而不是 `session/*`。
实测结论（详见 `docs/host-stdio-linux-validation.md`）：

1. **createSession**：envelope `sessionId` 必须为 `null`，否则
   `status:"rejected", reasonCode:"proto.sessionNotFound"`；`payload.workspaceId` 是
   **workspace path**（agent 用 `resolveWorkspaceRefFromId` 解析），不是 host 的 project id。
   renderer 的 draft sessionId 应移到 `payload.sessionId`，agent 会沿用。
2. **sendText**：envelope `sessionId` 为真实会话 id。先用 `session/create` 建会话再发
   `sendText` 会 `FOREIGN KEY constraint failed`；改用 v4 `createSession` 后正常。
3. **订阅**：会话 topic `conversation/<sessionId>`；会话索引 topic
   `sessions-index/<workspacePath>`；两者都调用 `v4/conversation/subscribe`，
   参数 `{topic, connectionId, clientMode:"desktop-continuous", workspace, historyFirst:true}`。
4. **帧**：统一为 `v4/conversation/frame` 通知，`params` 就是 renderer 可直接消费的
   wireVersion-3 envelope（snapshot/deltas），host 不需要重新组帧。
5. **commands query**：`v4/commands/query` 只接受 `{commands, clock?}`，
   带 `workspaceId`/`workspace` 会 Zod 报错。
6. **模型清单**：`session/create` + `persistence:"deferred"` +
   `titleGenerationEnabled:false` 拿 `settings.model`，再 `session/close`；
   deferred 会话不会进入 sessions-index，不会污染侧栏。
7. 原始 transcript 追加：`transcript6.jsonl`（v4 命令/帧）、`transcript7.jsonl`
   （sessions-index / deferred 模型探测）。
