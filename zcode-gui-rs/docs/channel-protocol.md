# ZCode Renderer ↔ Shell RPC Protocol (reverse-engineered, verified)

> Source: ZCode 3.18.2 desktop bundle (`out/renderer/assets/subagentsStore-CEy6vPeN.js`,
> `index-pAyOaFrs.js`, confirmed symmetric implementation in Electron `out/main` and `out/host`).
> This is the VSCode-style `ChannelClient`/`ChannelServer` RPC used over the MessagePort
> that the shell hands to the renderer.

## 1. Topology

```
┌─ renderer (React) ──────────────────────────────┐
│ window.zcode.*            (shell OS bridge)     │
│      ▲                                          │
│      │ window postMessage / MessagePort         │
│      ▼                                          │
│ ChannelClient ──[binary frames]──▶ ChannelServer│  (shell: Electron main; future: Rust shim)
│      services: 61 *Service objects              │
└─────────────────────────────────────────────────┘
```

Port delivery (verified from renderer `index-pAyOaFrs.js`):

1. Shell → renderer `window.postMessage({type:"zcode:database-startup-state", state:{...}}, '*')`
   until `state.phase === "ready"` (renderer's `J.acceptState`).
2. Shell → renderer `window.postMessage({type:"zcode:service-port", databaseStartupId}, [port])`
   with a **MessagePort** as `event.ports[0]`.
3. Renderer `ChannelClient` waits for the server's `{type:200}` Initialize frame, then goes Idle.
   (Electron `ChannelServer` sends `{type:200}` on construction unless `deferInit`; host
   uses `ready()` to send it explicitly.)
4. Optional scoped ports: `{type:"zcode:scoped-service-port", attachmentId, sessionId, ...}, [port]`
   + renderer replies `{type:"zcode:scoped-service-port-ready", attachmentId, sessionId}`.
   Also `zcode:source-settings-service-port` (sourceServerId/attachmentId variants).

## 2. Wire format

Messages are `Uint8Array` buffers posted via `port.postMessage(buf.buffer)` (raw ArrayBuffer,
no transfer list needed). Flow control out-of-band: `{__zcodeRpcControl:"connection-flow-v1", state:"saturated"|"drained"}`.

Encoding (one writer/reader pair, `E`/`ge`):

```
Value → bytes:
  undefined : 0x00
  string    : 0x01, varint(len), UTF-8 bytes
  Uint8Array: 0x02, varint(len), raw bytes
  VSBuffer  : 0x03, varint(len), raw bytes
  Array     : 0x04, varint(count), count values
  int32     : 0x06, varint(value)
  other     : 0x05, varint(len), JSON.stringify(value) UTF-8     // object
```

varint = LEB128 unsigned (7 bits per byte, MSB=continue).

## 3. Message frames

Request (client → server):

| type | frame |
|---|---|
| 100 Promise | `[100, requestId, channelName, methodName, arg]` |
| 101 PromiseCancel | `[101, requestId]` (arg: undefined) |
| 102 EventListen | `[102, requestId, channelName, eventName, arg]` |
| 103 EventDispose | `[103, requestId]` |

Response (server → client):

| type | frame |
|---|---|
| 200 Initialize | `[200]` — server → client once; client goes Idle |
| 201 PromiseSuccess | `[201, requestId, result]` |
| 202 PromiseError | `[202, requestId, {message, name, stack?, code?, kind?, status?, retryAfterMs?, data?, detail?, details?, taskId?, traceId?, retryable?, profileId?}]` |
| 203 PromiseErrorObj | `[203, requestId, errorObj]` |
| 204 EventFire | `[204, requestId, data]` |
| 205 EventError | `[205, requestId, {message, name, stack?}]` |

Notes:
- `requestId` starts at 0, increments per request (shared counter for both Promise and EventListen).
- Cancellation of a promise = send 101; disposal of an event subscription = send 103.
- The server also receives the symmetric frames from a client (host↔daemon peer calls use
  `St.toService(...)` proxies over the same channel in reverse).

## 4. Channels (service names)

Renderer consumes 61 services (proxy objects; each `name` below is the `channelName`):

fileService, mediaPreviewService, gitService, gitCheckpointService, systemService,
terminalService, settingService, onboardingRecordService, credentialService, broadcastService,
zcodeTaskService, windowControllerService, zcodeAgentService, zcodeSessionService,
taskGroupService, projectService, managedWorktreeService, remoteProjectService,
cuaPermissionService, conversationShareService, botsService, fileWatcherService, oauthService,
providerSettingsService, modelSelectionService, providerProvisioningTargetService,
sourceServerWorkspaceService, sourceServerManagementService, deviceSyncStateService,
providerProvisioningStatusService, extensionsService, extensionViewsService, extensionGrantsService,
voiceInputService, usageStatsService, codingPlanSubscriptionService, clientConfigService,
clientScenesService, cloudContentService, marketingTouchService, offPeakTaskService,
highspeedCardService, skillsService, skillSyncService, mcpSyncService, genUiService,
pluginUiBridgeService, pluginUiSamplingService, pluginUiAppToolsService, pluginSyncService,
userConfigSyncService, pluginsService, pluginManagementService, subagentsService, commandsService,
hooksService, memoryService, outputStyleService, settingsSyncService, feedbackService,
promptAttachmentTransferService

## 5. Shell bridge (`window.zcode`, 146 methods)

Renderer touches `window.zcode.<method>` 142 distinct methods. Event listeners follow
`onXxx(cb)` returning an unsubscribe function (usually `() => {}`). All invocables are async
(unless noted). Feature-detection is pervasive (`window.zcode.foo?.(...) ?? fallback`), so a
shim can omit groups and the UI degrades gracefully.

Groups (from `tools/zcode-api-keys.json`):
- remote/webRemoteControl: connectRemote, cancelPendingRemoteConnection,
  bindRemoteWorkspaceSessionContext, disposeRemoteSession, onRemoteConnectionLog,
  onRemoteSessionClosed, onRemoteSessionReconnected, startWebRemoteControl,
  stopWebRemoteControl, getWebRemoteControlStatus, onWebRemoteControlStatusChanged,
  syncWebRemoteControlWorkspaces, onWebRemoteControlReconnectWorkspace,
  onWebRemoteControlRendererAction, notifyWebRemoteControlAuthStateChanged, requestSourceSettingsAttachment
- container/dev env: isDockerAvailable, listWSLDistros, listDockerContainers, listSSHConfigAliases
- MCP: loadMcpFromUserDirectory, saveMcpToUserDirectory, migrateLegacyCommonMcp
- file dialogs / open: selectDirectory, selectDirectories, selectFile, selectFiles, saveFile,
  openExternal, openExternalFile, openInFileManager, openInEditor, getInstalledEditors,
  getFileApplications, openFileWithApplication, getApplicationIcon, canOpenCommunity,
  printPageToPdf, getPathForFile, createTempTextAttachment, materializeWorkflowArtifactFile
- microphone: ensureMicrophoneAccess, resetMicrophoneAccess, openMicrophoneSettings
- embedded browser / browser views: captureBrowserGuestPage, onBrowserView* (8 listeners),
  browserView* (10 actions), onOpenBrowserUrl, embedded browser site permissions (get/set/clear/reset,
  onEmbeddedBrowserPermissionPrompt, resolveEmbeddedBrowserPermissionPrompt), clearEmbeddedBrowserData, importChromeBrowserData
- window/desktop chrome: getCloseToTrayCapability, getDesktopWindowChromeState,
  onDesktopWindowChromeStateChanged, getDesktopZoomLevel, onDesktopZoomLevelChanged,
  setTitleBarTheme, getWindowControlsOverlayMetrics, onWindowControlsOverlayChanged,
  onWindowFullscreenChanged, getDesktopSessionActivity, getDesktopWindowChromeState, executeDesktopCommand,
  sendAppControlNavigation, onAppControlNavigationMessage, captureWindowScreenshot
- navigation/tabs: syncWindowTabs, onFocusTab, onNewTab, onNewTask, onOpenWorkspace,
  onOpenWorkspacePath, onCloseActiveContextRequest, activateOrSetWorkspace, openWorkspace-related
- notifications: showTaskNotification, showExtensionNotification, onExtensionNotificationClick,
  onTaskNotificationClick, syncWindowUnreadCount
- updates: getUpdateState, onUpdateReady, onUpdateCheckResult, onUpdateStateChanged,
  downloadUpdate, cancelUpdateDownload, openUpdateStatusWindow, getAutoUpdatePreferences,
  setAutoDownloadAndInstallUpdates, skipUpdateVersion, quitAndInstallUpdate,
  onPostUpdateReleaseNotes, acknowledgePostUpdateReleaseNotes
- telemetry: reportTelemetryEvent, reportArmsCustomEvent, reportLocalTtftBatch,
  syncTelemetryContext, getRendererActionTraceConfig, onRendererActionTraceConfigChanged,
  reportRendererActionTraceBatch, reportRendererHeapSample, getZCodeStdioTapDevState
- oauth/payment/share: registerOAuthState, onOAuthCallback, onPaymentCallback, onShareImport
- misc/system: getSystemLocale, setApplicationLocale, onApplicationLocaleChanged,
  onSettingsChanged, syncAppSettings, syncActiveTaskSession, setShortcutRecordingActive,
  exportLogs, notifyRendererReady, log

Globals also injected by preload: `__ZCODE_DEVICE_ID__` (string), and in E2E mode
`__zcodeFinalArmsCustomEventsE2E`.

## 6. Daemon discovery (for the shell side)

- `%USERPROFILE%\.zcode\server\run\status.json` → `{pid, port, host:"127.0.0.1", state:"ready", ...}`
- `%USERPROFILE%\.zcode\server\run\ingress-token` → Bearer token
- HTTP endpoints: `GET /api/server-info`, `WS /ws`, `WS /ws/host`, `POST /api/rpc-host-capability`
- Authorization: `Authorization: Bearer <ingress-token>` header (401 otherwise)
- host↔daemon RPC method URIs: `v2/*`, `v4/*` (65 methods extracted; see protocol-methods.json)

## 7. Minimal viable shim checklist

To make the renderer boot in a browser/Tauri webview without Electron, a shim must:

1. Expose `window.zcode` with the 146 methods (stubs OK; no-op listeners must return `() => {}`).
2. Expose `window.__ZCODE_DEVICE_ID__` (any stable string).
3. Provide a `MessagePort` implementing the §2/§3 binary protocol, delivered via:
   - `window.postMessage({type:"zcode:database-startup-state", state:{startupId, phase:"ready", sequence:1}}, '*')`
   - `window.postMessage({type:"zcode:service-port", databaseStartupId:<same>}, '*', [port])`
   (in a plain browser, `MessageChannel` ports work; `postMessage(targetOrigin, [transfer])`
   with MessagePort transfer is supported).
4. Implement the ChannelServer side for the channels the boot path touches:
   settingService, systemService, projectService, zcodeTaskService, zcodeAgentService,
   zcodeSessionService, windowControllerService, broadcastService, clientConfigService …
   (unknown/missing methods should respond with a 202 PromiseError, not hang).
5. The heavy lifting (sessions, streaming, permissions) is backed by the daemon WS
   (`/ws`, v2/v4 methods, Bearer ingress-token).
