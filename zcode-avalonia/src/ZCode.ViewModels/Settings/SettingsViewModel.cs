using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.ViewModels.Shell;

namespace ZCode.ViewModels.Settings;

/// <summary>
/// Account / model / runtime settings window state. No Avalonia types: the window binds to it and
/// the browser is opened through <see cref="OpenBrowser"/> (the app passes a platform helper, so
/// no shell paths live in C#).
/// <para>
/// Reading (status/models/metrics) is pull-based; host metrics are polled on a timer while the
/// window is open (stopped on Dispose), and OAuth is the audited browser-polling flow:
/// <c>auth.start</c> → open <c>verificationUrl</c> → <c>auth.poll</c> until terminal.
/// </para>
/// </summary>

public sealed partial class SettingsViewModel : ObservableObject, IDisposable
{
    private readonly IHostConnection _host;

    private readonly IAuthModelService _auth;

    private readonly IUiDispatcher _dispatcher;

    private readonly Func<string?> _sessionId;

    private readonly int _metricsIntervalMs;

    private readonly ISettingsProviderService? _settingsProvider;

    private readonly ITelemetryService? _telemetry;

    private readonly Func<DateTimeOffset> _utcNow;

    private long _quotaGeneration;

    private CancellationTokenSource? _quotaCts;

    private CancellationTokenSource? _metricsCts;

    private CancellationTokenSource? _loginCts;

    private string? _provider;

    private int _disposed;

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>
    /// Tracks only auth-specific RPCs (status check, browser OAuth login, logout) so slow
    /// background settings sections (plugins/MCP/marketplace sync) never disable the Login button.
    /// </summary>
    [ObservableProperty]
    public partial bool IsAuthBusy { get; set; }

    [ObservableProperty]
    public partial bool SignedIn { get; set; }

    [ObservableProperty]
    public partial string Account { get; set; } = "未登录";

    [ObservableProperty]
    public partial string SelectedProvider { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string AuthStatusText { get; set; } = "未连接";

    [ObservableProperty]
    public partial string LoginPhase { get; set; } = "idle";

    public string LoginPhaseLabel => LoginPhase switch
    {
        "idle" => AppStrings.Pick("空闲", "Idle"),
        "pending" or "starting" or "waiting" or "logging_in" => AppStrings.Pick("登录中", "Signing in"),
        "signed-in" or "signed_in" or "authenticated" => AppStrings.Pick("已登录", "Signed in"),
        "cancelled" or "canceled" => AppStrings.Pick("已取消", "Cancelled"),
        "error" or "failed" => AppStrings.Pick("登录失败", "Sign-in failed"),
        _ => string.IsNullOrWhiteSpace(LoginPhase) ? AppStrings.Pick("空闲", "Idle") : LoginPhase,
    };

    public bool IsLoggingIn => LoginPhase is "pending" or "starting" or "waiting" or "logging_in";

    public bool CanShowLoginButton => !SignedIn && !IsLoggingIn;

    public bool CanShowCancelLoginButton => IsLoggingIn;

    public bool CanShowLogoutButton => SignedIn && !IsLoggingIn;

    /// <summary>Raised after any managed provider save/delete/toggle so MainViewModel refreshes models immediately.</summary>
    public event Action? ModelsChanged;

    [ObservableProperty]
    public partial string? VerificationUrl { get; set; }

    [ObservableProperty]
    public partial string MetricsText { get; set; } = "—";

    [ObservableProperty]
    public partial string AgentStateText { get; set; } = "agent cold";

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string GeneralSettingsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string SettingsPatchText { get; set; } = "{\n  \"replyLanguage\": \"zh-CN\"\n}";

    [ObservableProperty]
    public partial string SettingsStatusText { get; set; } = "通用设置未加载";

    /// <summary>Desktop notification switch (`setting.get/update` field `desktopNotifications`).</summary>
    [ObservableProperty]
    public partial bool DesktopNotificationsEnabled { get; set; } = true;

    [ObservableProperty]
    public partial string NotificationStatusText { get; set; } = "桌面通知：未加载";

    [ObservableProperty]
    public partial string UserInstructions { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UserInstructionsPath { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string UserInstructionsStatus { get; set; } = "用户指令未加载";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCreatingNewProvider))]
    public partial ProviderRowViewModel? SelectedManagedProvider { get; set; }

    /// <summary>No existing provider selected: the editor is creating a brand-new one.</summary>
    public bool IsCreatingNewProvider => SelectedManagedProvider is null;

    /// <summary>Curated common provider endpoints (OpenAI, Anthropic, DeepSeek, …).</summary>
    public IReadOnlyList<ProviderPreset> ProviderPresets => ProviderPresetCatalog.All;

    [ObservableProperty]
    public partial string? SelectedProviderPresetId { get; set; }

    [ObservableProperty]
    public partial string ProviderName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProviderBaseUrl { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProviderApiKey { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProviderModelId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string ProviderApiType { get; set; } = "openai-chat-completions";

    [ObservableProperty]
    public partial string ProviderContextWindow { get; set; } = "200000";

    [ObservableProperty]
    public partial string? SelectedProviderModel { get; set; }

    [ObservableProperty]
    public partial string ProviderStatusText { get; set; } = "Provider 未加载";

    // M6.4 workspace interaction preferences (DWF policy + reply language).
    [ObservableProperty]
    public partial bool DynamicWorkflowEnabled { get; set; }

    [ObservableProperty]
    public partial string DynamicWorkflowMode { get; set; } = "onDemand";

    [ObservableProperty]
    public partial bool AskUserQuestionAutoResolutionEnabled { get; set; }

    [ObservableProperty]
    public partial bool FullRetentionEnabled { get; set; }

    [ObservableProperty]
    public partial bool OffPeakToolEnabled { get; set; }

    [ObservableProperty]
    public partial int SelectedSectionIndex { get; set; }

    [ObservableProperty]
    public partial string SelectedPageKey { get; set; } = "appearance";

    [ObservableProperty]
    public partial string SettingsSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsSearching { get; set; }

    [ObservableProperty]
    public partial string SearchSummary { get; set; } = "输入关键词过滤设置项";

    private bool _syncingProviderModels;

    private bool _syncingSelectedProviderEnabled;

    [ObservableProperty]
    public partial string ProviderModelListText { get; set; } = "尚未拉取模型列表";

    [ObservableProperty]
    public partial string ProviderModelSearchQuery { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsApiKeyVisible { get; set; }

    [ObservableProperty]
    public partial bool IsFetchModelsPickerOpen { get; set; }

    [ObservableProperty]
    public partial bool IsAddModelPanelOpen { get; set; }

    [ObservableProperty]
    public partial string NewModelId { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewModelContextWindow { get; set; } = "200000";

    [ObservableProperty]
    public partial bool NewModelSupportsVision { get; set; }

    /// <summary>Reveals the Add Model 「高级」 sub-panel (display name, output cap, reasoning, modalities).</summary>
    [ObservableProperty]
    public partial bool IsNewModelAdvancedOpen { get; set; }

    [ObservableProperty]
    public partial string NewModelDisplayName { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewModelMaxOutputTokens { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NewModelReasoningLevelsText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool NewModelSupportsPdf { get; set; }

    [ObservableProperty]
    public partial bool NewModelSupportsAudio { get; set; }

    [ObservableProperty]
    public partial bool NewModelSupportsVideo { get; set; }

    [ObservableProperty]
    public partial bool NewModelSupportsToolCall { get; set; }

    [ObservableProperty]
    public partial bool NewModelSupportsJsonSchemaOutput { get; set; }

    [ObservableProperty]
    public partial bool NewModelSupportsNativeWebSearch { get; set; }

    [ObservableProperty]
    public partial bool NewModelSupportsMidConversationSystem { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewModelSmartConfigLabel))]
    public partial bool IsNewModelSmartConfigMatched { get; set; }

    /// <summary>Config source of the current Add-Model resolution (<c>"builtin"</c> | <c>"models.dev"</c>).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(NewModelSmartConfigLabel))]
    public partial string? NewModelSmartConfigSource { get; set; }

    public string NewModelSmartConfigLabel =>
        IsNewModelSmartConfigMatched && string.Equals(NewModelSmartConfigSource, "models.dev", StringComparison.Ordinal)
            ? "已匹配到智能配置 (models.dev)"
            : "已匹配到智能配置";

    [ObservableProperty]
    public partial bool SelectedProviderEnabled { get; set; } = true;

    /// <summary>M7.1 workbench layout (theme / status bar) shown by the Basics group.</summary>
    public WorkbenchLayoutViewModel? Layout { get; set; }

    /// <summary>M7.1 removed-project recycle bin shown by the Data &amp; Stats group.</summary>
    public ProjectDataViewModel? ProjectData { get; set; }

    public ObservableCollection<SettingsTopicViewModel> SearchResults { get; } = [];

    public ObservableCollection<string> ProviderModels { get; } = [];

    public ObservableCollection<SelectableProviderModelViewModel> SelectableProviderModels { get; } = [];

    public ObservableCollection<SelectableProviderModelViewModel> FilteredProviderModels { get; } = [];

    public ObservableCollection<ProviderModelRowViewModel> SelectedProviderModelRows { get; } = [];

    /// <summary>
    /// Optional destructive-action confirmation taking <c>(title, message)</c>. The shell wires it
    /// to a modal window; tests and headless hosts leave it null so destructive calls stay direct.
    /// </summary>
    public Func<string, string, Task<bool>>? ConfirmAsync { get; set; }

    public bool HasSelectedProviderModelRows => SelectedProviderModelRows.Count > 0;

    public bool HasProviderStatus => !string.IsNullOrWhiteSpace(ProviderStatusText);

    public bool HasSelectableProviderModels => SelectableProviderModels.Count > 0;

    public string ProviderModelSelectionSummary =>
        SelectableProviderModels.Count == 0
            ? "尚未拉取模型"
            : $"已选 {ParseModelIds(ProviderModelId).Count} 个 / 共 {SelectableProviderModels.Count} 个";

    public string[] ThemeModes { get; } = ["system", "light", "dark"];

    public string[] StatusBarStyles { get; } = ["default", "pill", "compact"];

    public LocalizedOption[] ThemeModeOptions { get; } =
    [
        new("system", "跟随系统"),
        new("light", "浅色"),
        new("dark", "深色"),
    ];

    public LocalizedOption[] LightCodeThemeOptions { get; } =
    [
        new("minimal-light", "Minimal Light"),
        new("github-light", "GitHub Light"),
        new("one-light", "One Light"),
        new("catppuccin-latte", "Catppuccin Latte"),
        new("solarized-light", "Solarized Light"),
    ];

    public LocalizedOption[] DarkCodeThemeOptions { get; } =
    [
        new("github-dark", "GitHub Dark"),
        new("one-dark", "One Dark Pro"),
        new("catppuccin-mocha", "Catppuccin Mocha"),
        new("dracula", "Dracula"),
        new("tokyo-night", "Tokyo Night"),
    ];

    public LocalizedOption[] StatusBarStyleOptions { get; } =
    [
        new("default", "默认"),
        new("pill", "胶囊"),
        new("compact", "紧凑"),
    ];

    public LocalizedOption[] ProviderApiTypeOptions { get; } =
    [
        new("openai-chat-completions", "OpenAI 兼容"),
        new("anthropic-messages", "Anthropic Messages"),
        new("openai-responses", "OpenAI Responses"),
    ];

    public string SelectedSectionTitle => SelectedSectionIndex switch
    {
        1 => "Agent 能力",
        2 => "数据与统计",
        _ => "基础设置",
    };

    public string SelectedPageTitle => SelectedPageKey switch
    {
        "appearance" => AppStrings.Pick("外观与工作台", "Appearance & Workspace"),
        "account" => AppStrings.Pick("账号与模型", "Account & Models"),
        "providers" => AppStrings.Pick("自定义 Provider", "Custom Providers"),
        "remote" => AppStrings.Pick("远端设备 (SSH)", "Remote Hosts (SSH)"),
        "notifications" => AppStrings.Pick("通知与系统偏好", "Notifications & System"),
        "shortcuts" => AppStrings.Pick("快捷键", "Shortcuts"),
        "instructions" => AppStrings.Pick("指令与记忆", "Instructions & Memory"),
        "mcp" => AppStrings.Pick("MCP 服务器", "MCP Servers"),
        "skills" => "Skills",
        "subagents" => "Subagents",
        "plugins" => AppStrings.Pick("插件管理", "Plugins"),
        "automation" => AppStrings.Pick("自动化与 Off-Peak", "Automation & Off-Peak"),
        "usage" => AppStrings.Pick("用量统计中心", "Usage & Cost"),
        "projects" => AppStrings.Pick("项目与回收站", "Projects & Trash"),
        "diagnostics" => AppStrings.Pick("诊断与日志", "Diagnostics & Logs"),
        _ => AppStrings.Pick("外观与工作台", "Appearance & Workspace"),
    };

    public string SelectedPageSubtitle => SelectedPageKey switch
    {
        "appearance" => AppStrings.Pick("主题明暗、界面语言、字号与代码样式，修改即时生效。", "Theme, UI language, typography, and code appearance applied immediately."),
        "account" => AppStrings.Pick("管理登录状态、认证 Provider 与当前会话可用模型。", "Manage sign-in state, auth provider, and available session models."),
        "providers" => AppStrings.Pick("配置个人兼容 API Provider、密钥与模型列表。", "Configure custom compatible API providers, keys, and model catalogs."),
        "remote" => AppStrings.Pick("管理 SSH 远端主机、连接状态与自动重连偏好。", "Manage SSH remote hosts, connection state, and auto-reconnect."),
        "notifications" => AppStrings.Pick("桌面通知、动态工作流偏好与外部编辑器。", "Desktop notifications, workflow preferences, and external editors."),
        "shortcuts" => AppStrings.Pick("常用全局与工作台键盘快捷键速查。", "Customize global and workbench keyboard shortcuts."),
        "instructions" => AppStrings.Pick("编辑用户级 AGENTS.md 指令与本地 Markdown 记忆。", "Edit user-level AGENTS.md instructions and local Markdown memory."),
        "mcp" => AppStrings.Pick("管理全局与项目作用域的 Model Context Protocol 服务器。", "Manage global and project-scoped MCP servers."),
        "skills" => AppStrings.Pick("查看、编辑与启停可复用的 Agent 技能包。", "Inspect, edit, and toggle reusable agent skill packs."),
        "subagents" => AppStrings.Pick("配置自定义子代理与内置子代理模型覆盖。", "Configure custom subagents and built-in subagent model overrides."),
        "plugins" => AppStrings.Pick("管理已安装插件、市场来源与信任根目录。", "Manage installed plugins, marketplaces, and trusted roots."),
        "automation" => AppStrings.Pick("低峰时段后台任务与 AskUser 自动解析偏好。", "Scheduled tasks and off-peak automation preferences."),
        "usage" => AppStrings.Pick("本地只读统计：Token 用量、缓存、速率、费用、分布与导出。", "Local token usage, cache hits, speed, cost breakdown, and export."),
        "projects" => AppStrings.Pick("恢复已移除的项目或清理 ZCode 侧的会话与索引数据。", "Restore removed projects or purge local ZCode session metadata."),
        "diagnostics" => AppStrings.Pick("浏览崩溃报告并导出脱敏诊断快照。", "Inspect crash reports and export sanitized diagnostic snapshots."),
        _ => AppStrings.Pick("主题明暗、界面语言、字号与代码样式，修改即时生效。", "Theme, UI language, typography, and code appearance applied immediately."),
    };

    public void RefreshLocalizedLabels()
    {
        OnPropertyChanged(nameof(LoginPhaseLabel));
        OnPropertyChanged(nameof(SelectedPageTitle));
        OnPropertyChanged(nameof(SelectedPageSubtitle));
        OnPropertyChanged(nameof(SessionLabel));
    }

    public bool IsBasicsSection => SelectedSectionIndex == 0;

    public bool IsAgentSection => SelectedSectionIndex == 1;

    public bool IsDataSection => SelectedSectionIndex == 2;

    public bool IsBasicsVisible => !IsSearching && IsBasicsSection;

    public bool IsAgentVisible => !IsSearching && IsAgentSection;

    public bool IsDataVisible => !IsSearching && IsDataSection;

    // Individual sub-page active flags (only ONE renders at a time).
    public bool IsAppearancePage => SelectedPageKey == "appearance";

    public bool IsAccountPage => SelectedPageKey == "account";

    public bool IsProvidersPage => SelectedPageKey == "providers";

    public bool IsRemotePage => SelectedPageKey == "remote";

    public bool IsNotificationsPage => SelectedPageKey == "notifications";

    public bool IsShortcutsPage => SelectedPageKey == "shortcuts";

    public bool IsInstructionsPage => SelectedPageKey == "instructions";

    public bool IsMcpPage => SelectedPageKey == "mcp";

    public bool IsSkillsPage => SelectedPageKey == "skills";

    public bool IsSubagentsPage => SelectedPageKey == "subagents";

    public bool IsProjectsPage => SelectedPageKey == "projects";

    public bool IsDiagnosticsPage => SelectedPageKey == "diagnostics";

    // Real-time left-rail nav filtering flags.
    private static readonly (string Key, int Group, string Title, string Keywords)[] NavCatalog =
    [
        ("appearance", 0, "外观与工作台", "外观 主题 明暗 跟随系统 状态条 样式 显示 指标 布局 theme appearance statusbar"),
        ("account", 0, "账号与模型", "账号 登录 退出 oauth auth 模型 目录 可用 account model"),
        ("providers", 0, "自定义 Provider", "provider api key base url 个人 模型 拉取 协议 openai anthropic"),
        ("remote", 0, "远端设备 (SSH)", "ssh 远端 主机 设备 连接 自动重连 remote web 本地 网页 手机 局域网 tailscale lan 远程 控制"),
        ("notifications", 0, "通知与系统偏好", "通知 桌面 系统 偏好 编辑器 文件管理器 动态工作流 dwf 回复语言 notifications editor"),
        ("shortcuts", 0, "快捷键", "快捷键 ctrl 命令面板 侧栏 终端 键盘 shortcut keybinding"),
        ("instructions", 1, "指令与记忆", "用户指令 agents.md 规则 提示词 记忆 memory markdown 作用域 instructions"),
        ("subagents", 1, "Subagents", "subagents 子代理 工具 模型覆盖"),
        ("projects", 2, "项目与回收站", "项目 回收站 恢复 删除 数据 清理 project trash recycle"),
        ("diagnostics", 2, "诊断与日志", "诊断 崩溃 日志 脱敏 快照 导出 diagnostics log crash"),
    ];

    public bool ShowNavAppearance => IsNavKeyVisible("appearance");

    public bool ShowNavAccount => IsNavKeyVisible("account");

    public bool ShowNavProviders => IsNavKeyVisible("providers");

    public bool ShowNavRemote => IsNavKeyVisible("remote");

    public bool ShowNavNotifications => IsNavKeyVisible("notifications");

    public bool ShowNavShortcuts => IsNavKeyVisible("shortcuts");

    public bool ShowNavInstructions => IsNavKeyVisible("instructions");

    public bool ShowNavMcp => false;

    public bool ShowNavSkills => false;

    public bool ShowNavSubagents => IsNavKeyVisible("subagents");

    public bool ShowNavProjects => IsNavKeyVisible("projects");

    public bool ShowNavDiagnostics => IsNavKeyVisible("diagnostics");

    public bool ShowGroupBasics => ShowNavAppearance || ShowNavAccount || ShowNavProviders || ShowNavRemote || ShowNavNotifications || ShowNavShortcuts;

    public bool ShowGroupAgent => ShowNavInstructions || ShowNavSubagents;

    public bool ShowGroupData => ShowNavProjects || ShowNavDiagnostics;

    public bool HasAnyNavMatch => ShowGroupBasics || ShowGroupAgent || ShowGroupData;

    private bool IsNavKeyVisible(string key)
    {
        var query = SettingsSearchQuery.Trim();
        if (query.Length == 0) return true;
        foreach (var entry in NavCatalog)
        {
            if (entry.Key != key) continue;
            var groupName = entry.Group switch { 1 => "agent 能力", 2 => "数据与统计", _ => "基础设置" };
            var haystack = (entry.Title + " " + groupName + " " + entry.Keywords).ToLowerInvariant();
            foreach (var token in query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!haystack.Contains(token, StringComparison.Ordinal)) return false;
            }
            return true;
        }
        return false;
    }

    private static string NormalizePageKey(string? section) =>
        (section ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "appearance" or "basics" or "basic" or "general" or "theme" => "appearance",
            "account" or "auth" or "login" or "models" or "model" => "account",
            "providers" or "provider" => "providers",
            "remote" or "ssh" => "remote",
            "notifications" or "notification" or "preferences" or "system" => "notifications",
            "shortcuts" or "shortcut" or "keybindings" => "shortcuts",
            "instructions" or "agent" or "capabilities" or "memory" => "instructions",
            "mcp" or "skills" or "skill" => "instructions",
            "subagents" or "subagent" => "subagents",
            "plugins" or "plugin" => "plugins",
            "automation" or "offpeak" or "off-peak" => "automation",
            "usage" or "data" or "stats" or "statistics" => "usage",
            "projects" or "project" or "trash" or "recycle" => "projects",
            "diagnostics" or "diagnostic" or "logs" or "log" => "diagnostics",
            _ => "appearance",
        };

    private static int GroupIndexForPage(string pageKey) => pageKey switch
    {
        "instructions" or "mcp" or "skills" or "subagents" or "plugins" or "automation" => 1,
        "usage" or "projects" or "diagnostics" => 2,
        _ => 0,
    };

    private bool _syncingNav;

    partial void OnSelectedSectionIndexChanged(int value)
    {
        if (_syncingNav) return;
        _syncingNav = true;
        try
        {
            var expectedGroup = GroupIndexForPage(SelectedPageKey);
            if (expectedGroup != value)
            {
                SelectedPageKey = value switch
                {
                    1 => "instructions",
                    2 => "usage",
                    _ => "appearance",
                };
            }
            if (IsSearching) SettingsSearchQuery = string.Empty;
        }
        finally
        {
            _syncingNav = false;
        }
        OnPropertyChanged(nameof(SelectedSectionTitle));
        NotifySectionVisibility();
    }

    partial void OnSelectedPageKeyChanged(string value)
    {
        if (!string.Equals(value, "shortcuts", StringComparison.Ordinal))
        {
            Shortcuts.CancelRecording();
        }
        if (!_syncingNav)
        {
            _syncingNav = true;
            try
            {
                SelectedSectionIndex = GroupIndexForPage(value);
            }
            finally
            {
                _syncingNav = false;
            }
        }
        OnPropertyChanged(nameof(SelectedSectionTitle));
        OnPropertyChanged(nameof(SelectedPageTitle));
        OnPropertyChanged(nameof(SelectedPageSubtitle));
        NotifySectionVisibility();
    }

    partial void OnSettingsSearchQueryChanged(string value) => ApplySearch();

    private void NotifySectionVisibility()
    {
        OnPropertyChanged(nameof(IsBasicsSection));
        OnPropertyChanged(nameof(IsAgentSection));
        OnPropertyChanged(nameof(IsDataSection));
        OnPropertyChanged(nameof(IsBasicsVisible));
        OnPropertyChanged(nameof(IsAgentVisible));
        OnPropertyChanged(nameof(IsDataVisible));

        OnPropertyChanged(nameof(IsAppearancePage));
        OnPropertyChanged(nameof(IsAccountPage));
        OnPropertyChanged(nameof(IsProvidersPage));
        OnPropertyChanged(nameof(IsRemotePage));
        OnPropertyChanged(nameof(IsNotificationsPage));
        OnPropertyChanged(nameof(IsShortcutsPage));
        OnPropertyChanged(nameof(IsInstructionsPage));
        OnPropertyChanged(nameof(IsMcpPage));
        OnPropertyChanged(nameof(IsSkillsPage));
        OnPropertyChanged(nameof(IsSubagentsPage));
        OnPropertyChanged(nameof(IsProjectsPage));
        OnPropertyChanged(nameof(IsDiagnosticsPage));
    }

    private void NotifyNavFilter()
    {
        OnPropertyChanged(nameof(ShowNavAppearance));
        OnPropertyChanged(nameof(ShowNavAccount));
        OnPropertyChanged(nameof(ShowNavProviders));
        OnPropertyChanged(nameof(ShowNavRemote));
        OnPropertyChanged(nameof(ShowNavNotifications));
        OnPropertyChanged(nameof(ShowNavShortcuts));
        OnPropertyChanged(nameof(ShowNavInstructions));
        OnPropertyChanged(nameof(ShowNavMcp));
        OnPropertyChanged(nameof(ShowNavSkills));
        OnPropertyChanged(nameof(ShowNavSubagents));
        OnPropertyChanged(nameof(ShowNavProjects));
        OnPropertyChanged(nameof(ShowNavDiagnostics));
        OnPropertyChanged(nameof(ShowGroupBasics));
        OnPropertyChanged(nameof(ShowGroupAgent));
        OnPropertyChanged(nameof(ShowGroupData));
        OnPropertyChanged(nameof(HasAnyNavMatch));
    }

    private void ApplySearch()
    {
        var query = SettingsSearchQuery.Trim();
        IsSearching = query.Length > 0;
        SearchResults.Clear();
        NotifyNavFilter();

        if (!IsSearching)
        {
            SearchSummary = "输入关键词过滤设置项";
            NotifySectionVisibility();
            return;
        }

        foreach (var topic in BuildTopics())
        {
            if (topic.Matches(query)) SearchResults.Add(topic);
        }

        // Auto-select the first visible matching sub-page so the content area updates live.
        foreach (var entry in NavCatalog)
        {
            if (IsNavKeyVisible(entry.Key))
            {
                if (!IsNavKeyVisible(SelectedPageKey))
                {
                    _syncingNav = true;
                    try
                    {
                        SelectedPageKey = entry.Key;
                        SelectedSectionIndex = entry.Group;
                    }
                    finally
                    {
                        _syncingNav = false;
                    }
                }
                break;
            }
        }

        SearchSummary = SearchResults.Count == 0
            ? $"“{query}” 没有匹配的设置项"
            : $"“{query}” 匹配 {SearchResults.Count} 个设置项";
        NotifySectionVisibility();
    }

    /// <summary>Navigate to a group or sub-page (clears the active search).</summary>
    [RelayCommand]
    public void SelectSection(string? section)
    {
        var pageKey = NormalizePageKey(section);
        _syncingNav = true;
        try
        {
            SelectedPageKey = pageKey;
            SelectedSectionIndex = GroupIndexForPage(pageKey);
            SettingsSearchQuery = string.Empty;
        }
        finally
        {
            _syncingNav = false;
        }
        OnPropertyChanged(nameof(SelectedSectionTitle));
        OnPropertyChanged(nameof(SelectedPageTitle));
        OnPropertyChanged(nameof(SelectedPageSubtitle));
        NotifyNavFilter();
        NotifySectionVisibility();
    }

    /// <summary>Switch active sub-page from the left nav rail without dropping the current filter.</summary>
    [RelayCommand]
    public void SelectPage(string? pageKey)
    {
        var normalized = NormalizePageKey(pageKey);
        _syncingNav = true;
        try
        {
            SelectedPageKey = normalized;
            SelectedSectionIndex = GroupIndexForPage(normalized);
        }
        finally
        {
            _syncingNav = false;
        }
        OnPropertyChanged(nameof(SelectedSectionTitle));
        OnPropertyChanged(nameof(SelectedPageTitle));
        OnPropertyChanged(nameof(SelectedPageSubtitle));
        NotifySectionVisibility();
    }

    private IEnumerable<SettingsTopicViewModel> BuildTopics()
    {
        void Go(string page) => SelectSection(page);

        yield return new SettingsTopicViewModel("外观与主题", "基础设置", "主题 明暗 跟随系统 状态条 样式",
            "IconSliders", new RelayCommand(() => Go("appearance")));
        yield return new SettingsTopicViewModel("状态条与显示", "基础设置", "状态条 显示 指标 内存 git 上下文",
            "IconSliders", new RelayCommand(() => Go("appearance")));
        yield return new SettingsTopicViewModel("账号与登录", "基础设置", "账号 oauth 登录 退出 provider",
            "IconUser", new RelayCommand(() => Go("account")));
        yield return new SettingsTopicViewModel("模型目录", "基础设置", "模型 选择 可用 会话 model",
            "IconUser", new RelayCommand(() => Go("account")));
        yield return new SettingsTopicViewModel("Provider 与个人模型", "基础设置", "provider api key base url 拉取模型",
            "IconKey", new RelayCommand(() => Go("providers")));
        yield return new SettingsTopicViewModel("远端设备 (SSH)", "基础设置", "ssh 主机 远端 项目 连接",
            "IconServer", new RelayCommand(() => Go("remote")));
        yield return new SettingsTopicViewModel("本地 Web 远程控制 (局域网 / Tailscale)", "基础设置", "web 远程 局域网 tailscale lan 手机 网页 控制 令牌",
            "IconSmartphone", new RelayCommand(() => Go("remote")));
        yield return new SettingsTopicViewModel("通知与系统偏好", "基础设置", "通知 桌面 编辑器 文件管理器 动态工作流 回复语言",
            "IconBell", new RelayCommand(() => Go("notifications")));
        yield return new SettingsTopicViewModel("快捷键总览", "基础设置", "快捷键 ctrl 命令面板 侧栏 终端",
            "IconCommand", new RelayCommand(() => Go("shortcuts")));
        yield return new SettingsTopicViewModel("用户指令 (AGENTS.md)", "Agent 能力", "用户指令 agents.md 规则 提示词",
            "IconBookOpen", new RelayCommand(() => Go("instructions")));
        yield return new SettingsTopicViewModel("记忆 (Memory)", "Agent 能力", "记忆 memory markdown 作用域",
            "IconBookOpen", new RelayCommand(() => Go("instructions")));
        yield return new SettingsTopicViewModel("Subagents 子代理", "Agent 能力", "subagents 子代理 工具 模型覆盖",
            "IconCpu", new RelayCommand(() => Go("subagents")));
        yield return new SettingsTopicViewModel("插件 (Plugins)", "Agent 能力", "插件 plugins 市场 安装 配置",
            "IconPackage", new RelayCommand(() => Go("plugins")));
        yield return new SettingsTopicViewModel("自动化与 Off-Peak", "Agent 能力", "自动化 offpeak 定时 低峰 偏好",
            "IconClock", new RelayCommand(() => Go("automation")));
        yield return new SettingsTopicViewModel("用量与统计详情", "数据与统计", "统计 用量 token 费用 模型 会话 项目 趋势 工具 导出 csv json",
            "IconBarChart", new RelayCommand(() => Go("usage")));
        yield return new SettingsTopicViewModel("项目数据与回收站", "数据与统计", "项目 回收站 恢复 删除 数据",
            "IconTrash", new RelayCommand(() => Go("projects")));
        yield return new SettingsTopicViewModel("诊断与脱敏日志", "数据与统计", "诊断 崩溃 日志 脱敏 导出",
            "IconActivity", new RelayCommand(() => Go("diagnostics")));
    }

    public string[] DynamicWorkflowModes { get; } = ["disabled", "onDemand", "alwaysOn"];

    [ObservableProperty]
    public partial string ReplyLanguage { get; set; } = "—";

    [ObservableProperty]
    public partial string WorkspacePreferencesStatusText { get; set; } = "工作区偏好未加载";

    public SettingsViewModel(
        IHostConnection host,
        IAuthModelService auth,
        Func<string?> sessionId,
        SettingsFeatureServices? features = null,
        IUiDispatcher? dispatcher = null,
        int metricsIntervalMs = 2000,
        AutonomousPermissionGate? decisionGate = null)
    {
        features ??= SettingsFeatureServices.Empty;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _metricsIntervalMs = Math.Clamp(metricsIntervalMs, 500, 60_000);
        _settingsProvider = features.SettingsProvider;
        _telemetry = features.Telemetry;
        _utcNow = features.UtcNow ?? (() => DateTimeOffset.UtcNow);
        ProviderStatusText = features.SettingsProvider is null
            ? "本地服务未就绪（Provider 管理不可用）"
            : "Provider 未加载";
        Mcp = new McpViewModel(features.Mcp);
        Skills = new SkillsViewModel(features.Skills);
        Subagents = new SubagentsViewModel(features.Subagents);
        UsageDetail = new UsageDetailViewModel(features.Telemetry, _sessionId,
            () => ActiveWorkspacePath?.Invoke(), () => Models);
        Remote = new RemoteDevicesViewModel(features.Remote, _dispatcher);
        WebRemote = new LocalWebRemoteViewModel(features.LocalWebRemote, _dispatcher);
        Plugins = new PluginsViewModel(features.Plugins, () => ActiveWorkspacePath?.Invoke(),
            features.ClientPlugins, decisionGate, _dispatcher, features.OfficialMarketplaceCatalog, _utcNow);
        Memory = new MemoryViewModel(features.Memory, () => ActiveWorkspacePath?.Invoke());
        Diagnostics = new DiagnosticsViewModel(features.Diagnostics);
        SystemEditors = new SystemEditorsViewModel(features.SystemEditors);
        Shortcuts = new ShortcutsViewModel();
        Automation = new AutomationOffPeakViewModel(features.AutomationOffPeak);
        _preferences = features.WorkspacePreferences;
        WorkspacePreferencesStatusText = features.WorkspacePreferences is null
            ? "本地服务未就绪（工作区偏好不可用）"
            : "工作区偏好未加载";
    }

    /// <summary>Workspace the plugin page reads trust state from (set by the shell).</summary>
    public Func<string?>? ActiveWorkspacePath { get; set; }

    public McpViewModel Mcp { get; }

    public SkillsViewModel Skills { get; }

    public SubagentsViewModel Subagents { get; }

    /// <summary>M7.0b/M7.1 local read-only Data &amp; Stats center.</summary>
    public UsageDetailViewModel UsageDetail { get; }

    public RemoteDevicesViewModel Remote { get; }

    public LocalWebRemoteViewModel WebRemote { get; }

    public PluginsViewModel Plugins { get; }

    public MemoryViewModel Memory { get; }

    public DiagnosticsViewModel Diagnostics { get; }

    public SystemEditorsViewModel SystemEditors { get; }

    /// <summary>Customizable, persisted keyboard shortcuts (dispatched by the shell window).</summary>
    public ShortcutsViewModel Shortcuts { get; }

    /// <summary>Automation / Off-Peak management surface (also rendered by the standalone Automation workspace).</summary>
    public AutomationOffPeakViewModel Automation { get; }

    /// <summary>Raised after <see cref="Models"/> refresh so other surfaces can sync friendly model pickers.</summary>
    public event Action<IReadOnlyList<ModelDescriptor>>? SettingsModelCatalogChanged;

    private readonly IWorkspacePreferencesService? _preferences;

    public ObservableCollection<AuthProviderViewModel> Providers { get; } = [];

    public ObservableCollection<ModelDescriptor> Models { get; } = [];

    public ObservableCollection<ProviderRowViewModel> ManagedProviders { get; } = [];

    /// <summary>Official Coding Plan quota windows (5-hour / weekly / monthly tools).</summary>
    public ObservableCollection<CodingPlanQuotaWindowViewModel> CodingPlanQuotaWindows { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCodingPlanPlanName))]
    public partial string CodingPlanPlanName { get; set; } = string.Empty;

    /// <summary><c>""</c> before the first read; then <c>ok</c> | <c>unauthenticated</c> | …</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowCodingPlanQuotaCard))]
    public partial string CodingPlanQuotaStatus { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasCodingPlanQuotaMessage))]
    public partial string CodingPlanQuotaMessage { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanRefreshCodingPlanQuota))]
    public partial bool IsLoadingCodingPlanQuota { get; set; }

    public bool HasCodingPlanPlanName => !string.IsNullOrWhiteSpace(CodingPlanPlanName);

    public bool HasCodingPlanQuotaMessage => !string.IsNullOrWhiteSpace(CodingPlanQuotaMessage);

    public bool HasCodingPlanQuotaWindows => CodingPlanQuotaWindows.Count > 0;

    public bool CanRefreshCodingPlanQuota => !IsLoadingCodingPlanQuota;

    /// <summary>
    /// The card only exists for a signed-in user whose quota was not reported as unauthenticated:
    /// unauthenticated and pure custom-API users see zero change on the page.
    /// </summary>
    public bool ShowCodingPlanQuotaCard =>
        SignedIn && !string.Equals(CodingPlanQuotaStatus, CodingPlanQuotaClientStatusUnauthenticated,
            StringComparison.Ordinal);

    private const string CodingPlanQuotaClientStatusUnauthenticated = "unauthenticated";
    private const string CodingPlanNoPlanMessage = "当前账号未开通 Coding Plan 套餐";
    private const string CodingPlanUnavailableMessage = "暂时无法读取套餐额度，可点击刷新重试";

    public bool HasSettingsProvider => _settingsProvider is not null;

    /// <summary>Opens a URL with the platform browser (set by the app; never a shell command).</summary>
    public Func<string, Task>? OpenBrowser { get; set; }

    /// <summary>
    /// Status line under the settings navigation. Internal session ids (`sess_…`) are debug data:
    /// the product surface only says whether a session is active.
    /// </summary>
    public string SessionLabel => _sessionId() is { Length: > 0 }
        ? AppStrings.Pick("当前会话已连接", "Session connected")
        : AppStrings.Pick("未创建会话", "No active session");

    /// <summary>Read status, model catalog and one metrics snapshot.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (IsBusy) return;
        IsBusy = true;
        IsAuthBusy = true;
        Error = null;
        try
        {
            AuthStatus? status = null;
            try
            {
                status = await _auth.GetStatusAsync(ct);
                ApplyStatus(status, autoRefreshQuota: false);
            }
            finally
            {
                // Release the Login button and Provider picker immediately once auth status lands.
                IsAuthBusy = false;
            }

            if (status is { SignedIn: true })
            {
                await RefreshCodingPlanQuotaAsync(ct);
            }

            var models = await _auth.ListModelsAsync(_sessionId(), ct);
            Models.Clear();
            foreach (var model in models) Models.Add(model);
            SyncAvailableModelChoices();

            await RefreshMetricsAsync(ct);
            StartMetricsPolling();

            if (_settingsProvider is not null)
            {
                await LoadGeneralSettingsAsync(ct);
                await LoadUserInstructionsAsync(ct);
                await LoadManagedProvidersAsync(ct);
            }

            // M5.2 management tabs: load concurrently so a slow marketplace/network call never
            // holds up unrelated settings tabs or blocks the user from clicking Login.
            await Task.WhenAll(
                Mcp.LoadAsync(ct),
                Skills.LoadAsync(ct),
                Subagents.LoadAsync(ct),
                Remote.LoadAsync(ct),
                Plugins.LoadAsync(ct));
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AuthStatusText = "读取账号状态失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>Start (or restart) the <c>host.metrics</c> poll while the window is open.</summary>
    public void StartMetricsPolling()
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _metricsCts?.Cancel();
        _metricsCts?.Dispose();
        var cts = new CancellationTokenSource();
        _metricsCts = cts;
        _ = PollMetricsAsync(cts.Token);
    }

    /// <summary>Stop the <c>host.metrics</c> poll when settings is closed or hidden.</summary>
    public void StopMetricsPolling()
    {
        _metricsCts?.Cancel();
        _metricsCts?.Dispose();
        _metricsCts = null;
    }

    private async Task PollMetricsAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(_metricsIntervalMs));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                await RefreshMetricsAsync(ct);
            }
        }
        catch (OperationCanceledException)
        {
            // Window closed / polling restarted.
        }
    }

    private async Task RefreshMetricsAsync(CancellationToken ct)
    {
        try
        {
            var metrics = await _host.GetMetricsAsync(ct);
            _dispatcher.Post(() =>
            {
                var rss = metrics.HostdRssMb is { } value ? $"{value:0.0} MB" : "—";
                var priv = metrics.HostdPrivateMb is { } privateValue ? $"{privateValue:0.0} MB" : "—";
                MetricsText =
                    $"服务 pid {_host.Info.Pid} · RSS {rss} · private {priv} · " +
                    $"threads {metrics.HostdThreads?.ToString() ?? "—"} · " +
                    $"uptime {TimeSpan.FromMilliseconds(metrics.HostdUptimeMs):mm\\:ss}";
                AgentStateText = metrics.Agent.State switch
                {
                    AgentState.Ready =>
                        $"agent ready · pid {metrics.Agent.Pid?.ToString() ?? "—"} · {metrics.Agent.RssMb:0} MB · {metrics.Agent.Workspaces} workspace",
                    AgentState.Starting => "agent starting…",
                    AgentState.Degraded => "agent degraded",
                    AgentState.Exited => "agent exited",
                    _ => "agent cold",
                };
            });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _dispatcher.Post(() => MetricsText = "读取 host.metrics 失败：" + ex.Message);
        }
    }

    // ---- M5.1: general settings / user instructions / personal providers ----

    [RelayCommand]
    public async Task LoadGeneralSettingsAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            SettingsStatusText = "本地服务未就绪（设置不可用）";
            return;
        }
        try
        {
            var result = await _settingsProvider.GetSettingsAsync(ct: ct);
            GeneralSettingsText = JsonSerializer.Serialize(result.Settings, ZCodeJson.Info<JsonElement>());
            SettingsStatusText = $"设置已加载 · revision {result.Revision}";
            ApplyNotificationSetting(result.Settings);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            SettingsStatusText = "读取设置失败：" + ex.Message;
        }
    }

    private void ApplyNotificationSetting(JsonElement settings)
    {
        if (settings.ValueKind != JsonValueKind.Object ||
            !settings.TryGetProperty("desktopNotifications", out var value))
        {
            DesktopNotificationsEnabled = true;
            NotificationStatusText = "桌面通知：默认开启";
            return;
        }

        DesktopNotificationsEnabled = value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => true,
        };
        NotificationStatusText = DesktopNotificationsEnabled ? "桌面通知：开启" : "桌面通知：关闭";
    }

    /// <summary>Persist the notification switch through the official settings file.</summary>
    [RelayCommand]
    public async Task SaveNotificationSettingAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            NotificationStatusText = "本地服务未就绪（通知设置不可用）";
            return;
        }

        try
        {
            var patch = new Dictionary<string, JsonElement>(StringComparer.Ordinal)
            {
                ["desktopNotifications"] = ZCodeJson.SerializeToElement(DesktopNotificationsEnabled),
            };
            var result = await _settingsProvider.UpdateSettingsAsync(patch, ct: ct);
            GeneralSettingsText = JsonSerializer.Serialize(result.Settings, ZCodeJson.Info<JsonElement>());
            NotificationStatusText = DesktopNotificationsEnabled
                ? "桌面通知：已开启"
                : "桌面通知：已关闭";
            SettingsStatusText = $"通知设置已保存 · revision {result.Revision}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            NotificationStatusText = "保存通知设置失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task ApplySettingsPatchAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            SettingsStatusText = "本地服务未就绪（设置不可用）";
            return;
        }
        Dictionary<string, JsonElement> patch;
        try
        {
            using var document = JsonDocument.Parse(
                string.IsNullOrWhiteSpace(SettingsPatchText) ? "{}" : SettingsPatchText);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("补丁必须是 JSON 对象");
            }
            patch = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
            foreach (var property in document.RootElement.EnumerateObject())
            {
                patch[property.Name] = property.Value.Clone();
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            SettingsStatusText = "补丁 JSON 无效：" + ex.Message;
            return;
        }

        try
        {
            var result = await _settingsProvider.UpdateSettingsAsync(patch, ct: ct);
            GeneralSettingsText = JsonSerializer.Serialize(result.Settings, ZCodeJson.Info<JsonElement>());
            SettingsStatusText = $"设置已更新（{patch.Count} 个字段）· revision {result.Revision}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            SettingsStatusText = "更新设置失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task LoadUserInstructionsAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            UserInstructionsStatus = "本地服务未就绪（用户指令不可用）";
            return;
        }
        try
        {
            var result = await _settingsProvider.GetUserInstructionsAsync(ct: ct);
            UserInstructions = result.Content;
            UserInstructionsPath = result.Path;
            UserInstructionsStatus = result.Exists ? "已加载 AGENTS.md" : "尚无用户指令（保存后创建 AGENTS.md）";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            UserInstructionsStatus = "读取用户指令失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task SaveUserInstructionsAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            UserInstructionsStatus = "本地服务未就绪（用户指令不可用）";
            return;
        }
        try
        {
            var result = await _settingsProvider.SaveUserInstructionsAsync(UserInstructions, ct: ct);
            UserInstructionsPath = result.Path;
            UserInstructionsStatus = $"已保存用户指令 · {result.Content.Length} 字符";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            UserInstructionsStatus = "保存用户指令失败：" + ex.Message;
        }
    }

    /// <summary>Persist workspace interaction / DWF preferences and read the reply language.</summary>
    [RelayCommand]
    public async Task SaveWorkspacePreferencesAsync(CancellationToken ct = default)
    {
        if (_preferences is null) return;
        IsBusy = true;
        try
        {
            var result = await _preferences.UpdateAsync(new WorkspacePreferencesParams
            {
                WorkspacePath = ActiveWorkspacePath?.Invoke(),
                SessionId = _sessionId(),
                AskUserQuestionAutoResolutionEnabled = AskUserQuestionAutoResolutionEnabled,
                FullRetentionEnabled = FullRetentionEnabled,
                OffPeakToolEnabled = OffPeakToolEnabled,
                DynamicWorkflowEnabled = DynamicWorkflowEnabled,
                DynamicWorkflowMode = DynamicWorkflowMode,
            }, ct).ConfigureAwait(true);
            ReplyLanguage = result.ReplyLanguage ?? "—";
            WorkspacePreferencesStatusText = result.Applied.Length == 0
                ? "没有可应用的偏好"
                : "已更新：" + string.Join(", ", result.Applied) +
                  (result.ReplyLanguage is null ? string.Empty : $" · 回复语言 {result.ReplyLanguage}");
        }
        catch (Exception ex)
        {
            WorkspacePreferencesStatusText = "工作区偏好更新失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Shortcuts.CancelRecording();
        _metricsCts?.Cancel();
        _metricsCts?.Dispose();
        _metricsCts = null;
        CancelLogin();
        CancelQuotaRequest();
        Plugins.Dispose();
        Remote.Dispose();
        WebRemote.Dispose();
    }
}
