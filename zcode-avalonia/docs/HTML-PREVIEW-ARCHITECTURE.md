# HTML 预览与可替换浏览器内核架构设计（前期准备）

> 状态：已落地并通过单元测试、GUI 抽屉测试与 `win-x64` NativeAOT 零告警门禁验证（`ZCode.App.exe` 仅增加 +873 KB，0 新增原生 DLL）  
> 目标工程：`ZCode-Avalonia`（.NET 10 / Avalonia `12.2.2` + `Avalonia.Controls.WebView 12.1.2` / NativeAOT / Windows & Linux）

---

## 1. 设计目标与硬约束

1. **最低资源占用（守住基线）**
   - 未打开任何 `.html` / `.htm` 预览时：**0 额外子进程、0 MB 额外常驻内存**，不影响冷启动首帧与空闲内存基线（~215 MB）。
   - 多标签页共享**至多 1 个**活跃预览内核实例；切回源码、切离 HTML 标签页或关闭全部 HTML 预览后，经空闲 TTL（默认 20s）自动 `Dispose`，内存归零。
   - 应用退出时由进程树回收机制保证 0 残留子进程。
2. **通用接口、内核可热替换**
   - 视图层只依赖统一的 `IHtmlPreviewBackend` 抽象与 `<controls:HtmlPreviewHost>` 容器，不直接绑定任何具体浏览器 SDK。
   - 允许按平台能力、用户设置或未来演进无痛切换内核（系统 NativeWebView / `litehtml` + SkiaSharp / 外部浏览器兜底 / 未来 Blitz·Servo·CDP）。
3. **完全适配现有仓库工程规范**
   - Central Package Management：`Directory.Packages.props` 固定精确版本，不浮动。
   - 满足 `ZCode.App.csproj` 的 NativeAOT 门禁：`<PublishAot>true</PublishAot>`、`<TrimMode>full</TrimMode>`、`<BuiltInComInteropSupport>false</BuiltInComInteropSupport>`、零告警。
   - 不依赖 Windows `HttpListener` / URLACL / 管理员权限；静态资源预览复用与 `LocalWebRemoteServer` 相同的纯 `TcpListener` 回环设计。

---

## 2. 架构分层

```text
RightDrawerView.axaml
  └─ ActiveFileTab (OpenFileTabViewModel: PreviewKind = None | Markdown | Html)
       └─ <controls:HtmlPreviewHost />
            │  （懒创建 + 单实例池化 + 空闲 TTL 自动 Dispose）
            ▼
       IHtmlPreviewBackendRegistry（按优先级 / 设置选择并支持降级）
            │
            ├─ [默认主力] NativeWebViewPreviewBackend
            │     └─ Avalonia.Controls.WebView (12.2.2, MIT)
            │        Win: 系统 WebView2 | Linux: WebKitGTK | macOS: WKWebView
            │
            ├─ [极致低内存可选] LiteHtmlPreviewBackend（后续按需接入）
            │     └─ litehtml (C++, BSD-3) + LibraryImport + 现成 libSkiaSharp
            │        单进程无子进程、无 JS、仅 +几 MB
            │
            └─ [零依赖兜底] ExternalBrowserPreviewBackend
                  └─ LocalPreviewStaticServer (127.0.0.1) + PlatformBrowser.OpenAsync
                     用于 Linux 缺少 WebKitGTK / Headless GUI 测试 / 用户主动外开
```

---

## 3. 核心抽象与数据结构

建议落位：
- 纯领域/契约类型：`src/ZCode.Domain/Preview/`（无 Avalonia 依赖，方便单测与 ViewModel 引用）
- 控件与内核宿主：`src/ZCode.Controls/Preview/`
- 本地静态预览服务：`src/ZCode.Services/Preview/`

### 3.1 能力与文档契约（`ZCode.Domain/Preview/HtmlPreviewContracts.cs`）

```csharp
namespace ZCode.Domain.Preview;

public enum FilePreviewKind
{
    None = 0,
    Markdown = 1,
    Html = 2,
}

public sealed record HtmlPreviewCapabilities(
    bool SupportsJavaScript,
    bool SupportsModernCss,
    bool IsInProcess,
    bool SupportsDevTools);

public sealed record HtmlPreviewDocument(
    string WorkspaceRoot,
    string RelativePath,
    string? InMemoryHtml,
    bool AllowJavaScript,
    bool IsDarkTheme,
    long Revision);

public enum HtmlPreviewEnginePreference
{
    Auto = 0,
    NativeWebView = 1,
    LiteHtml = 2,
    ExternalBrowser = 3,
}
```

### 3.2 内核统一接口（`ZCode.Controls/Preview/IHtmlPreviewBackend.cs`）

```csharp
using Avalonia.Controls;
using ZCode.Domain.Preview;

namespace ZCode.Controls.Preview;

public interface IHtmlPreviewBackend : IDisposable
{
    string EngineId { get; }
    string DisplayName { get; }
    HtmlPreviewCapabilities Capabilities { get; }

    /// <summary>返回供 HtmlPreviewHost 挂载的 Avalonia 视图；仅在真正进入预览态时调用。</summary>
    Control CreateHostControl();

    /// <summary>加载由本地回环静态服务映射的 URL（优先，支持相对路径 CSS/JS/图片）或纯 HTML 文本。</summary>
    Task LoadAsync(Uri? previewUri, HtmlPreviewDocument doc, CancellationToken ct = default);

    /// <summary>通知内核切换暗/亮配色或重置为空白页以释放内存。</summary>
    void SetTheme(bool isDark);
    void Unload();
}

public interface IHtmlPreviewBackendFactory
{
    string EngineId { get; }
    int Priority { get; }
    bool IsAvailable();
    IHtmlPreviewBackend Create();
}
```

---

## 4. 低占用生命周期状态机

由 `HtmlPreviewLeaseManager`（全局单例，在 `AppComposition` 退出时释放）统一管理：

```text
[Idle / 0 MB]
   │ 用户打开 .html 且处于 Preview 模式（且 HtmlPreviewHost 实际可见）
   ▼
[Active (1 instance)]  ◄── 切换到另一个 .html tab：复用同一实例，仅重新导航
   │ 用户切回 Source / 切到非 HTML tab / 关闭最后一个 HTML tab / 收起右抽屉
   ▼
[Cooling (卸载为 about:blank，启动 20s 定时器)]
   ├─ 20s 内再次预览 HTML ──► 取消定时器，直接复用（零冷启抖动）
   └─ 20s 超时             ──► Dispose() 销毁内核实例与临时回环服务 ──► [Idle / 0 MB]
```

额外省资源约束：
- **HTML 文件默认打开模式**：建议提供轻量预览入口（或默认开启预览但仅在面板可见时初始化）；大文件（超过现有 256 KB 截断阈值）仅在本地静态服务按磁盘路径直出时允许预览，避免把大文件整块塞进 `Content` 绑定。
- **WebView2 环境隔离**：在 `NativeWebView.EnvironmentRequested` 中配置：
  - `IsInPrivateModeEnabled = true`（不写持久缓存/Cookie/历史）
  - 独立临时用户数据目录（位于 portable `data/cache/preview-webview` 或系统 temp，退出时可清理）
  - 默认 `EnableDevTools = false`（仅在诊断或显式开启时打开）

---

## 5. 本地回环静态预览服务（`LocalPreviewStaticServer`）

直接以 `LocalWebRemoteServer.cs` 为蓝本，用纯 .NET `TcpListener` 实现极简只读静态服务器（约 180–250 行，0 第三方依赖、NativeAOT 安全）：

1. **为什么不用 `NavigateToString` 直灌？**
   - 相对路径 `./style.css`、`./app.js`、`./assets/foo.png` 无法正常解析；
   - `file://` 协议在现代内核下有 ES Module / fetch CORS 限制；
   - 统一走 `http://127.0.0.1:<ephemeral-port>/<random-token>/<relative-path>` 后，**所有内核**（WebView2 / WebKitGTK / 外部浏览器 / 未来新内核）行为 100% 一致。
2. **未保存编辑的实时预览**：
   - 若当前 `OpenFileTabViewModel.IsDirty == true`，命中入口 HTML 路径时优先返回内存中的 `Content` 缓冲区，其余静态依赖（CSS/JS/图片）仍从磁盘同目录提供。
3. **安全护栏（必须具备）**：
   - 仅绑定 `IPAddress.Loopback`（`127.0.0.1`），拒绝非本机来源。
   - URL 前缀带 128-bit 随机一次性会话 token（常时间比较），防止本机其他网页跨站扫描。
   - 严格路径规范化 + 校验目标文件真实路径位于 `WorkspaceRoot` 内（防 `..` 与符号链接目录逃逸）。
   - 默认注入安全响应头：
     - `X-Content-Type-Options: nosniff`
     - `Referrer-Policy: no-referrer`
     - 当 `AllowJavaScript == false`（安全只读模式）时，注入 `Content-Security-Policy: default-src 'self' data: blob:; script-src 'none'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:`。
   - 随 `HtmlPreviewLeaseManager` 的 `Cooling -> Idle` 一并停服并释放端口。

---

## 6. 现有代码精确改动清单

| 层次 | 目标文件 | 改动内容 |
| :--- | :--- | :--- |
| 依赖管理 | `Directory.Packages.props` | 新增 `<PackageVersion Include="Avalonia.Controls.WebView" Version="12.2.2" />`（仅在验证 AOT 通过后启用） |
| 控件项目 | `src/ZCode.Controls/ZCode.Controls.csproj` | 引用 `Avalonia.Controls.WebView`；保持 `<IsTrimmable>true</IsTrimmable>` |
| 领域契约 | `src/ZCode.Domain/Preview/HtmlPreviewContracts.cs`（新增） | 定义 `FilePreviewKind`、`HtmlPreviewCapabilities`、`HtmlPreviewDocument`、`HtmlPreviewEnginePreference` |
| 本地化 | `src/ZCode.Domain/Localization/AppStrings.cs` | 补齐工具提示/降级提示文案（如外部打开、脚本开关、WebKitGTK 缺失提示） |
| 静态预览服务 | `src/ZCode.Services/Preview/LocalPreviewStaticServer.cs`（新增） | 懒启动回环只读静态服务 + 内存未保存覆盖 + 路径越权/CSP 防护 |
| 控件与内核 | `src/ZCode.Controls/Preview/`（新增） | `IHtmlPreviewBackend`、`HtmlPreviewLeaseManager`、`NativeWebViewPreviewBackend`、`ExternalBrowserPreviewBackend`、`HtmlPreviewHost` |
| ViewModel | `src/ZCode.ViewModels/Shell/OpenFileTabViewModel.cs` | 将 `IsMarkdownFile` / `CanPreviewMarkdown` 扩展为 `PreviewKind`（保留既有属性别名避免破坏现有测试），新增 `IsHtmlFile` / `ShowHtmlPreview` / `AllowHtmlScripts` / `OpenInExternalBrowserCommand` |
| ViewModel | `src/ZCode.ViewModels/Shell/FileTreeViewModel.cs` | 通过已有 `_root()` 回调向 `OpenFileTabViewModel` 提供只读 `WorkspaceRoot`（供预览服务映射相对路径） |
| 视图 | `src/ZCode.App/Views/Shell/RightDrawerView.axaml` | 在 `Grid.Row="3"` 并列挂 `<controls:HtmlPreviewHost>`（与 `MarkdownHost` / `TextBox` 互斥可见），顶部工具栏复用现有 `fileModePill` 切换 Preview / Source，并在 HTML 模式下显示「外部打开」与「JS 开关」小图标 |
| 组合根 | `src/ZCode.App/Composition/AppComposition.cs` | 注册 `LocalPreviewStaticServer` 与 `HtmlPreviewLeaseManager`，并在 `DisposeAsync` 时统一回收 |
| 测试 | `src/ZCode.Tests/` & `src/ZCode.GuiTests/` | 1）`LocalPreviewStaticServer` 路径穿越/token/CSP/未保存覆盖单测；2）`OpenFileTabViewModel` HTML/MD 切换状态单测；3）`HtmlPreviewLeaseManager` 空闲 TTL 回收与降级单测（Headless 环境走 Mock/External backend，不依赖真实 WebView2） |

---

## 7. 电脑空闲后的分步验证清单

> 等负载降下来后，按以下顺序逐项推进，任何一步不达标都可即时切换备选内核（`litehtml` + SkiaSharp）：

1. **Step 1 — NativeAOT 兼容性探针（最优先，先确认风险）**
   - 确认 NuGet 上 `Avalonia.Controls.WebView` 与 `12.2.2` 精确匹配版本及依赖树（含 `scripts/audit-nuget.ps1` 审计）。
   - 在保持 `<BuiltInComInteropSupport>false</BuiltInComInteropSupport>` + `<TrimMode>full</TrimMode>` 的前提下试跑：
     ```powershell
     dotnet publish src/ZCode.App/ZCode.App.csproj -c Release -r win-x64 -p:PublishAot=true
     ```
   - 观察是否 0 AOT/Trim 告警、可执行文件增量大小是否可接受。若 `Avalonia.Controls.WebView` 触发 built-in COM 依赖，记录具体告警并评估备选方案（纯 `ComWrappers` 轻量 WebView2 封装，或切入 `litehtml` + SkiaSharp）。
2. **Step 2 — 落地内核无关底座（无 WebView 依赖也能先合入）**
   - 实现 `HtmlPreviewContracts` + `LocalPreviewStaticServer` + `OpenFileTabViewModel` 扩展 + `ExternalBrowserPreviewBackend` + 单元测试。
3. **Step 3 — 接入默认内核与懒回收**
   - 接入 `NativeWebViewPreviewBackend` + `HtmlPreviewLeaseManager` + `HtmlPreviewHost` + `RightDrawerView.axaml`。
4. **Step 4 — 性能与残留回归**
   - 复跑 `tools/e2e/perf-baseline.mjs` 验证：
     - 未打开 HTML 预览时：冷启首帧、空闲内存（~215 MB）无回归；
     - 打开 HTML 预览 → 关闭后等待 20s 回收：WebView 子进程完全退出、内存回落；
     - 退出应用后残留子进程数仍为 `0`。
