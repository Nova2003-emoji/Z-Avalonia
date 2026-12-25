# Windows 官方安装发现（host-stdio 第一步）

- 日期：2026-11-24
- 范围：仅 Windows 官方安装发现 + 最小启动接线；Job Object、profile 锁、实机验证仍在后续。
- 相关：`STATUS.md` #77、`docs/windows-host-stdio-plan.md`、`docs/host-stdio-linux-validation.md`。

## 1. 官方资源布局（从 asar host bundle 确认）

官方 Window Host 的 agent 描述符（`out/host/chunk-IEBWXNOE.js`）：

```js
{
  binaryKind: "native-binary",
  binaryEnvVar: "GLM_BINARY_PATH",
  bundledResourceDir: "glm",
  spawnArgs: ["app-server", "--stdio"],
  nativeConfigDir: ".zcode/cli",
  nodeBundleEntryFile: "zcode.cjs",
  resolveEntrySegments(platform) { return [platform === "win32" ? "zcode-agent.exe" : "zcode-agent"]; },
  resolveNodeBundleSegments() { return ["zcode.cjs"]; }
}
```

因此官方 Windows 包内布局是：

```text
<install>/
  ZCode.exe
  resources/
    glm/
      zcode-agent.exe     # 优先：原生 agent
      zcode.cjs           # 回退：node bundle
```

Host 的查找顺序（`findZCodeAgentRuntimeBinary`）：

1. env `GLM_BINARY_PATH`；
2. `process.resourcesPath/glm/...`（打包后）；
3. `~/.zcode/server/agents/glm/...`；
4. 开发目录 `bundled-agents/<platform-arch>/glm/...`；
5. 旧版 `bundled-resources/glm/...`。

本实现覆盖 1–3 与常见安装目录/注册表，不依赖 Electron。

## 2. 发现实现

新增 `src-tauri/src/wininstall.rs`：

- `inspect_install_dir(dir, source)`（平台无关，可单测）：
  - 接受 app 根目录、`resources`、`resources/glm`；
  - `find_app_exe`：`ZCode.exe` / `zcode.exe` / `ZCode GUI.exe`；
  - agent 精确候选：
    - `resources/glm/zcode-agent.exe` → `NativeExe`
    - `resources/glm/zcode.cjs` → `NodeBundle`
    - `agents/glm/...`、`bundled-agents/win32-x64/glm/...`
  - 自定义布局：在 `resources` 下做深度 4 的受限搜索，优先 `glm` 目录。
- `discover_windows_install(home)` 的候选来源：
  1. `ZCODE_INSTALL_DIR`（显式目录，Linux 上也可用于测试）；
  2. 注册表 Uninstall（HKCU/HKLM + WOW6432Node）：
     `DisplayName` 含 `zcode`，读取 `InstallLocation`、`DisplayIcon`、`UninstallString`；
  3. 标准目录：
     `%LOCALAPPDATA%\Programs\ZCode`、`%LOCALAPPDATA%\Programs\zcode`、
     `%LOCALAPPDATA%\ZCode`、`%ProgramFiles%\ZCode`、`%ProgramW6432%\ZCode`、
     `%ProgramFiles(x86)%\ZCode`；
  4. `PATH` 中含 `ZCode.exe` 的目录；
  5. `%USERPROFILE%\.zcode\server\agents\glm` 与 `~/.zcode/agents/glm`（agent-only 兜底）。

`WindowsInstall` 返回 `app_dir / app_exe / agent / runtime / source`，启动日志会输出：

```text
[zcode-agent] windows install: C:\...\ZCode (native; source=HKCU uninstall/ZCode:InstallLocation; agent=...\resources\glm\zcode-agent.exe; app=...\ZCode.exe)
```

## 3. 最小启动接线

`AgentConfig::discover` 在 Windows 未显式设置 `ZCODE_AGENT_ENTRY` 时：

- `NativeExe`：直接运行 `<resources>\glm\zcode-agent.exe app-server --stdio`
  （与官方 `spawnArgs` 一致，不加 `--surface desktop`）。
- `NodeBundle`：运行
  `<ZCode.exe> <resources>\glm\zcode.cjs app-server --stdio --surface desktop`，
  并设置 `ELECTRON_RUN_AS_NODE=1`。
- 环境覆盖：
  - `ZCODE_AGENT_ENTRY` / `ZCODE_AGENT_NODE` 仍优先；
  - 如果 `ZCODE_AGENT_NODE` 指向 `ZCode.exe`，自动启用 Electron-as-Node；
  - `ZCODE_AGENT_ELECTRON=1` 可强制启用；
  - 如果 entry 是 `zcode-agent.exe`，自动切到原生参数。
- Windows 默认后端改为 `host`（`ZCODE_GUI_BACKEND=daemon` 可覆盖）；Linux 默认仍是 daemon。
- 启动仍沿用 `USERPROFILE`（`dirs_home()`）与 `kill_on_drop`；Job Object 在下一步。

## 4. 验证

Linux 上（无需 Windows 实机）：

```text
cargo test wininstall
running 6 tests ... ok
```

覆盖：原生优先、cjs 回退、resources/glm 直接路径、自定义 `vendor/glm`、无 agent 拒绝、
DisplayIcon/UninstallString 解析（带引号/不带引号）。

Windows 交叉检查：

```bash
cd src-tauri
~/.cargo/bin/cargo xwin check --offline --target x86_64-pc-windows-msvc
# Finished dev profile ... (rc=0)
```

说明 Windows 条件编译（registry/winreg、Electron env、cfg!(windows) 默认 host）通过。

## 5. P0.4 + P1：诊断 / Job Object / 单实例

后续同一轮追加：

- **启动诊断**（`agent.rs`）：
  - 启动前打印 `launch: node=… entry=… args=[…] cwd=… home=… workspace=… electron_as_node=…`
    （不打印环境变量值）；
  - spawn 后打印 pid；
  - 运行中每 750ms `try_wait`，退出时打印退出码与 stderr 尾部，并广播
    `agent/exited` 通知；
  - 启动阶段若子进程提前退出，会带上 stderr 尾部报错，而不是空等 120s。
- **Windows Job Object**（`winjob.rs`）：`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`，
  spawn 后立即 `AssignProcessToJobObject`；正常退出、崩溃或进程被杀时关闭 job handle，
  整棵 agent/工具/MCP 树随之结束。分配失败只告警，不阻塞启动。
- **单实例 profile 锁**（`instance.rs`）：`%USERPROFILE%\.zcode\gui-host.lock` 以
  `share_mode(0)` 独占打开；第二个 Tauri host 实例弹出 MessageBox 并退出，避免两个 host
  同时打开同一 agent DB。官方桌面不参与该锁（仍待实机验证并发）。
- **Windows release（v0.2.2）**：
  `cargo xwin build --release --offline --target x86_64-pc-windows-msvc -j 6`
  通过；zip 18,521,719 bytes，
  SHA256 `40a2b3afa69757d1c6db71b221eaec0eccdda132bd783cfbad0bf2bda4a8632f`。
  包内 `README.txt` 已改为 host-stdio 说明（不再要求 daemon/status.json），并列出
  启动日志与排查环境变量；`run-debug.bat` 带 `ZSHIM_DEBUG=1` 输出协议日志。
- **默认 workspace（v0.2.2）**：未设置 `ZCODE_HOST_WORKSPACE` / `--workspace` 时，host 不再
  使用 exe 所在目录，而是读取官方 `setting.json` 的 `lastActiveWorkspace`（其次
  `lastWorkspaceSession` / `recentProjects`，且必须是存在的本地目录），找不到才退回 cwd。
  避免侧栏出现 `ZCode-GUI-0.2.2-win-x64` 这种安装目录项目。
- **版本策略**：每次构建/发布先执行 `tools/bump-version.sh`（默认 patch +1，也可显式
  指定版本），同步更新 `src-tauri/Cargo.toml` 与 `tauri.conf.json`；启动日志首行打印
  `[zcode-gui] ZCode GUI vX.Y.Z ...`。本次从 0.1.0 → 0.2.0（host-stdio 里程碑），
  实机 provider 修复后 → 0.2.1，默认 workspace 修复后 → 0.2.2。

### 5.1 实机反馈：node bundle 缺少 builtin provider 配置（v0.2.1）

Windows 实机 v0.2.0 日志：

```text
[zcode-agent] windows install: ...\Programs\ZCode (node-bundle; ... agent=...\resources\glm/zcode.cjs)
[zcode-agent] job object assigned (kill-on-close)
[zcode-agent] 无法定位 CLI ZCode Built-in Provider Config：
  ...\resources\glm\provider\zcode-builtin.json,
  C:\Users\...\AppData\config\provider\zcode-builtin.json
[zcode-agent] exited: exit code: 1
```

原因：官方 Window Host 会给 agent 注入两个环境变量（`out/host/index.js`）：

```text
ZCODE_BUILTIN_PROVIDER_CONFIG_FILE=<resources>/config/provider/zcode-builtin.json
ZCODE_PERSONAL_PROVIDER_CONFIG_FILE=<home>/.zcode/v2/provider_config.json
```

没有这两个变量时，`zcode.cjs` 会走 `resolveBundledZCodeBuiltinProviderConfig`：
`<entry-dir>/provider/zcode-builtin.json` 或 `<entry-dir>/../../../../../config/provider/...`；
官方安装的实际文件在 `resources/config/provider/zcode-builtin.json`，所以两个 fallback 都 miss。

修复（v0.2.1）：

- `WindowsInstall` 增加 `builtin_provider_config`：
  优先 `resources/config/provider/zcode-builtin.json`，再 `resources/glm/provider/...`、
  `resources/provider/...`，最后在 `resources` 下深度 5 搜索。
- `AgentConfig::discover` 在 Windows 设置：
  - `ZCODE_BUILTIN_PROVIDER_CONFIG_FILE` = 发现的 builtin 文件；
  - `ZCODE_PERSONAL_PROVIDER_CONFIG_FILE` = `<home>/.zcode/v2/provider_config.json`
    （官方 host 的 `Cd(Zt(),"provider_config.json")` 同语义；文件不存在时 agent 自己处理）。
- 启动日志新增：
  `windows install: ... builtin=...` 与 `provider env: builtin=... personal=...`；
  若 builtin 找不到，打印 WARN，agent 仍会按旧 fallback 启动（然后可能报同样的错）。
- 环境变量 `ZCODE_BUILTIN_PROVIDER_CONFIG_FILE` / `ZCODE_PERSONAL_PROVIDER_CONFIG_FILE`
  仍可手动覆盖；包内 README 已加入排查说明。

### 5.2 实机反馈：启动 logo 卡住（v0.2.4）

v0.2.2 实机日志已 `agent bridge ready`，但窗口一直停在启动 logo。排查发现两点：

1. **startup sequence bug**：`tauriSendStartupState` 对 `starting_services` 和 `ready`
   都发送 `sequence: 1`。renderer 的 `acceptState` 要求同一 `startupId` 的 sequence
   严格递增；Windows 上 agent 较慢时，renderer 先接收 `starting_services`，之后合法的
   `ready` 被丢弃，数据库启动门永远不打开。修复为每次发送递增 sequence，`startedAt`
   固定。
2. **诊断缺口**：主 bundle 是 ES module；任一静态依赖加载/解析失败都会导致模块体
   （包括官方 3 秒 splash fallback）完全不执行，所以窗口只剩 logo 且没有 console 输出。
   v0.2.4 在 shim 初始化脚本中加入：
   - `error`（捕获阶段，含资源加载失败）/`unhandledrejection` → `shim_log`；
   - init UA、DOM ready、window load、t+3/10/30/60/120s 快照
     （`rendererStart`/`reactCommit`/body class/root 子节点/脚本数）；
   - 15 秒未挂载时在 `#loading` 内显示诊断面板（随 splash 一起消失），标题写成
     `ZCode [diag t+... renderer=y/n errors=N]`；
   - Rust `on_page_load` Started/Finished 日志；无 Finished 说明模块依赖未完成；
   - 服务端口重试从 48 秒延长到 15 分钟，避免 Windows 冷启动超过旧窗口。

Linux 隔离 host 模式回归通过：`rendererStart`/`reactCommit` 正常、body class 为
`zcode-startup-ready`、`page load finished`，历史/模型/发送正常。最终包 0.2.4，
SHA256 `c39399c96287fc4a5f07b047aa03180d1041ac9f2a2f98b14bbcb36108c7df12`。

实机 0.2.4 日志确认启动链正常（约 70 秒会话、`rootKids=2`、frames 持续增长）后，
0.2.5 继续修了日志中暴露的服务问题：

- `window-controller` 的 controller 事件必须发 **inner frame**；之前 `ctl_push` 发了
  `{wireVersion,kind,...,frame}` 外层 envelope，导致 `n.payload` 为 undefined，每次
  controller 快照都抛 `Cannot read properties of undefined (reading 'kind')`。
- host 模式补齐 `project.readProjects`、`project.prepareSession`、
  `project.resolveSessionDirectories`；`prepareSession` 无 projectId 时创建
  `~/.zcode/workspace/draft-<uuid>`，有 projectId 时返回 primary root +
  additionalDirectories。
- `git.getWorkspaceRepositoryInfo` 不再返回 null，避免 worktree 能力探测读 `n.kind`
  产生未处理 rejection。
- `/zcode-shim.js` 由 `on_web_resource_request` 返回空 JS，消除 HTML-as-JS 的
  `Unexpected token '<'`。

0.2.5 包：zip 18,600,864 bytes，SHA256
`af2e0c5ee3968620d1472e7606d6360b6f4d21215a3dd1db8f6a1b371a87adcb`。

0.2.6 补全第一批用户功能：

- `hostdb.rs` 直接读写官方 `~/.zcode/v2/tasks-index.sqlite`：项目
  save/delete/restore/reorder/moveTask/readDirectory，任务
  rename/pin/unread/archive/unarchive/delete/delete-archived(s)。删除任务用 tombstone
  过滤 live session，显式重命名用 `title_overridden` 防止被 agent 标题覆盖。
- 右键菜单实际调用 `window-controller.mutateTask`，已在 Rust 侧映射到同一套写库逻辑，
  写后重推 controller snapshot。
- `dialogs.rs`：Windows PowerShell FolderBrowserDialog/OpenFileDialog/SaveFileDialog，
  Linux zenity；`write_picked_file` 落盘。修复 Tauri 下“打开文件夹”无反应。
- `file.readdir/stat`、`file-watcher`、`openInFileManager` 让文件面板可用。
- provider-settings view 使用官方字段名（provider `effectiveConfig/personalConfig`，
  model `effectiveConfig/personalExactConfig/effectiveBuiltinConfig`），并把
  `modelOrder/personalModelIds` 与 agent 可用模型对齐，修复 provider 详情
  `m.config.properties` 崩溃。
- 插件市场/Automations/client-config/worktree 返回空态或官方 retired 状态，避免红屏。
- Linux host 回归：项目/任务写库、模型详情、空态页面通过；`cargo test` 19 passed。
  0.2.6 包 zip 18,670,047 bytes，SHA256
  `57866e9c6777d2260daff3211d7add7898b7899ca16ca72cbc270f792e975000`。

0.2.8 完成 provider 设置写回与连通性测试（0.2.7 为中间构建）：

- `provider_config.json` 的 provider/模型增删改、排序、启停、Base URL/API key 全部落盘
  （temp+rename 原子写，Rust 侧互斥）。
- agent 的个人模型规则只接受 `{providerId, modelId, config}`；顶层 `enabled` 或
  `useRecommendedConfig` 会让整份配置校验失败、provider 从 registry 消失。`enabled`
  改为写入 `config.enabled`，智能配置直接物化为 `properties/optionSpecs`。
- `resolveModelConfig` 必须返回 `optionSpecs.reasoningLevel.map`（Add model 校验要求）；
  默认 `{"reasoning_effort": reasoningLevel}`。
- 设置页合并 provider_config 中尚未进入 agent 启动快照的模型；`HostState` 自增
  `provider_revision`，避免 renderer 因 revision 未增长而丢弃 mutation 返回的 view。
- `testModelConnectivity` 转发 agent：
  `{workspace:{workspacePath,workspaceKey}, selection:{providerId,modelId}}`，先
  `provider/refreshRegistry {reason}`；错误返回 `{success:false,error:{message}}`。
- Linux 隔离 host UI 验收：添加模型后列表立即出现并保存；Test model 显示 agent 的
  “Model request failed.” toast。截图
  `docs/screenshot-0.2.8-provider-models.png`、
  `docs/screenshot-0.2.8-provider-test-failed.png`。`cargo test` 20 passed/1 ignored。
- 用户授权使用 Acme 测试 API 后，在隔离 HOME 的 Acme provider 上对
  `auto/deepseek-v4.1-flash`、`auto/glm-5.3-flash` 执行 Test model，均返回
  `{success:true}`，UI 显示绿色 `Acme / auto/deepseek-v4.1-flash connected`；
  截图 `docs/screenshot-0.2.9-provider-acme-connected.png`。主 daemon/真实
  `~/.zcode` 未修改。
- 0.2.7 中间构建遗漏 `createPersonalProvider` 响应的 revision 递增，补上后 bump 0.2.8
  重新构建；0.2.8 包：zip 18,719,318 bytes，SHA256
  `7ed5e89d729989178bb3f1b4f39aade5a4e455507bcf73c798c1544136c740da`。

0.2.9 完成插件市场与 MCP 状态转发：

- `plugin-management.*` 按官方 host 的参数白名单转发到 agent `plugins/*`
  （列表/概览/市场增删/安装/卸载/更新/配置/启停/校验/描述）；renderer 的 `telemetry`
  等 host-only 字段必须剔除，否则 strict Zod 校验会拒绝整个调用。
- Plugin Marketplace 显示真实市场插件（Install/Open/开关）；Settings → Plugins 显示
  16 个内置插件/6 个 MCP；MCP Servers 显示 agent `mcp/list` 的连接状态。
- `skills.list` 返回官方空态结构 `{skills:[],capability,diagnostics}`，Skills 页面不再
  红屏；技能扫描/启停、MCP 配置文件发现/信任/新建仍待移植。
- Automation 未实现：agent 没有 `automation/*` 方法，官方 host 使用独立 SQLite
  （`automations`/`automation_runs`）和调度循环，需要单独移植。
- 截图：`docs/screenshot-0.2.9-plugin-marketplace.png`、
  `docs/screenshot-0.2.9-plugin-settings.png`、`docs/screenshot-0.2.9-mcp-servers.png`、
  `docs/screenshot-0.2.9-skills.png`。`cargo test` 20 passed/1 ignored。
- 0.2.9 包：zip 18,723,441 bytes，SHA256
  `4d6037856adc44e3a31721115f6066f53e6709d408b8fde7a0ab83d00e793f50`。

0.3.0 完成 Automation 调度器：

- 官方 host 把定时任务存在 `tasks-index.sqlite` 的 `automations` / `automation_runs`；
  Rust 侧按同一 schema 实现 CRUD、run 记录与调度。
- 支持 5 字段 cron（`*`、`*/n`、列表、区间）和官方 `scheduleRule`
  （minute/hourly/daily/weekly/monthly/yearly，本地时区）以及一次性相对延迟。
- agent ready 后每 20s tick，claim due/retry，后台执行：
  `session/create(immediate)` → `session/subscribe` → `session/setModel` →
  `session/send`，监听 `turn.completed/turn.failed` 结算 run；失败指数退避。
- 关键坑：`persistence` 只接受 `immediate|deferred`；不订阅会话收不到完成事件；
  run `outcome` 必须是 `succeeded|failed|stopped`，否则 UI 显示 “In progress”。
- UI 验收：创建每分钟任务（Acme 模型）→ 自动建会话并发送 → 侧栏出现任务 →
  Run now/History（Succeeded）/Edit Save 全部通过。截图
  `docs/screenshot-0.3.0-automation-create.png`、
  `docs/screenshot-0.3.0-automation-history.png`、
  `docs/screenshot-0.3.0-automation-tasks.png`。`cargo test` 25 passed/1 ignored。
- 0.3.0 包：zip 18,821,664 bytes，SHA256
  `10a5317748fbf6314703215d1f995554d0776b73ad48da527fb4140404f93f12`。

第二批剩余：MCP 配置/信任、Skills 扫描、Git 面板、host 模式 SSH/Worktree 实机验证。

## 6. Windows 实机待确认

1. 官方安装器的实际目录与注册表 `DisplayName/InstallLocation`（NSIS 自定义路径）。
2. 包内是否同时带 `zcode-agent.exe` 与 `zcode.cjs`；原生 agent 启动参数是否接受
   `app-server --stdio` 且行为与 Linux cjs 一致。
3. 若只有 cjs：`ELECTRON_RUN_AS_NODE=1 ZCode.exe zcode.cjs app-server --stdio` 的实际行为、
   Node 版本、`USERPROFILE` 解析。
4. WebView2 下 host 模式 UI 首启、项目/会话加载。
5. 与官方桌面并发的 SQLite/profile 锁（下一步）。
6. Job Object 进程树清理（下一步）。
