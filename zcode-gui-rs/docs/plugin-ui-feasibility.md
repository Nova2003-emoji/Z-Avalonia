# 插件 UI（MCP Apps 沙箱）可行性评估

日期：2026-11-30（对应版本 0.4.12）
结论：**本仓库当前架构下不可落地，继续标记为外部依赖 / 不可实现项**。Tauri 壳保留
`settings.plugins.store.ui.unsupported` 的降级提示，不加载插件页面。

## 1. 官方插件 UI 的组成

官方 renderer 已经带有完整的插件 UI 状态机（`packages/ui/src/plugin-ui`），但它只负责
“宿主侧协议与 UI”，真正的页面沙箱由 Electron 桌面层提供，分为三层：

| 层 | 官方实现 | 关键依赖 |
| --- | --- | --- |
| 宿主 renderer | `pluginUiPagePlane.ts` 在 DOM 中创建 `<webview src=shellUrl partition=...>`，监听 `dom-ready` / `did-frame-finish-load` / `did-start-navigation` / `render-process-gone` | Electron `webviewTag`、partition、guest 事件 |
| 可信 relay shell | `packages/desktop/src/renderer/src/plugin-sandbox/main.ts` 加载 `zcode-sandbox://shell-<id>`，再在其中创建插件的 `<iframe sandbox="allow-scripts allow-same-origin ...">` | 独立且稳定的 sandbox origin、CSP、MessagePort |
| Electron Main | `packages/desktop/src/main/pluginSandbox/*`（约 2.1k 行） | `<webview>` guest、`will-attach-webview` 校验、`persist:plugin-sandbox-v2-<hash>` 分区、preload、权限闸门、截图/执行控制 |

宿主 renderer 只消费 `IPlatformService.pluginSandbox`（`packages/shared/src/mcp-apps/contract.ts`
第 187 行起）；该端口要求 `getOwnerWebContentsId()`、`onPorts()`、`disposeSandbox()`、
`consumeUserGesture()`、`copyImage()` 等只有 Electron Main/preload 才能提供的能力。

## 2. Tauri 2 壳缺什么

1. **没有 `<webview>` 元素**：`pluginUiPagePlane.ts:265` 硬编码
   `document.createElement("webview")`；Tauri/WebView2 不会把未知元素实例化为 guest，
   页面不会加载，也没有 `dom-ready` 等事件。
2. **没有 owner webContents / will-attach 校验**：官方 Main 用
   `ownerWebContentsId` 绑定宿主窗口，在 `will-attach-webview` 校验 owner、partition 和句柄；
   Tauri 没有等价的所有者模型。
3. **没有 per-guest partition / 稳定 origin**：官方每个 appIdentity 使用
   `persist:plugin-sandbox-v2-<hash>`，shell 与插件是不同的稳定 origin。Tauri 子 webview
   共享 `tauri.localhost`，无法提供逐实例来源隔离与持久存储分区。
4. **没有 guest preload / MessagePort 转交**：官方 preload 安装受限的原子移动适配并把
   JSON-RPC MessagePort 经 `window.postMessage` transfer 给宿主；Tauri 的初始化脚本注入在
   每个 webview 都可用，且无法按 guest 关闭 IPC。
5. **安全模型相反**：当前主 webview 配置为 `csp: null` + `withGlobalTauri: true`
   （`src-tauri/tauri.conf.json`），任何同源页面都能触达 `__TAURI_INTERNALS__` 与命令。
   把不可信插件 HTML 放进这样的 webview 会直接暴露 host IPC，比官方的
   `contextIsolation/sandbox/webSecurity` guest 危险得多。
6. **宿主侧的 port 缺失**：`shell/browser-shim/zcode-shim.js` 没有
   `window.zcodePluginSandbox`，因此 `createDesktopPluginSandboxPlatform()` 返回 `undefined`，
   renderer 主动回退到“不支持插件 UI”。这不是缺一个 RPC，而是缺整个 sandbox 宿主。

## 3. 如果要在本仓库实现，需要做什么

最小可行方案也必须同时完成：

- 新写一个 Tauri sandbox host：逐实例独立来源（本地 HTTP/custom protocol）、CSP、无 Tauri IPC
  的页面运行环境、生命周期与容量回收；
- 改写宿主 renderer 的 `pluginUiPagePlane`（`<webview>` → 可用的隔离容器）以及对应事件模型；
- 在 Rust/stdin 协议层实现 `PluginSandboxPlatformPort` 的 `onPorts`/dispose/gesture/capture，
  并与 agent 的 `plugin-ui-bridge` 结果对接；
- 权限闸门（camera/microphone/geolocation/clipboard）、截图、后台执行控制、存储清理；
- 完整的安全评审与恶意页面回归。官方仅 Main 侧就约 2.1k 行，另有 renderer relay/preload。

这已经是一个独立的 sandbox 宿主项目，而不是对现有 Tauri 壳的小补丁；在缺少
Electron `webviewTag`/partition/will-attach 原语的前提下，贸然用同源 iframe 或子 webview
实现会引入 host IPC 暴露风险。

## 4. 结论与后续

- 维持现状：插件市场/安装/启停/技能可用；打开插件 UI 明确提示
  `settings.plugins.store.ui.unsupported`。
- STATUS 第六节 #5 继续锁定为外部依赖；#12 的“插件 UI 实机用例”因此不可执行，不再作为
  本仓库可补齐项。
- 若未来要做，建议单独设计并评审 sandbox 宿主（或采用 Electron sidecar 仅承载插件 UI），
  不应直接在现有 Tauri 主 webview 中加载插件文档。

## 5. 证据索引

- `packages/ui/src/plugin-ui/adapters/pluginUiPagePlane.ts:265-283`
- `packages/ui/src/plugin-ui/adapters/pluginUiManagedPage.ts:1-40`
- `packages/desktop/src/renderer/src/plugin-sandbox/main.ts:25-45`
- `packages/desktop/src/main/pluginSandbox/CONTRACT.md`
- `packages/shared/src/mcp-apps/contract.ts:187-230`
- `zcode-gui-rs/shell/browser-shim/zcode-shim.js`（无 `zcodePluginSandbox`）
- `zcode-gui-rs/src-tauri/tauri.conf.json`（`csp: null`、`withGlobalTauri: true`）
