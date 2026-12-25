# 本地测试（Windows）

五种跑法，按你要验证的东西选：

| 场景 | 用什么 | 产物 |
|---|---|---|
| 改后端逻辑后跑单测 | `test-backend.bat`（`zcode-gui-rs\`） | Rust 单测，无需 renderer/WebView2 |
| 真实窗口冒烟 | `tests\official\tauri-smoke.ps1` | 隔离 profile + 启动日志 + 窗口截图 |
| 改代码后验证 | `run-local.bat`（仓库根） | debug 构建 + `%LOCALAPPDATA%\ZCodeGUI\zcode-gui.log` |
| 验证打包产物 | `dist\windows\ZCode-GUI-<ver>-win-x64\run-dist.bat` | 独立 profile，不碰官方 ZCode 的 `~/.zcode` |
| 排查协议/界面 | 同上 + `ZSHIM_DEBUG=1` | debug 日志含 renderer↔host RPC |

## 1. 从源码跑（`run-local.bat`）

放在 `zcode-gui-rs\run-local.bat`，和 `src-tauri\` 同级。

```bat
run-local.bat                       :: 用默认工作区（仓库上一级）
run-local.bat D:\repo\proj          :: 指定工作区
run-local.bat --no-build            :: 跳过 cargo build（也可写成第 2 个参数）
run-local.bat --check               :: 只校验 exe/工作区路径，不启动（CI 用）
set ZCODE_BUILD_PROFILE=release && run-local.bat    :: 跑 release
set ZSHIM_DEBUG=1 && run-local.bat                  :: 加协议日志
```

脚本做的事：

1. 校验 `src-tauri\Cargo.toml`；renderer 资源由 `src-tauri\build.rs` 在编译前准备
   （优先 `shell\renderer-copy`，否则从官方安装的 `resources\app.asar` 提取
   `out/renderer`；也可用 `ZCODE_RENDERER_DIR` / `ZCODE_ASAR_PATH` 指定）
2. 自动探测官方 ZCode 安装目录（`%LOCALAPPDATA%\Programs\ZCode` 等），
   设置 `ZCODE_INSTALL_DIR`；探测不到会提示你用 `ZCODE_AGENT_ENTRY`/`ZCODE_AGENT_NODE`
3. `cargo build`（dev）或 `--profile release`
4. 以 `ZCODE_GUI_BACKEND=host` + `ZCODE_HOST_WORKSPACE=<工作区>` 启动
5. 退出后打印日志最后 40 行

日志：`%LOCALAPPDATA%\ZCodeGUI\zcode-gui.log`（开了 `ZSHIM_DEBUG` 则是 `zcode-gui-debug.log`）。

## 2. 从打包产物跑（`run-dist.bat`）

在解压后的 `ZCode-GUI-<ver>-win-x64\` 目录里：

```bat
run-dist.bat
run-dist.bat D:\repo\proj
```

它会把 `USERPROFILE` 指向 `%LOCALAPPDATA%\ZCodeGUI\profile`，这样：

- 不干扰官方 ZCode 桌面的 `~/.zcode`（tasks-index.sqlite、provider 配置）
- 不和官方桌面抢 `gui-host.lock`
- 想回到共享 profile，直接双击原来的 `run.bat` 即可

## 3. IDE 里跑

运行配置已提交，但 **IDE 只读「当前打开的工程根目录」下的 `.idea\runConfigurations`**：

- 在仓库根（`<repo>\`）打开 RustRover → 用根目录 `.idea\runConfigurations\` 里的
  `Cargo test (all)`、`Cargo test (nocapture)`、`Cargo run (local host)`。
- 在 `zcode-gui-rs\` 打开 RustRover → 用 `zcode-gui-rs\.idea\runConfigurations\` 里的同名配置。

两边的工作目录都指向 `src-tauri`。运行配置是 Cargo Command 类型，格式为
`<component name="ProjectRunConfigurationManager">` 外壳；手写时别漏掉，否则 IDE 不认。

`Cargo run (local host)` 的环境变量：`ZCODE_GUI_BACKEND=host`、
`ZCODE_HOST_WORKSPACE=$PROJECT_DIR$`（仓库根）、`ZSHIM_DEBUG=1`。工作区不对就改那个值。

完整 `cargo test`（含 Tauri 入口）也能跑：`build.rs` 会在编译前填好
`src-tauri\frontend-dist`，本机装了官方 ZCode 就能自动从 `app.asar` 提取 renderer。
不需要手动放占位文件。

## 4. 后端单测（`test-backend.bat`）

`backend\` 是一个独立的测试 crate：`backend\src\lib.rs` 用 `#[path]` 直接把
`src-tauri\src` 里的后端模块包进来（不含 `main.rs`），没有 `build.rs` / `tauri-build`。
所以它 **不需要 renderer、官方 ZCode 安装或 WebView2**，CI/新克隆上也能直接跑：

```bat
test-backend.bat                                  :: 全部后端测试
test-backend.bat mcp::tests                       :: 按名字过滤
test-backend.bat -- --nocapture --test-threads=1  :: 看测试输出
```

它和 GUI 共享 `src-tauri\target` 构建缓存（见 `backend\.cargo\config.toml`），
第二次开始只编译改动过的模块。源码只有一份，不存在拷贝与主工程不同步的问题。

在工程根打开的 RustRover 里选 `Cargo test (backend)`；在 `zcode-gui-rs\` 打开的
RustRover 里用同名配置。默认全量配置仍是 `Cargo test (all)`。

## 5. Windows GUI 冒烟（`tauri-smoke.ps1`）

`tests\official\tauri-smoke.ps1` 是 Linux 版 `tauri-smoke.sh` 的 Windows 替代品：

```powershell
# 先构建 debug exe（build.rs 会自动准备 renderer）
cargo build --manifest-path zcode-gui-rs\src-tauri\Cargo.toml

# 启动 -> 等窗口 -> 校验日志 -> 截图 -> 关闭
powershell -ExecutionPolicy Bypass -File zcode-gui-rs\tests\official\tauri-smoke.ps1
```

它默认使用隔离 profile `%LOCALAPPDATA%\ZCodeGUI\smoke-home`，不会碰真实
`~/.zcode`，也不会和官方桌面抢锁；日志和截图也写在 `%LOCALAPPDATA%\ZCodeGUI\`。
可传 `-Workspace`、`-TimeoutSec`、`-App`、`-Profile`、`-Screenshot`。
退出码 0 表示窗口、`page load finished`、截图都成功；agent bridge 没起来只告警。

## 常见问题

**GTK / 窗口起不来**：这是 Linux 的问题，Windows 上不会出现。
Windows 上起不来通常是 WebView2 缺失（Win10 需要装 Evergreen Runtime）。

**`shell\renderer-copy` 缺失**：这是可选的前端副本（官方 app.asar 或 vendor 源码构建产物），
不入库。现在不用手动拷：`src-tauri\build.rs` 会在编译前填 `src-tauri\frontend-dist`
（Tauri 的 `frontendDist`）：优先 `shell\renderer-copy`，否则从官方安装的
`resources\app.asar` 提取 `out\renderer`。如果官方安装不在标准目录，设置
`ZCODE_INSTALL_DIR`、`ZCODE_ASAR_PATH` 或 `ZCODE_RENDERER_DIR`（指向含 `index.html`
的解包目录）后重新构建。如果 build.rs 报 “ZCode renderer assets are missing”，
把完整报错发回来即可。

从仓库内 `vendor\zcode-renderer` 源码构建（需要 Node >= 24 与 pnpm 10.33.2）：

```bat
cd vendor\zcode-renderer
pnpm install --frozen-lockfile --ignore-scripts --filter @zcode/desktop...
cd packages\desktop
pnpm exec vite build
```

仓库自带的 `.npmrc` 默认走 `https://registry.npmmirror.com`。如果所在网络访问 npmjs
更快（例如 GitHub runner 或海外机器），安装时用命令行参数覆盖项目配置：

```bat
pnpm install --registry=https://registry.npmjs.org --frozen-lockfile --ignore-scripts --filter @zcode/desktop...
```

系统 Node < 24 时可用官方 ZCode 自带的 Node 运行时（`ELECTRON_RUN_AS_NODE=1`）。
把 `packages\desktop\out\renderer`（去掉 `.map`）复制到 `zcode-gui-rs\shell\renderer-copy`
后重新 `cargo build`，build.rs 就会优先嵌入这份源码构建产物。

**第二个实例直接退出**：同一 `USERPROFILE` 下只允许一个 host（`~/.zcode/gui-host.lock`）。
用 `tauri-smoke.ps1` 的隔离 profile、`run-dist.bat` 的独立 profile，或先关掉已有实例。

**SmartScreen 拦截**：未签名程序，点“更多信息” → “仍要运行”。

**想知道 agent 用的是哪个安装**：看日志里
`[zcode-agent] windows install: ...` 和 `[zcode-agent] launch: ...` 两行。
