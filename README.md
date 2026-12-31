<p align="center">
  <img src="zcode-avalonia/src/ZCode.App/Assets/icon.png" width="84" height="84" alt="">
</p>

<h1 align="center">ZCode Avalonia</h1>

<p align="center">
  在一个原生桌面窗口里与 ZCode Agent 对话、审阅代码改动、运行终端命令。
</p>

<p align="center">
  <a href="#windows-安装">Windows 安装</a> ·
  <a href="#linux-安装">Linux 安装</a> ·
  <a href="#体验演示">体验演示</a> ·
  <a href="#连接-agent">连接 Agent</a> ·
  <a href="#性能基线">性能基线</a> ·
  <a href="#构建与测试">构建与测试</a> ·
  <a href="https://github.com/Nova2003-emoji/Z-Avalonia/issues">反馈问题</a>
</p>

ZCode Avalonia 是面向 [ZCode](https://github.com/zai-org/ZCode) 的第三方桌面客户端，使用 **.NET 10** 和 **Avalonia 12** 构建。客户端按项目组织会话，你可以从一条回复跳到文件差异，打开内置终端跑测试，再带着结果继续对话。

桌面界面和 C# 宿主在同一进程中运行，按需启动独立的 ZCode Agent。默认构建无需 Rust 工具链，发布时可选择 NativeAOT。

| 浅色主题 | 深色主题 |
| :---: | :---: |
| ![浅色主题界面](assets/screenshots/main-light.png) | ![深色主题界面](assets/screenshots/main-dark.png) |

## Windows 安装

直接从 [GitHub Releases](https://github.com/Nova2003-emoji/Z-Avalonia/releases/latest) 下载最新的 Windows x64 NativeAOT 安装包 / 绿色便携版（`.zip`）及 `SHA256SUMS.txt`（无需登录 GitHub）；若需未打标签的中间构建，也可在 [Windows 构建记录](https://github.com/Nova2003-emoji/Z-Avalonia/actions/workflows/release-windows.yml) 的 **Artifacts** 中获取。

| 版本 | 形态 | 包含的组件 | 适合谁 |
| --- | --- | --- | --- |
| **Full 安装版** | `*-full-setup.exe` | 桌面客户端 + `agent/zcode-agent.exe` | 第一次使用，希望通过安装向导开箱即用 |
| **Slim 安装版** | `*-slim-setup.exe` | 桌面客户端 | 已安装 ZCode，或准备自行指定 Agent 路径 |
| **Full 便携版** | `*-full-portable.zip` | 桌面客户端 + `agent/zcode-agent.exe` + `portable.flag` | 免安装解压即用，所有配置与数据保存在程序目录 `data/` 下 |
| **Slim 便携版** | `*-slim-portable.zip` | 桌面客户端 + `portable.flag` | 免安装、零注册表写入，复用本机已有 Agent 且隔离数据目录 |

便携版在程序目录存在 `portable.flag`（或启动参数 `--portable` / 环境变量 `ZCODE_PORTABLE=1`）时自动将数据库、配置、插件与单实例锁全部保存在当前目录的 `data/` 下，不读写 `%USERPROFILE%\.zcode` 与 `%APPDATA%`；删除 `portable.flag` 即可恢复使用默认用户目录。

也可以[从源码运行](#体验演示)或[自行打包](#生成-windows-安装包与便携版)。Full 版仍需配置可用的模型服务才能进行真实对话。

## Linux 安装

直接从 [GitHub Releases](https://github.com/Nova2003-emoji/Z-Avalonia/releases/latest) 下载 `ZCode-Avalonia-<version>-linux-x64-slim.tar.gz` 与 `SHA256SUMS.txt`（NativeAOT 单体产物，无需预装 .NET 运行时）：

```bash
sha256sum -c --ignore-missing SHA256SUMS.txt
tar -xzf ZCode-Avalonia-*-linux-x64-slim.tar.gz
cd ZCode-Avalonia-*-linux-x64-slim
./ZCode.App
```

Linux Slim 压缩包不包含内置 Agent，会优先复用本机已安装的 ZCode 或通过 `ZCODE_AGENT_ENTRY` 指定的入口；在可执行文件同目录创建 `portable.flag`（或传入 `--portable` / 设置 `ZCODE_PORTABLE=1`）即可启用便携模式，将所有数据隔离保存在 `./data/` 下。

> [!IMPORTANT]
> 客户端默认会读写用户目录下的 `.zcode`，包括项目索引、设置和模型配置。如果你也在使用官方客户端，首次试用前建议备份该目录。只想看看界面，可以先使用下面的演示模式。

## 体验演示

准备好 Git 和 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)，在有图形桌面的环境中运行以下命令。首次构建需要联网还原 NuGet 依赖。

```sh
git clone https://github.com/Nova2003-emoji/Z-Avalonia.git
cd Z-Avalonia/zcode-avalonia
dotnet run --project src/ZCode.App -c Release -e ZCODE_MOCK=1 -e ZCODE_MOCK_RICH=1
```

演示模式使用本地模拟数据，无需安装 Agent 或填写 API Key。可以切换示例项目，查看包含工具调用和代码差异的对话，或打开用量统计。两个 `-e` 参数仅对本次启动生效。

## 连接 Agent

已安装 Windows 版的用户可以直接启动应用。从源码运行时，在 `zcode-avalonia/` 目录执行以下命令。

```sh
dotnet run --project src/ZCode.App -c Release
```

1. 按 **Ctrl + O** 打开项目目录。
2. 按 **Ctrl + ,** 打开设置。在「账号与模型」中选择可用模型，或进入「自定义 Provider」添加供应商、填写服务地址和 API Key，然后拉取或手动添加模型。
3. 在项目下新建会话，确认工作目录和所选模型。可以先试着问「请说明这个项目的入口文件和测试命令，先不要修改文件」。

<details>
<summary>启动后提示找不到 Agent？</summary>

客户端优先使用 `ZCODE_AGENT_ENTRY` 指向的文件，再查找随包提供的 Agent、本机 ZCode 安装目录和本地缓存的运行时。自动查找失败时，可在启动前指定入口。请把示例路径换成本机实际路径。

**Windows · PowerShell**

```powershell
$env:ZCODE_AGENT_ENTRY = 'C:\Tools\ZCode\agent\zcode-agent.exe'
dotnet run --project src/ZCode.App -c Release
```

**Linux · Bash**

```bash
export ZCODE_AGENT_ENTRY="$HOME/tools/zcode/zcode.cjs"
dotnet run --project src/ZCode.App -c Release
```

使用 `.cjs`、`.js` 或 `.mjs` 入口时还需要可用的 Node.js 运行时。若 `node` 不在 `PATH` 中，可用 `ZCODE_AGENT_NODE` 指定可执行文件。详见 [Agent 查找逻辑](zcode-avalonia/src/ZCode.Host/Host/ZCodePaths.cs)。

</details>

## 日常使用

| 任务 | 操作 |
| --- | --- |
| 管理会话 | 按项目浏览嵌套会话，切换置顶、时间线和未读视图。用 **Ctrl + N** 新建会话，**Ctrl + F** 搜索会话内容，支持一键导出 Markdown |
| 阅读与审批 | 连续思考过程与工具调用自动聚合为折叠卡片，自动提炼可读工具摘要；发送消息即时反馈并附带实时活动状态条，支持单条回复回退/分叉、流中断恢复、拖拽文件/图片附加，以及带完整命令预览的本地化单卡权限审批 |
| 外观与多语言 | 在「设置 → 外观与工作台」支持 **简体中文 / English / 跟随系统** 实时热切换（无需重启），并可调节界面字号、代码字号、10 套浅/深色代码高亮主题、显示行号与长行自动换行（带浅/深色双卡片实时预览） |
| 模型与预设 | 内置 14 个主流供应商一键预设、`models.dev` + `zcode-builtin.json` 智能模型匹配、完整模型能力编辑、输入框自主模式与推理深度弹出选项卡，以及官方 OAuth 账号与 Coding Plan 实时额度展示 |
| 文件与审阅 | 右侧抽屉提供 Antigravity 风格工作区文件树（原位展开目录、文件类型语义图标、实时筛选/全文搜索与全高文件查看/编辑）、无抖动平滑面板分隔栏，以及 Git 差异、暂存、提交与 Worktree 并行隔离 |
| 验证结果 | 用 **Ctrl + J** 打开内置终端，在当前项目中运行构建和测试命令 |
| 扩展与远程 | 在扩展中心管理插件（预置官方插件市场源，支持系统资源监控、上下文洞察与自主模式决策路由器等插件一键安装）、MCP 服务器（结构化表单 / Raw JSON 双模式）和技能；在自动化页面配置定时任务；支持本机/局域网 Web 远程控制与审批 |
| 观察用量 | 查看首字延迟、生成速度和上下文占用，按模型或项目分析用量，导出 CSV 或 JSON。费用为估算值 |

按 **Ctrl + K** 打开命令面板，**Ctrl + B** 切换侧栏，**Ctrl + Alt + B** 切换右抽屉，**Ctrl + Shift + L** 切换明暗主题；所有全局快捷键均可在「设置 → 快捷键」自定义。可在「设置 → 诊断与日志」手动检查 GitHub Releases 更新。

## 性能基线

以下数据由仓库内置的可复现基线脚本 [perf-baseline.mjs](zcode-avalonia/tools/e2e/perf-baseline.mjs) 对同提交（`cc2a21b`）的 **NativeAOT** 产物重复采样测得，进程树采样从 `ZCode.App` PID 遍历全部后代进程。

- **Linux x64**：20 核 CPU / 15.3 GB RAM，内存口径为 `/proc/<pid>/smaps_rollup` 的 **PSS**（无则回退 `VmRSS`），`N = 5`（多工作区 `N = 3`）。
- **Windows 11 x64**：20 核 CPU / 31.8 GB RAM，内存口径为 `Win32_Process.PrivatePageCount`（私有提交/私有工作集），`N = 3`（多工作区 `N = 2`，含随包 `zcode-agent.exe`）。

| 场景与指标 | Linux NativeAOT (p50 / p95) | Windows NativeAOT (p50 / p95) |
| --- | ---: | ---: |
| **冷启动首帧** (`first-frame`) | 286 ms / 383 ms | 418 ms / 694 ms |
| **空闲 UI 内存**（客户端 + 进程内宿主） | 226.4 MB / 228.0 MB | 214.9 MB / 217.1 MB |
| **1,000 行历史 + 流式每批更新处理耗时**（模拟数据） | 0.10 ms / 0.18 ms | 0.08 ms / 0.09 ms |
| **流式后常驻行数**（滑动窗口上限 300） | 206 / 206 | 206 / 206 |
| **连续切换 50 次，单次耗时**（模拟数据） | 19.0 ms / 39.7 ms | 13.2 ms / 24.4 ms |
| **50 次切换后活跃订阅 / 行映射缓存** | 1 → 1 / 200 → 200 | 1 → 1 / 200 → 200 |
| **多工作区空闲回收** (`idleTtl = 3s`) | 2.18 s / 2.18 s | 2.37 s / 2.80 s |
| **退出后残留子进程**（含 Agent 整树） | 0 / 0 | 0 / 0 |

> 注：在 Windows 实机加载随包 `zcode-agent.exe` 时，外部 Agent 自身会按需拉起其内置插件/MCP 子进程（整树内存约 2.4–2.6 GB），在空闲回收或退出客户端后由 Windows Job Object 完整回收，退出残留始终为 `0`。首轮冷启动的 p95 包含系统首次冷缓存/杀毒扫描开销，后续热缓存启动稳定在约 284 ms（Linux）/ 410 ms（Windows）。

可在发布带压测 Harness 的 NativeAOT 二进制（`-p:ZCodeIncludeDevHarnesses=true`，正式发布包默认裁剪）后自行复测：

```sh
cd zcode-avalonia
dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r linux-x64 -p:PublishAot=true -p:StripSymbols=true -p:ZCodeIncludeDevHarnesses=true -o artifacts/linux-aot
node tools/e2e/perf-baseline.mjs --app artifacts/linux-aot/ZCode.App --runs 5 --build-mode nativeaot
```

## 构建与测试

以下命令均从 `zcode-avalonia/` 目录执行。

```sh
dotnet build ZCode.sln -c Release
dotnet test ZCode.sln -c Release
```

| 测试项目 | 主要覆盖范围 |
| --- | --- |
| [ZCode.Tests](zcode-avalonia/src/ZCode.Tests) | 会话分页、流式事件、协议回放和视图模型 |
| [ZCode.Host.Tests](zcode-avalonia/src/ZCode.Host.Tests) | SQLite、Agent 生命周期、Git、文件系统和终端 |
| [ZCode.GuiTests](zcode-avalonia/src/ZCode.GuiTests) | 使用模拟宿主和 Avalonia 无头窗口验证控件交互 |

只运行一组测试时，可用项目目录替换解决方案路径，例如 `dotnet test src/ZCode.Host.Tests -c Release`。查看 [CI 配置](.github/workflows/ci.yml) 了解 Windows 和 Linux 的测试环境。

### 发布应用

Windows x64 自包含版本和 Linux x64 NativeAOT 版本可分别用以下命令生成。NativeAOT 需要先安装[目标平台的原生编译工具链](https://learn.microsoft.com/dotnet/core/deploying/native-aot/)。直接执行 `dotnet publish` 不会附带 Agent。

```sh
dotnet publish src/ZCode.App -c Release -r win-x64 --self-contained true -o artifacts/win-x64
dotnet publish src/ZCode.App -c Release -r linux-x64 -p:PublishAot=true -p:StripSymbols=true -o artifacts/linux-aot
```

### 生成 Windows 安装包与便携版

回到**仓库根目录**，在 PowerShell 中执行以下命令。生成安装版需要 Inno Setup 6；仅生成便携版 `.zip`（`-Formats portable`）无需安装 Inno Setup。

```powershell
# 同时生成 Full/Slim 安装版与便携版 ZIP
.\scripts\package-windows.ps1 -PublishMode self-contained -Variants full,slim -Formats installer,portable

# 仅生成便携版 ZIP（无需 Inno Setup）
.\scripts\package-windows.ps1 -PublishMode aot -Variants full,slim -Formats portable
```

[打包脚本](scripts/package-windows.ps1) 会按 [agent-lock.json](packaging/windows/agent-lock.json) 下载并校验 Full 版所需的 Agent。安装包、便携版压缩包与 `SHA256SUMS.txt` 位于 `dist/installers/`。只打包 Slim 版可将参数改为 `-Variants slim`。

### 生成 Linux x64 发布包

在**仓库根目录**（Linux x64 环境，NativeAOT 需安装 `clang` 与 `zlib1g-dev`）执行：

```bash
# 生成 NativeAOT Slim .tar.gz 与 SHA256SUMS-linux.txt（默认输出至 dist/installers/）
./scripts/package-linux.sh

# 可选：指定版本号、便携标记或 self-contained 模式
./scripts/package-linux.sh --version 0.1.6 --publish-mode aot --portable
```

详见 [Linux 打包脚本](scripts/package-linux.sh)。

## 源码导航

- [ZCode.App](zcode-avalonia/src/ZCode.App) 和 [ZCode.Controls](zcode-avalonia/src/ZCode.Controls) 提供桌面窗口、主题、控件与对话渲染。
- [ZCode.ViewModels](zcode-avalonia/src/ZCode.ViewModels) 管理交互状态，[ZCode.Services](zcode-avalonia/src/ZCode.Services) 将界面操作转换为服务调用。
- [ZCode.Rpc](zcode-avalonia/src/ZCode.Rpc) 和 [ZCode.Domain](zcode-avalonia/src/ZCode.Domain) 定义通信接口、消息格式和领域模型。
- [ZCode.Host](zcode-avalonia/src/ZCode.Host) 管理 Agent 子进程、本地数据、Git、终端和 SSH。应用启动时的宿主选择逻辑见 [AppComposition.cs](zcode-avalonia/src/ZCode.App/Composition/AppComposition.cs)。

## 反馈与许可

[提交问题](https://github.com/Nova2003-emoji/Z-Avalonia/issues/new)时，请附上操作系统、应用版本或提交号、Agent 来源、复现步骤和预期结果。分享日志或截图前，请移除 API Key、访问令牌和私有项目内容。

项目采用 [Apache License 2.0](LICENSE)。第三方组件及作者信息见 [NOTICE](NOTICE)。
