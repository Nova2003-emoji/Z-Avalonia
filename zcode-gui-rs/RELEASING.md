# 发布流程

本文件记录从源码到 Windows 测试包的完整可复现步骤，以及正式发行仍缺的外部条件。
当前产物是**绿色压缩包**，不是签名安装器；`dist/` 不入 git。

## 1. 前置条件

- Rust stable；Windows 产物用 `cargo-xwin`（`cargo install cargo-xwin`），
  构建前把 `~/.cargo/bin` 加入 `PATH`。
- Node >= 24 + pnpm 10.33.2（仅当需要从 `vendor/zcode-renderer` 重建 renderer）。
- Renderer 来源（与 `src-tauri/build.rs` 一致，按优先级）：
  1. `ZCODE_RENDERER_DIR` 指向含 `index.html` 的解包目录，`build.rs` 直接复制；
  2. `zcode-gui-rs/shell/renderer-copy/` 中预置的产物；
  3. `ZCODE_ASAR_PATH` 指定的 `app.asar`；
  4. 本机官方 ZCode 安装（自动探测：优先已解包的 `out/renderer`，否则 `resources/app.asar`；
     官方安装不在标准目录时，用 `ZCODE_INSTALL_DIR` 指定安装根目录）。
  `build.rs` **不会**自动读取 `vendor/zcode-renderer` 的构建输出。从源码构建 renderer 后，
  需把 `vendor/zcode-renderer/packages/desktop/out/renderer`（可去掉 `.map`）复制到
  `zcode-gui-rs/shell/renderer-copy`，或把 `ZCODE_RENDERER_DIR` 指向该目录；否则本机
  没有官方安装时会命中 `build.rs` 的 “ZCode renderer assets are missing” panic。
  官方安装不再是必需项。
- Agent 默认使用**包内 SEA**（`agent/zcode-agent.exe`，见 §2.5）；目标机无需安装官方
  ZCode。仅当包内 agent 缺失时才回退到本机官方安装（此时用 `ZCODE_INSTALL_DIR`
  指定安装目录）。
- 发布机器上退出官方 ZCode 桌面，避免与 host 同时写 `~/.zcode`。

## 2. 版本与构建

```bash
cd zcode-gui-rs

# 1) 版本号：每次 build/发布都 +1
#    脚本同步 Cargo.toml / src-tauri/Cargo.lock / tauri.conf.json
#    （CI 用 --locked，锁文件必须一起更新）
bash tools/bump-version.sh            # 或 tools/bump-version.sh <version>
bash tools/bump-version.sh --show

# 2) 本地验证（--locked 可确认 bump 后锁文件已同步）
cd src-tauri && cargo fmt --check && cargo clippy --all-targets -- -D warnings && cargo test --locked
cd ../backend && cargo clippy --all-targets -- -D warnings && cargo test --locked
cd ..

# 3) Windows release（Linux 交叉编译）
cd src-tauri
export PATH="$HOME/.cargo/bin:$PATH"
cargo xwin check --target x86_64-pc-windows-msvc
cargo xwin build --release --target x86_64-pc-windows-msvc -j 6
# 产物：src-tauri/target/x86_64-pc-windows-msvc/release/zcode-gui.exe
```

## 2.5 构建内置开源 agent（SEA）

0.4.14 起 Windows 包内置 `agent\zcode-agent.exe`，由官方公开仓库 `zai-org/ZCode`
（Apache-2.0）构建，不再要求目标机安装官方 ZCode。构建较重（pnpm install 约 44 分钟）：

```bash
# 官方源码（建议与 vendor/zcode-renderer 同版本，例如 v4.0.0）
cd /path/to/ZCode
pnpm install --frozen-lockfile --registry=https://registry.npmmirror.com
pnpm build:sea:prepare          # tsc/构建所有 workspace 包

# Node 二进制必须与构建机 node -v 一致（SEA blob 由当前 Node 生成）
# 国内可从 npmmirror 下载：https://npmmirror.com/mirrors/node/v<ver>/win-x64/node.exe
node apps/zcode-cli/packages/cli/scripts/build-sea.mjs --target win-x64 \
  --node-binary win-x64=/path/to/node.exe
# 产物：apps/zcode-cli/packages/cli/dist/zcode-windows-x64.exe（约 246 MB）

# 装入 GUI 包
cp apps/zcode-cli/packages/cli/dist/zcode-windows-x64.exe "$PKG/agent/zcode-agent.exe"
mkdir -p "$PKG/agent/provider"
cp apps/zcode-cli/packages/cli/dist/provider/zcode-builtin.json "$PKG/agent/provider/"
cp apps/zcode-cli/packages/cli/dist/THIRD-PARTY-NOTICES.md "$PKG/agent/"
```

宿主发现顺序：`ZCODE_AGENT_ENTRY` → `<exe 目录>/agent/zcode-agent[.exe]` →
官方安装（Windows）。包内 agent 使用 `app-server --stdio --surface desktop`；
内置 `zcode-builtin.json` 随 SEA 嵌入，同时复制到 `agent/provider/` 供显式注入。

## 3. 打包

以 `<version>` 为例，目录内为 exe + agent/ + 启动脚本 + README/WINDOWS-TEST：

```bash
cd /path/to/zcode-gui-rs
V=$(bash tools/bump-version.sh --show)
PKG=dist/windows/ZCode-GUI-$V-win-x64
rm -rf "$PKG" && mkdir -p "$PKG"
cp src-tauri/target/x86_64-pc-windows-msvc/release/zcode-gui.exe "$PKG/"
# 上一版包，提供 run*.bat；把 <prev-version> 换成上一版号。
# 必须加引号：未加引号时 bash 会把 <prev-version> 当成输入重定向。
PREV="dist/windows/ZCode-GUI-<prev-version>-win-x64"
cp "$PREV"/run*.bat "$PKG/"
mkdir -p "$PKG/agent/provider"
cp /path/to/ZCode/apps/zcode-cli/packages/cli/dist/zcode-windows-x64.exe "$PKG/agent/zcode-agent.exe"
cp /path/to/ZCode/apps/zcode-cli/packages/cli/dist/provider/zcode-builtin.json "$PKG/agent/provider/"
cp /path/to/ZCode/apps/zcode-cli/packages/cli/dist/THIRD-PARTY-NOTICES.md "$PKG/agent/"
# README.txt / WINDOWS-TEST.md：以上一版包为底稿，改版本号与本次新增用例
cd dist/windows
zip -r -9 -q "ZCode-GUI-$V-win-x64.zip" "ZCode-GUI-$V-win-x64"
sha256sum "ZCode-GUI-$V-win-x64.zip" > "ZCode-GUI-$V-win-x64.zip.sha256"
```

打包后把 zip 大小与 SHA256 记入 `STATUS.md` 的版本条目，并同步
`docs/windows-test-<version>.md`。

## 4. CI 与实机验收

CI 是**手动触发**（私有仓库按分钟计费，`.github/workflows/ci.yml` 只有
`workflow_dispatch`）：

```bash
git push origin main
# change 为必填：会显示为运行标题 "CI · <change>"，便于以后回看具体改动
gh workflow run ci.yml --ref main -f change="<version> <本次改动一句话>"
gh run watch --exit-status
```

CI 现在**只做构建**：renderer 由 `vendor/zcode-renderer` 源码构建后作为 artifact
交给 Linux/Windows 的 `cargo build --release`，backend 只做 `cargo check --all-targets`。
CI 不再安装官方 ZCode（`build.rs` 优先使用 `shell/renderer-copy`）；单元/集成/smoke/
会话 P0 不在 CI 跑。

功能验收需本地或 Windows 实机执行：

1. 解压 zip，校验 SHA256；
2. `run-dist.bat` 隔离 profile 启动；
3. Sign in → 三 provider 可见 → 浏览器完成授权 → 界面显示已登录；
4. 检查 `%LOCALAPPDATA%\ZCodeGUI\profile\.zcode\v2\credentials.json` 只有 `enc:v2:`；
5. 退出重启 → 自动恢复；Sign out → key 删除；再登录另一 provider → 旧 key 清理。
   完整用例见包内 `WINDOWS-TEST.md` §4.13。

## 5. 正式发行仍缺（外部条件）

| 项 | 缺什么 | 现状 |
| --- | --- | --- |
| MSI/NSIS 安装器 | Windows 打包环境（WiX/NSIS）+ 签名证书 | 只有绿色 zip；`tauri.conf.json` 无 bundle 配置 |
| 代码签名 | Authenticode 证书 | 未签名，SmartScreen 会提示 |
| 自动更新 | 发布渠道 + 签名私钥 + manifest 端点 | 未实现（`zcode://` 深链与本地崩溃报告已有） |
| 托管崩溃上报 | HTTPS 接收端点 | 仅本地 `~/.zcode/gui-crashes` |
| 官方 ZCode 依赖 | 分发授权或自带 agent/runtime | **0.4.14 已解决**：包内 `agent/zcode-agent.exe` 来自官方开源 SEA；仅包内缺失时才回退本机安装 |
| Linux 包 | AppImage/deb 工具链与 WebKitGTK 矩阵 | dist 目前只有 Windows |
| 插件 UI（MCP Apps） | Electron `<webview>` 等价沙箱或 sidecar | 评估为本仓库不可实现，降级为 unsupported |
| Extension host / 跨端同步 / Coding Plan | 官方运行时、双端协议、账号服务 | 外部依赖 |

## 6. 发布检查单

- [ ] `tools/bump-version.sh --show` 与 `tauri.conf.json`、Cargo.lock 一致
- [ ] fmt / clippy / 两 crate 测试通过
- [ ] Windows `cargo xwin build --release` 通过
- [ ] zip + SHA256 生成，STATUS 记录大小与哈希
- [ ] CI（renderer/ubuntu/windows）全绿
- [ ] Windows 实机 §4.13 登录用例通过
- [ ] LICENSE / NOTICE 随仓库分发
- [ ] 如需正式发行：证书、安装器、更新端点已就绪
