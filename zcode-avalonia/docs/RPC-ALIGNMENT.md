# ZCode Domain RPC v1 — 双端契约（Phase 3.1 收口）

状态：**已收口**。单一事实源是 `zcode-gui-rs/crates/zcode-rpc/src/lib.rs`
（`zcode_rpc::methods` / `zcode_rpc::events` / 载荷结构体）；本文件是 C# 客户端与
`zcode-hostd` 的对齐说明与联调记录，不替代 Rust 定义。任何方法/事件/字段改动先改
`zcode-rpc`，再同步两边实现与测试。

## 1. 传输与帧

| 项 | 行为 |
|---|---|
| 编码 | UTF-8 NDJSON，`\n` 分隔；单帧上限 1 MiB（超限 `-32602 frame.too_large` 语义按宿主实现） |
| stdout | **只解析 JSON-RPC**；非 JSON 行记 warning 并跳过（hostd 侧已保证 agent 日志走 stderr） |
| stderr | 转日志通道（`IRpcLogger`，默认 stderr）；保留尾部 64 行用于关闭原因 |
| 关闭 | stdout EOF / 进程退出 / `Dispose` → 所有 pending 以 `-32603 transport.closed` 失败，`Closed` 只触发一次 |
| 退出 | 客户端先发 `host.shutdown`（3 s 超时）→ 关闭 stdin → hostd 3 s 宽限 → 进程树强杀 |
| 请求 id | 客户端生成递增字符串；hostd 原样回显 |
| 服务端请求 | hostd **不主动发 JSON-RPC request**；权限/AskUser 统一走「事件 + `interaction.resolve`」 |

## 2. 握手

```jsonc
→ host.hello {
    "protocol": "zcode.domain/1",
    "client": { "name": "ZCode.Avalonia", "version": "0.1.0" },
    "capabilities": ["session.frames.v3", "interaction.resolve.v1"]
  }
← { "protocol": "zcode.domain/1", "hostd": "0.1.0", "pid": 1234,
    "agent": { "state": "cold", "pid": null, "workspaces": 0, "lastError": null },
    "limits": { "maxFrameBytes": 1048576, "ptyChunkBytes": 16384, "eventBuffer": 4096 },
    "capabilities": ["domain.rpc.v1", "session.frames.v3", "session.snapshot.resume",
                     "agent.multi_workspace", "agent.idle_reap", "host.metrics",
                     "pty.events", "fs.events"],
    "agentMode": "shared", "idleTtlSecs": 600, "epoch": "h-1234-1798…" }
```

客户端校验 `protocol == "zcode.domain/1"`，否则 `-32001 protocol.mismatch` 中止。
`agent.state`：`cold|starting|ready|degraded|exited`；缺失按 cold/0 处理。

## 3. 客户端调用的方法（canonical）

| 方法 | 请求字段 | 客户端使用的结果字段 |
|---|---|---|
| `host.hello` | `protocol, client{name,version}, capabilities[]` | `protocol, hostd, pid, agent{state,pid,rssMb,workspaces,lastError}, limits{…}, capabilities[]` |
| `host.ping` | `{}` | `{pong, now, epoch}` |
| `host.shutdown` | `reason, deadlineMs` | `{ok:true}` |
| `host.metrics` | `{}` | `{hostd{pid,rssMb,threads,uptimeMs}, agent{…}}` |
| `project.list` | `includeDeleted?` | `projects[]{id,name,roots[],primaryRoot,updatedAt,archived,position,pinned}`, `revision` |
| `project.tree` | `projectId?`, `includeDeleted?` | `projects[]`, `tasks[]`, `revision` |
| `task.list` | `projectId?`, `cursor?`, `limit` (≤200) | `items[]{taskId,projectId,title,phase,lastOutcome,updatedAt,pinned,archived}`, `nextCursor`, `revision` |
| `session.create` | `projectId?`/`workspacePath?`, `title?`, `mode?`, `draftSessionId?` | `sessionId, workspacePath, model, mode, title?` |
| `session.rowsRange` | `sessionId`, `beforeRowId?`（null=尾页）, `limit` (1…300) | `items[]{partId,role,kind,text,createdAt(ms),toolName,status}`, `rowsRange{start,count}`, `totalRows`, `hasMoreBefore`, `atSeq`, `atLogEpoch` |
| `session.send` | `sessionId, text, clientId:"ui-1", attachments[]` | `sessionId, turnId, accepted, userPartId?` |
| `session.interrupt` | `sessionId, reason?`, `expectedForegroundExecutionId?` | `{sessionId, stopped}` |
| `session.set` | `sessionId` + (`title?` \| `providerId+modelId+thoughtLevel?` \| `mode?`) | `{sessionId, title?, ack}` |
| `session.subscribe` | `sessionId`（或 `topic`）, `visibility:"foreground"\|"background"` | `subscriptionId, mode, logEpoch, topic` |
| `session.unsubscribe` | `sessionId` / `subscriptionId` | `{unsubscribed, topic?}` |
| `interaction.resolve` | `interactionId, answer{optionId\|freeText\|action\|content}` | `{interactionId, accepted, decision}` |
| `interaction.cancel` | `interactionId, reason?` | `{interactionId, accepted, decision:"cancel"}` |
| `model.list` | `sessionId?` | `providerSettings{providers[],effectiveSelection,preferredSelection}`, `view`, `revision` |
| `model.view` | `selection?` | `providers[]`, `effectiveSelection` |
| `model.select` | `providerId, modelId, sessionId`（**必填**）, `thoughtLevel?` | `{sessionId, ack}` |
| `auth.status` | `provider?` | `signedIn, account?, provider?, expiresAt?, providers[]` |
| `auth.start` | `provider` | `flowId, verificationUrl?, expiresAt`, `authorizeUrl/state` |
| `auth.poll` | `flowId` | `state, account?, error?` |
| `auth.cancel` | `flowId?` | `{cancelled:true}` |
| `auth.logout` | `provider?` | `{ok:true}` |
| `auth.callback` | `state, code?, flowId?` | `{attributed, state, flowState, account?}`（`zcode://oauth/callback` 转发） |
| `git.status` / `git.changes` | `workspacePath?`/`projectId?` | `status{...}, changes[], revision`；一次拿到全部分区 |
| `git.diff` | `path`, `staged?` | `{path, availability(patch/binary/truncated/…), patch?, summary?, truncated}` |
| `git.stage` / `git.unstage` / `git.discard` | `paths[]`, `staged?` | `{ok, revision}` |
| `git.commit` | `message, paths[]?, stagedOnly?` | `{commitHash, status, message}` |
| `git.branches` | — | `{headRefType, currentBranchName?, branches[]}` |
| `git.generateCommitMessage` | `includeUnstaged?`, `locale?` | `{message, providerId, model}`（复用 agent 生成，host 侧校验 Conventional Commit） |
| `worktree.list` | `workspacePath?` | `{sourceRoot?, worktrees[]}` |
| `worktree.create` | `sourcePath?`, `startRef?`, `carryChanges?` | `{ok, worktree?, cwd?, error?}` |
| `worktree.remove` | `path, force?` | `{ok, error?}`（dirty/in-use 由 host 复检） |
| `pty.open` | `cwd?`, `cols`, `rows` | `{ptyId, shell, cols, rows, cwd}` |
| `pty.write` | `ptyId, data` | `{ok, bytes}` |
| `pty.resize` | `ptyId, cols, rows` | `{ok, cols, rows}` |
| `pty.close` | `ptyId` | `{ok, closed}`（未知 id → `-32060 pty.not-found`） |

不在 M4 范围（hostd 已声明但客户端未调用）：`task.get/meta/move/archive/delete`、
`task.group.*`、`project.create/update/delete/reorder/measure`、`session.list/close/resync`、
`fs.*`、`attachment.*`。

### 3.1 兼容别名（hostd 保留，客户端不再发送）

| 旧名 | 归档到 | 说明 |
|---|---|---|
| `rpc.hello/ping/shutdown/metrics` | `host.*` | 草案期命名 |
| `session.messages` | `session.rowsRange` | 旧的 `rowsRange{start,count}` 参数会被翻译成 `beforeRowId` |
| `session.stop` | `session.interrupt` | — |
| `session.rename` | `session.set`（`title`） | — |
| `task.groups` / `taskGroup.list|save|move` | `task.group.list|save` / `task.move` | — |

## 4. 客户端消费的事件

| 事件 | 载荷 | 客户端处理 |
|---|---|---|
| `evt.agent.status` | `{state,pid?,rssMb?,workspaces,lastError?}` | 状态栏；`exited`/`cold` → 提示「已回收，发送会自动冷启动」；`ready` 且此前丢失 → 自动 `session.subscribe` + 重新拉首页 |
| `evt.session.frame` | 见 §4.1 | `snapshot` 重置窗口；`deltas` 逐 op 适配为「整行」+「增量」 |
| `evt.session.title` | `{sessionId,title}` | 更新标题（`session.set`/索引帧/`state.updated.meta.title` 都汇聚到这里） |
| `evt.session.index` | `{topic, frame, revision, upserted[], removed[]}`（hostd 归一化） | 驱动项目树/任务列表增量刷新；`removed` 命中当前会话时提示已删除 |
| `evt.task.index` | `{revision, changedTaskIds[]}` | 侧栏 150ms 合并刷新（`TaskListViewModel.RefreshAsync` 原位对账） |
| `evt.interaction.requested` | `{interactionId, requestId, kind, sessionId?, toolName?, riskLevel?, payload, questions?}` | 进入弹窗队列 → 独立 Window → resolve/cancel |
| `evt.interaction.resolved` | `{interactionId, requestId, decision, optionId?, by}` | 更新状态栏 / 多窗口同步 |
| `evt.host.shutdown` | `{reason, deadlineMs}` | 禁用输入并提示（M3 记录） |
| `evt.pty.data` | `{ptyId, chunkSeq, data \| b64}` | `TerminalViewModel` 追加输出（上限 200k 字符） |
| `evt.pty.exit` | `{ptyId, code?, signal?}` | 终端标记退出；`pty.close` 也会收到 |
| `evt.fs.changed` | `{watchId, paths[], overflow}` | M4 未接入 UI（hostd 已声明） |

### 4.1 `evt.session.frame` 载荷（hostd 已把 v4 帧拍平）

```jsonc
{ "v": 1, "epoch": "h-1234-1", "seq": 42,
  "topic": "conversation/sess_x",
  "subscriptionId": "sub-my01-1",
  "fromSeq": 41, "toSeq": 42,
  "payload": { "kind": "deltas", "wireVersion": 3, "deltas": [ … ] } }
```

`payload.kind = "snapshot"`：

```jsonc
"payload": { "kind": "snapshot", "wireVersion": 3,
  "snapshot": {
    "sessionId": "sess_x", "logEpoch": "my01…", "seq": 0, "revision": 1,
    "rows": { "firstRowId": 0, "totalCount": 4, "window": [ /* v4 rows */ ] },
    "meta": { "title": "…" }, "config": { "provider": "e2e-mock", "model": "mock-model", "mode": "build" },
    "control": { "phase": "ready", "stopState": "idle" } } }
```

`payload.kind = "deltas"` 是 **v4 操作序列**（不是简化的 `part.delta`）：

| op | 关键字段 | 客户端适配 |
|---|---|---|
| `row.appended` / `row.upserted` | `row{rowId,kind,entityId,turnId,createdAt(ms),text,state,toolName,status,inputText,…}` | → `TranscriptRow`（整行状态，文本权威，不累加） |
| `row.delta` | `rowId, path:"text"\|"inputText"\|"output.text"\|"summaryText", append` | `path=="text"` → `part.delta` 增量 |
| `state.updated` | `patch.control.phase` / `patch.meta.title` / `patch.config` | `phase=="running"` → turn start；终态（`completedSuccess`/`completedInterrupted`/`failed`）→ turn end；标题 → `evt.session.title` |
| `row.removed` | `rowId` | 记录（M3 不驱动 UI） |

行 → 领域角色映射：`userInput`=user/text；`assistantText`=assistant/text；`reasoning`=assistant/reasoning；
`toolCall`=tool/toolCall（`partId = toolCallId`）；`artifact`=assistant/artifact；`subagent`=tool/subagent；
`turnHeader`/`timelineMarker`/`hookInvocation` 不渲染。`partId = entityId ?? toolCallId ?? "row-<rowId>"`。

### 4.2 分页语义（已与 `SessionViewModel` 滑窗对齐）

- 首屏：`session.rowsRange {sessionId, beforeRowId: null, limit: 200}` → 尾页。
- 向上翻页：`beforeRowId = 当前窗口首行的绝对 rowId`（`WindowStart`），`limit = 200`。
- `rowsRange.start` = 本页第一条**可渲染**行的 `rowId`；`count` = 本页 `items` 数；
  `totalRows` = 最后一行 `rowId + 1`（单调，不因流式追加回退）。
- 客户端常驻上限 300 行，靠 `partId` 去重 + `TranscriptDocument` 裁剪；hostd 侧 `limit` 上限同为 300。
- `session.send.userPartId` 来自 agent 的 `messageId`；缺失时回退 `turnId`。下一次
  `session.rowsRange` 返回同一 `partId` 时不会重复（`TranscriptDocument.UpsertRow` 按 `partId` 幂等）。

### 4.3 `interaction.resolve` 语义

- 权限/计划批准：`{interactionId, answer:{optionId:"allow_once"|"allow_session"|"deny"}}`。
- AskUser 多问题：`{interactionId, answer:{action:"accept", content:{questionId: "答案"}}}`；
  取消/拒绝：`{action:"decline"|"cancel"}`。
- 弹窗被关闭：客户端发 `interaction.cancel{interactionId}`，hostd 以 `action:"cancel"` 收尾。
- hostd 对同一 `interactionId` 的重复 agent 请求只发一次事件；客户端也按 id 去重。

## 5. 错误码（客户端分支依赖）

`-32010 agent.unavailable`（`data.code = agent.starting|agent.start_failed|agent.unavailable`，
`retryable=true`）、`-32011 agent.rejected`（`data.code = guard.runtimeInitializing` 等瞬时码时
`retryable=true`，hostd 内部最多重试 30 s）、`-32020 storage.error`、`-32030 auth.error`、
`-32601 method_not_found`、`-32602 invalid_params`。

## 6. 联调与验收

真实三进程闭环（`ZCode.App` AOT ↔ `zcode-hostd` ↔ 真实 `zcode-agent` ↔ 本地 mock provider）
的脚本与断言在 `zcode-avalonia/tools/e2e/`：

```bash
cd zcode-avalonia/tools/e2e
node run-e2e.mjs --skip-app     # hostd + agent 全链路（22 项断言）
node run-e2e.mjs                # 另加 NativeAOT ZCode.App 的 UI 闭环
```

- 隔离：`HOME=/tmp/zcode-avalonia-e2e-home`，不继承 `ZCODE_*`，结束时校验 0 孤儿进程。
- mock provider：`tools/e2e/mock-provider.mjs`（OpenAI `chat/completions` SSE，纯本地）。
- 个人 provider 配置写入 `<HOME>/.zcode/v2/provider_config.json`；`modelConfigRules` 必须同时
  含 `providerModelRules` 与 `manualProviderModelRules`（缺一个整份配置会被 agent 拒绝）。
- 阶段 A 的实测结论见 `zcode-gui-rs/docs/avalonia-hostd-architecture.md` §11。

## 7. 客户端离线路径（不变）

- `ZCODE_MOCK=1`：`MockHostTransport` 现在与真实 agent 一样发 v4 快照/操作序列，UI 走同一条适配路径。
- `ZCODE_REPLAY=<file.ndjson>`：回放真实帧；`Fixtures/session-stream.ndjson` 已换成 v4 形状。
- `ZCODE_HOSTD_PATH` / `ZCODE_HOSTD_ARGS` / `ZCODE_AGENT_ENTRY`：切换到真链路，协议层无需改动。
