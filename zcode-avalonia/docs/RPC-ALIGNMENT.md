# ZCode Domain RPC v1 — 双端契约（Phase 3.1 收口）

状态：**已收口**。单一事实源已收敛至 `zcode-avalonia/src/ZCode.Domain/Rpc/`
与 `zcode-avalonia/src/ZCode.Host/`（进程内纯 .NET 10 宿主）；本文件记录 Domain RPC v1 的
方法/事件契约与对齐说明。任何方法/事件/字段改动需同步更新 `ZCode.Domain`、`ZCode.Host` 与测试。

## 1. 传输与帧

`ZCode.App` 通过 `InProcessHostTransport` 直接调用进程内的 `InProcessHostDispatcher`
（`ZCode.Host`，纯 .NET 10），没有外部宿主子进程、没有 stdio 管道。帧仍然是 JSON-RPC 2.0
（`Utf8JsonWriter` 序列化，AOT 安全、无反射），因此协议形状与传输实现解耦。

| 项 | 行为 |
|---|---|
| 路由 | 客户端按 `method` 直接分派到 `InProcessHostDispatcher` 注册的处理器；同一个 `sessionId` 的写操作在传输层串行 FIFO |
| 编码 | UTF-8 JSON；单帧上限 1 MiB（请求与响应超限均返回 `-32602 frame.too_large`） |
| 日志 | 宿主日志经 `IRpcLogger` 输出；请求/响应帧本身不写 stdout |
| 事件 | `HostEventBus` 在进程内发布事件帧，本地 `RpcClient` 与远端请求共用同一订阅路径 |
| 关闭 | `host.shutdown` → `evt.host.shutdown` → `InProcessHostTransport.DisposeAsync`：所有 pending 以 `-32603 transport.closed` 失败，`Closed` 只触发一次；托管运行时会随会话回收的 `zcode-agent` 进程 |
| 请求 id | 客户端生成递增字符串；宿主原样回显 |
| 服务端请求 | 宿主 **不主动发 JSON-RPC request**；权限/AskUser 统一走「事件 + `interaction.resolve`」 |

## 2. 握手

```jsonc
→ host.hello {
    "protocol": "zcode.domain/1",
    "client": { "name": "ZCode.Avalonia", "version": "0.1.6" },
    "capabilities": ["session.frames.v3", "interaction.resolve.v1"]
  }
← { "protocol": "zcode.domain/1", "hostd": "4.0.0-dotnet", "pid": 1234,
    "agent": { "state": "cold", "pid": null, "workspaces": 0, "lastError": null },
    "limits": { "maxFrameBytes": 1048576, "ptyChunkBytes": 16384, "eventBuffer": 4096 },
    "capabilities": ["domain.rpc.v1", "session.frames.v3", "session.snapshot.resume",
                     "agent.multi_workspace", "agent.idle_reap", "host.metrics",
                     "pty.events", "fs.events"],
    "agentMode": "inproc", "idleTtlSecs": 300, "epoch": "h-1234-1798…" }
```

客户端校验 `protocol == "zcode.domain/1"`，否则 `-32001 protocol.mismatch` 中止。
`agent.state`：`cold|starting|ready|degraded|exited`；缺失按 cold/0 处理。`hostd` 字段保留
线名以兼容既有客户端解析，值为进程内宿主版本（`<ProductVersion>-dotnet`）。
不再有 `ZCODE_INPROC_DOMAINS` 域过滤：所有域一律在进程内处理。

## 3. 客户端调用的方法（canonical）

| 方法 | 请求字段 | 客户端使用的结果字段 |
|---|---|---|
| `host.hello` | `protocol, client{name,version}, capabilities[]` | `protocol, hostd, pid, agent{state,pid,rssMb,workspaces,lastError}, limits{…}, capabilities[], agentMode, idleTtlSecs, epoch` |
| `host.ping` | `{}` | `{pong, now, epoch}` |
| `host.shutdown` | `reason, deadlineMs` | `{ok:true}` |
| `host.metrics` | `{}` | `{hostd{pid,rssMb,privateMb,threads,uptimeMs}, agent{…}}` |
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
| `provider.*` | `list`/`save`/`delete`/`fetchModels`/`testModel`/`resolveModelConfig`/`refreshModelsCatalog` | 自定义 Provider 管理、`zcode-builtin.json` + `models.dev` 智能能力解析与目录刷新 |
| `usage.codingPlanQuota` | `{}` | 官方 OAuth 已登录时返回 BigModel / Z.AI Coding Plan 套餐档位、5h/周/月额度窗口与重置倒计时；未登录不发外网请求 |
| `setting.*` / `mcp.*` / `skills.*` / `memory.*` / `subagents.*` / `automation.*` / `offPeak.*` / `plugins.*` / `fs.*` | 见 `DomainProtocol.Methods` | 设置、扩展中心、自动化队列、记忆、子代理与文件树完整进程内 RPC |

#### 3.1 方法命名

客户端只发送 **canonical** 方法名（上表与 `DomainProtocol.Methods` 一致），宿主也只注册
canonical 名称；草案期的 Rust 别名（`rpc.*`、`taskGroup.*`、`session.messages/stop/rename`、
`skills.deleteSkill`、`subagents.createAgent/updateAgent/deleteAgent`）已在迁移收尾时移除，
未知方法统一返回 `-32601 method_not_found`。

## 4. 客户端消费的事件

| 事件 | 载荷 | 客户端处理 |
|---|---|---|
| `evt.agent.status` | `{state,pid?,rssMb?,workspaces,lastError?}` | 状态栏；`exited`/`cold` → 提示「已回收，发送会自动冷启动」；`ready` 且此前丢失 → 自动 `session.subscribe` + 重新拉首页 |
| `evt.session.frame` | 见 §4.1 | `snapshot` 重置窗口；`deltas` 逐 op 适配为「整行」+「增量」 |
| `evt.session.title` | `{sessionId,title}` | 更新标题（`session.set`/索引帧/`state.updated.meta.title` 都汇聚到这里） |
| `evt.session.index` | `{topic, frame, revision, upserted[], removed[]}`（宿主归一化） | 驱动项目树/任务列表增量刷新；`removed` 命中当前会话时提示已删除 |
| `evt.task.index` | `{revision, changedTaskIds[]}` | 侧栏 150ms 合并刷新（`TaskListViewModel.RefreshAsync` 原位对账） |
| `evt.interaction.requested` | `{interactionId, requestId, kind, sessionId?, toolName?, riskLevel?, payload, questions?}` | 进入弹窗队列 → 独立 Window → resolve/cancel |
| `evt.interaction.resolved` | `{interactionId, requestId, decision, optionId?, by}` | 更新状态栏 / 多窗口同步 |
| `evt.host.shutdown` | `{reason, deadlineMs}` | 禁用输入并提示（M3 记录） |
| `evt.pty.data` | `{ptyId, chunkSeq, data \| b64}` | `TerminalViewModel` 追加输出（上限 200k 字符） |
| `evt.pty.exit` | `{ptyId, code?, signal?}` | 终端标记退出；`pty.close` 也会收到 |
| `evt.fs.changed` | `{watchId, paths[], overflow}` | 文件抽屉/编辑状态刷新 |
| `evt.session.streamRecovery` | `{sessionId, status, attempt?, maxAttempts?, nextRetryDelayMs?, message?}` | 转录区顶部断流重连提示横幅，有新内容/轮次结束/快照刷新时自动清除 |
| `evt.session.turnMetrics` | `{sessionId, ttftMs?, tokensPerSec?, inputTokens?, outputTokens?, costUsd?}` | 状态栏与回复脚注实时指标 |
| `evt.session.contextComposition` | `{sessionId, totalTokens, limitTokens, buckets[]}` | 上下文占比环与洞察面板 |

### 4.1 `evt.session.frame` 载荷（`V4ProtocolTranslator` 已把 v4 帧拍平）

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
| `row.removed` | `fromRowId` / `rowId` | `SessionService` 清理行缓存并驱动 `TranscriptDocument.RemoveFromRowId` 截断后续行（含尾部临时行） |

行 → 领域角色映射：`userInput`=user/text；`assistantText`=assistant/text；`reasoning`=assistant/reasoning；
`toolCall`=tool/toolCall（`partId = toolCallId`）；`artifact`=assistant/artifact；`subagent`=tool/subagent；
`turnHeader`/`timelineMarker`/`hookInvocation` 不渲染。`partId = entityId ?? toolCallId ?? "row-<rowId>"`。

### 4.2 分页语义（已与 `SessionViewModel` 滑窗对齐）

- 首屏：`session.rowsRange {sessionId, beforeRowId: null, limit: 200}` → 尾页。
- 向上翻页：`beforeRowId = 当前窗口首行的绝对 rowId`（`WindowStart`），`limit = 200`。
- `rowsRange.start` = 本页第一条**可渲染**行的 `rowId`；`count` = 本页 `items` 数；
  `totalRows` = 最后一行 `rowId + 1`（单调，不因流式追加回退）。
- 客户端常驻上限 300 行，靠 `partId` 去重 + `TranscriptDocument` 裁剪；宿主侧 `limit` 上限同为 300。
- `session.send.userPartId` 来自 agent 的 `messageId`；缺失时回退 `turnId`。下一次
  `session.rowsRange` 返回同一 `partId` 时不会重复（`TranscriptDocument.UpsertRow` 按 `partId` 幂等）。

### 4.3 `interaction.resolve` 语义

- 权限/计划批准：`{interactionId, answer:{optionId:"allow_once"|"allow_session"|"deny"}}`。
- AskUser 多问题：`{interactionId, answer:{action:"accept", content:{questionId: "答案"}}}`；
  取消/拒绝：`{action:"decline"|"cancel"}`。
- 弹窗被关闭：客户端发 `interaction.cancel{interactionId}`，宿主以 `action:"cancel"` 收尾。
- 宿主对同一 `interactionId` 的重复 agent 请求只发一次事件；客户端也按 id 去重。

## 5. 错误码（客户端分支依赖）

`-32010 agent.unavailable`（`data.code = agent.starting|agent.start_failed|agent.unavailable`，
`retryable=true`）、`-32011 agent.rejected`（`data.code = guard.runtimeInitializing` 等瞬时码时
`retryable=true`，宿主内部最多重试 30 s）、`-32020 storage.error`、`-32030 auth.error`、
`-32601 method_not_found`、`-32602 invalid_params`。

## 6. 联调与验收

真实双进程闭环（`ZCode.App` AOT + 进程内 `ZCode.Host` ↔ 真实 `zcode-agent` ↔ 本地 mock provider）
的脚本与断言在 `zcode-avalonia/tools/e2e/`：

```bash
cd zcode-avalonia/tools/e2e
node run-e2e.mjs                # NativeAOT ZCode.App + agent 全链路；--skip-app 只跑协议部分
```

- 隔离：`HOME=/tmp/zcode-avalonia-e2e-home`，不继承 `ZCODE_*`，结束时校验 0 孤儿进程。
- 性能基线：`node perf-baseline.mjs` 通过 `ZCODE_AGENT_ENTRY`、`ZCODE_AGENT_MODE`、
  `ZCODE_IDLE_TTL_SECS` 驱动单/多工作区场景的进程树采样。
- mock provider：`tools/e2e/mock-provider.mjs`（OpenAI `chat/completions` SSE，纯本地）。
- 个人 provider 配置写入 `<HOME>/.zcode/v2/provider_config.json`；`modelConfigRules` 必须同时
  含 `providerModelRules` 与 `manualProviderModelRules`（缺一个整份配置会被 agent 拒绝）。

## 7. 客户端离线路径（不变）

- `ZCODE_MOCK=1`：`MockHostTransport` 现在与真实 agent 一样发 v4 快照/操作序列，UI 走同一条适配路径。
- `ZCODE_REPLAY=<file.ndjson>`：回放真实帧；`Fixtures/session-stream.ndjson` 已换成 v4 形状。
- `ZCODE_AGENT_ENTRY`：覆盖 `zcode-agent` 可执行文件/入口路径（默认自动发现），协议层无需改动。
