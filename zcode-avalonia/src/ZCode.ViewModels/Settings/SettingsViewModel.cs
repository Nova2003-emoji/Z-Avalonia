using System.Collections.ObjectModel;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Json;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Services;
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

    private CancellationTokenSource? _metricsCts;
    private CancellationTokenSource? _loginCts;
    private string? _provider;
    private int _disposed;

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _signedIn;

    [ObservableProperty]
    private string _account = "未登录";

    [ObservableProperty]
    private string _selectedProvider = string.Empty;

    [ObservableProperty]
    private string _authStatusText = "未连接";

    [ObservableProperty]
    private string _loginPhase = "idle";

    public string LoginPhaseLabel => LoginPhase switch
    {
        "idle" => "空闲",
        "pending" or "starting" or "waiting" or "logging_in" => "登录中",
        "signed-in" or "signed_in" or "authenticated" => "已登录",
        "cancelled" or "canceled" => "已取消",
        "error" or "failed" => "登录失败",
        _ => string.IsNullOrWhiteSpace(LoginPhase) ? "空闲" : LoginPhase,
    };

    public bool IsLoggingIn => LoginPhase is "pending" or "starting" or "waiting" or "logging_in";
    public bool CanShowLoginButton => !SignedIn && !IsLoggingIn;
    public bool CanShowCancelLoginButton => IsLoggingIn;
    public bool CanShowLogoutButton => SignedIn && !IsLoggingIn;

    partial void OnSignedInChanged(bool value)
    {
        OnPropertyChanged(nameof(CanShowLoginButton));
        OnPropertyChanged(nameof(CanShowCancelLoginButton));
        OnPropertyChanged(nameof(CanShowLogoutButton));
    }

    partial void OnLoginPhaseChanged(string value)
    {
        OnPropertyChanged(nameof(LoginPhaseLabel));
        OnPropertyChanged(nameof(IsLoggingIn));
        OnPropertyChanged(nameof(CanShowLoginButton));
        OnPropertyChanged(nameof(CanShowCancelLoginButton));
        OnPropertyChanged(nameof(CanShowLogoutButton));
    }

    /// <summary>Raised after any managed provider save/delete/toggle so MainViewModel refreshes models immediately.</summary>
    public event Action? ModelsChanged;

    [ObservableProperty]
    private string? _verificationUrl;

    [ObservableProperty]
    private string _metricsText = "—";

    [ObservableProperty]
    private string _agentStateText = "agent cold";

    [ObservableProperty]
    private string? _error;

    [ObservableProperty]
    private string _generalSettingsText = string.Empty;

    [ObservableProperty]
    private string _settingsPatchText = "{\n  \"replyLanguage\": \"zh-CN\"\n}";

    [ObservableProperty]
    private string _settingsStatusText = "通用设置未加载";

    /// <summary>Desktop notification switch (`setting.get/update` field `desktopNotifications`).</summary>
    [ObservableProperty]
    private bool _desktopNotificationsEnabled = true;

    [ObservableProperty]
    private string _notificationStatusText = "桌面通知：未加载";

    [ObservableProperty]
    private string _userInstructions = string.Empty;

    [ObservableProperty]
    private string _userInstructionsPath = string.Empty;

    [ObservableProperty]
    private string _userInstructionsStatus = "用户指令未加载";

    [ObservableProperty]
    private ProviderRowViewModel? _selectedManagedProvider;

    [ObservableProperty]
    private string _providerName = string.Empty;

    [ObservableProperty]
    private string _providerBaseUrl = string.Empty;

    [ObservableProperty]
    private string _providerApiKey = string.Empty;

    [ObservableProperty]
    private string _providerModelId = string.Empty;

    [ObservableProperty]
    private string _providerApiType = "openai-chat-completions";

    [ObservableProperty]
    private string _providerContextWindow = "200000";

    [ObservableProperty]
    private string? _selectedProviderModel;

    [ObservableProperty]
    private string _providerStatusText = "Provider 未加载";

    // M6.4 workspace interaction preferences (DWF policy + reply language).
    [ObservableProperty]
    private bool _dynamicWorkflowEnabled;

    [ObservableProperty]
    private string _dynamicWorkflowMode = "onDemand";

    [ObservableProperty]
    private bool _askUserQuestionAutoResolutionEnabled;

    [ObservableProperty]
    private bool _fullRetentionEnabled;

    [ObservableProperty]
    private bool _offPeakToolEnabled;

    [ObservableProperty]
    private int _selectedSectionIndex;

    [ObservableProperty]
    private string _selectedPageKey = "appearance";

    [ObservableProperty]
    private string _settingsSearchQuery = string.Empty;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _searchSummary = "输入关键词过滤设置项";

    private bool _syncingProviderModels;
    private bool _syncingSelectedProviderEnabled;

    [ObservableProperty]
    private string _providerModelListText = "尚未拉取模型列表";

    [ObservableProperty]
    private string _providerModelSearchQuery = string.Empty;

    [ObservableProperty]
    private bool _isApiKeyVisible;

    [ObservableProperty]
    private bool _isFetchModelsPickerOpen;

    [ObservableProperty]
    private bool _isAddModelPanelOpen;

    [ObservableProperty]
    private string _newModelId = string.Empty;

    [ObservableProperty]
    private string _newModelContextWindow = "200000";

    [ObservableProperty]
    private bool _newModelSupportsVision;

    [ObservableProperty]
    private bool _selectedProviderEnabled = true;

    /// <summary>M7.1 workbench layout (theme / status bar) shown by the Basics group.</summary>
    public WorkbenchLayoutViewModel? Layout { get; set; }

    /// <summary>M7.1 removed-project recycle bin shown by the Data &amp; Stats group.</summary>
    public ProjectDataViewModel? ProjectData { get; set; }

    public ObservableCollection<SettingsTopicViewModel> SearchResults { get; } = [];

    public ObservableCollection<string> ProviderModels { get; } = [];

    public ObservableCollection<SelectableProviderModelViewModel> SelectableProviderModels { get; } = [];

    public ObservableCollection<SelectableProviderModelViewModel> FilteredProviderModels { get; } = [];

    public ObservableCollection<ProviderModelRowViewModel> SelectedProviderModelRows { get; } = [];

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
        "appearance" => "外观与工作台",
        "account" => "账号与模型",
        "providers" => "自定义 Provider",
        "remote" => "远端设备 (SSH)",
        "notifications" => "通知与系统偏好",
        "shortcuts" => "快捷键",
        "instructions" => "指令与记忆",
        "mcp" => "MCP 服务器",
        "skills" => "Skills",
        "subagents" => "Subagents",
        "plugins" => "插件管理",
        "automation" => "自动化与 Off-Peak",
        "usage" => "用量统计中心",
        "projects" => "项目与回收站",
        "diagnostics" => "诊断与日志",
        _ => "外观与工作台",
    };

    public string SelectedPageSubtitle => SelectedPageKey switch
    {
        "appearance" => "主题明暗、底部状态条样式与工作台视觉偏好，修改即时生效。",
        "account" => "管理登录状态、认证 Provider 与当前会话可用模型。",
        "providers" => "配置个人兼容 API Provider、密钥与模型列表。",
        "remote" => "管理 SSH 远端主机、连接状态与自动重连偏好。",
        "notifications" => "桌面通知、动态工作流偏好与外部编辑器。",
        "shortcuts" => "常用全局与工作台键盘快捷键速查。",
        "instructions" => "编辑用户级 AGENTS.md 指令与本地 Markdown 记忆。",
        "mcp" => "管理全局与项目作用域的 Model Context Protocol 服务器。",
        "skills" => "查看、编辑与启停可复用的 Agent 技能包。",
        "subagents" => "配置自定义子代理与内置子代理模型覆盖。",
        "plugins" => "管理已安装插件、市场来源与信任根目录。",
        "automation" => "低峰时段后台任务与 AskUser 自动解析偏好。",
        "usage" => "本地只读统计：Token 用量、缓存、速率、费用、分布与导出。",
        "projects" => "恢复已移除的项目或清理 ZCode 侧的会话与索引数据。",
        "diagnostics" => "浏览崩溃报告并导出脱敏诊断快照。",
        _ => "主题明暗、底部状态条样式与工作台视觉偏好，修改即时生效。",
    };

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
    public bool IsPluginsPage => SelectedPageKey == "plugins";
    public bool IsAutomationPage => SelectedPageKey == "automation";
    public bool IsUsagePage => SelectedPageKey == "usage";
    public bool IsProjectsPage => SelectedPageKey == "projects";
    public bool IsDiagnosticsPage => SelectedPageKey == "diagnostics";

    // Real-time left-rail nav filtering flags.
    private static readonly (string Key, int Group, string Title, string Keywords)[] NavCatalog =
    [
        ("appearance", 0, "外观与工作台", "外观 主题 明暗 跟随系统 状态条 样式 显示 指标 布局 theme appearance statusbar"),
        ("account", 0, "账号与模型", "账号 登录 退出 oauth auth 模型 目录 可用 account model"),
        ("providers", 0, "自定义 Provider", "provider api key base url 个人 模型 拉取 协议 openai anthropic"),
        ("remote", 0, "远端设备 (SSH)", "ssh 远端 主机 设备 连接 自动重连 remote"),
        ("notifications", 0, "通知与系统偏好", "通知 桌面 系统 偏好 编辑器 文件管理器 动态工作流 dwf 回复语言 notifications editor"),
        ("shortcuts", 0, "快捷键", "快捷键 ctrl 命令面板 侧栏 终端 键盘 shortcut keybinding"),
        ("instructions", 1, "指令与记忆", "用户指令 agents.md 规则 提示词 记忆 memory markdown 作用域 instructions"),
        ("mcp", 1, "MCP 服务器", "mcp 服务器 json 工具 server"),
        ("skills", 1, "Skills", "skills 技能 skill.md"),
        ("subagents", 1, "Subagents", "subagents 子代理 工具 模型覆盖"),
        ("plugins", 1, "插件管理", "插件 plugins 市场 安装 信任 校验"),
        ("automation", 1, "自动化与 Off-Peak", "自动化 offpeak 定时 低峰 偏好 askuser automation"),
        ("usage", 2, "用量统计中心", "统计 用量 token 费用 成本 缓存 速率 模型 会话 项目 趋势 工具 导出 csv json stats usage"),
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
    public bool ShowNavMcp => IsNavKeyVisible("mcp");
    public bool ShowNavSkills => IsNavKeyVisible("skills");
    public bool ShowNavSubagents => IsNavKeyVisible("subagents");
    public bool ShowNavPlugins => IsNavKeyVisible("plugins");
    public bool ShowNavAutomation => IsNavKeyVisible("automation");
    public bool ShowNavUsage => IsNavKeyVisible("usage");
    public bool ShowNavProjects => IsNavKeyVisible("projects");
    public bool ShowNavDiagnostics => IsNavKeyVisible("diagnostics");

    public bool ShowGroupBasics => ShowNavAppearance || ShowNavAccount || ShowNavProviders || ShowNavRemote || ShowNavNotifications || ShowNavShortcuts;
    public bool ShowGroupAgent => ShowNavInstructions || ShowNavMcp || ShowNavSkills || ShowNavSubagents || ShowNavPlugins || ShowNavAutomation;
    public bool ShowGroupData => ShowNavUsage || ShowNavProjects || ShowNavDiagnostics;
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
            "mcp" => "mcp",
            "skills" or "skill" => "skills",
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
        OnPropertyChanged(nameof(IsPluginsPage));
        OnPropertyChanged(nameof(IsAutomationPage));
        OnPropertyChanged(nameof(IsUsagePage));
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
        OnPropertyChanged(nameof(ShowNavPlugins));
        OnPropertyChanged(nameof(ShowNavAutomation));
        OnPropertyChanged(nameof(ShowNavUsage));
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

    [RelayCommand]
    public async Task FetchProviderModelsAsync(CancellationToken ct = default)
    {
        IsFetchModelsPickerOpen = true;
        if (_settingsProvider is null)
        {
            ProviderModelListText = "未连接 hostd（无法拉取模型列表）";
            return;
        }

        var providerId = SelectedManagedProvider?.ProviderId;
        var baseUrl = string.IsNullOrWhiteSpace(ProviderBaseUrl) ? null : ProviderBaseUrl.Trim();
        if (string.IsNullOrEmpty(providerId) && string.IsNullOrEmpty(baseUrl))
        {
            ProviderModelListText = "请选择 Provider，或填写 Base URL 后再拉取";
            return;
        }

        IsBusy = true;
        ProviderModelListText = "正在拉取模型列表…";
        try
        {
            var result = await _settingsProvider.ListModelsAsync(new ProviderListModelsParams
            {
                ProviderId = providerId,
                BaseUrl = providerId is null ? baseUrl : null,
                ApiKey = string.IsNullOrWhiteSpace(ProviderApiKey) ? null : ProviderApiKey,
                ApiType = string.IsNullOrWhiteSpace(ProviderApiType) ? "openai-chat-completions" : ProviderApiType,
            }, ct).ConfigureAwait(true);

            var selected = new HashSet<string>(ParseModelIds(ProviderModelId), StringComparer.OrdinalIgnoreCase);
            _syncingProviderModels = true;
            try
            {
                ProviderModels.Clear();
                SelectableProviderModels.Clear();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var rawModel in result.Models)
                {
                    if (string.IsNullOrWhiteSpace(rawModel)) continue;
                    var model = rawModel.Trim();
                    if (!seen.Add(model)) continue;
                    ProviderModels.Add(model);
                    SelectableProviderModels.Add(new SelectableProviderModelViewModel(
                        model,
                        selected.Contains(model),
                        OnSelectableProviderModelToggled));
                }
            }
            finally
            {
                _syncingProviderModels = false;
            }
            RebuildFilteredProviderModels();
            NotifyProviderModelSelectionSummary();
            ProviderModelListText = ProviderModels.Count == 0
                ? $"未返回模型（{result.BaseUrl}）"
                : $"已拉取 {ProviderModels.Count} 个模型 · {result.BaseUrl}";
        }
        catch (Exception ex)
        {
            ProviderModelListText = "拉取模型列表失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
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
        yield return new SettingsTopicViewModel("通知与系统偏好", "基础设置", "通知 桌面 编辑器 文件管理器 动态工作流 回复语言",
            "IconBell", new RelayCommand(() => Go("notifications")));
        yield return new SettingsTopicViewModel("快捷键总览", "基础设置", "快捷键 ctrl 命令面板 侧栏 终端",
            "IconCommand", new RelayCommand(() => Go("shortcuts")));
        yield return new SettingsTopicViewModel("用户指令 (AGENTS.md)", "Agent 能力", "用户指令 agents.md 规则 提示词",
            "IconBookOpen", new RelayCommand(() => Go("instructions")));
        yield return new SettingsTopicViewModel("记忆 (Memory)", "Agent 能力", "记忆 memory markdown 作用域",
            "IconBookOpen", new RelayCommand(() => Go("instructions")));
        yield return new SettingsTopicViewModel("MCP 服务", "Agent 能力", "mcp 服务 json 工具",
            "IconPlug", new RelayCommand(() => Go("mcp")));
        yield return new SettingsTopicViewModel("Skills 技能", "Agent 能力", "skills 技能 skill.md",
            "IconSparkles", new RelayCommand(() => Go("skills")));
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
    private string _replyLanguage = "—";

    [ObservableProperty]
    private string _workspacePreferencesStatusText = "工作区偏好未加载";

    public SettingsViewModel(
        IHostConnection host,
        IAuthModelService auth,
        Func<string?> sessionId,
        SettingsFeatureServices? features = null,
        IUiDispatcher? dispatcher = null,
        int metricsIntervalMs = 2000)
    {
        features ??= SettingsFeatureServices.Empty;
        _host = host ?? throw new ArgumentNullException(nameof(host));
        _auth = auth ?? throw new ArgumentNullException(nameof(auth));
        _sessionId = sessionId ?? throw new ArgumentNullException(nameof(sessionId));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _metricsIntervalMs = Math.Clamp(metricsIntervalMs, 500, 60_000);
        _settingsProvider = features.SettingsProvider;
        ProviderStatusText = features.SettingsProvider is null
            ? "未连接 hostd（Provider 管理不可用）"
            : "Provider 未加载";
        Mcp = new McpViewModel(features.Mcp);
        Skills = new SkillsViewModel(features.Skills);
        Subagents = new SubagentsViewModel(features.Subagents);
        Usage = new UsageViewModel(features.Usage);
        UsageDetail = new UsageDetailViewModel(features.Telemetry, _sessionId,
            () => ActiveWorkspacePath?.Invoke());
        Remote = new RemoteDevicesViewModel(features.Remote, _dispatcher);
        Plugins = new PluginsViewModel(features.Plugins, () => ActiveWorkspacePath?.Invoke());
        Memory = new MemoryViewModel(features.Memory, () => ActiveWorkspacePath?.Invoke());
        Diagnostics = new DiagnosticsViewModel(features.Diagnostics);
        SystemEditors = new SystemEditorsViewModel(features.SystemEditors);
        _preferences = features.WorkspacePreferences;
        WorkspacePreferencesStatusText = features.WorkspacePreferences is null
            ? "未连接 hostd（工作区偏好不可用）"
            : "工作区偏好未加载";
    }

    /// <summary>Workspace the plugin page reads trust state from (set by the shell).</summary>
    public Func<string?>? ActiveWorkspacePath { get; set; }

    public McpViewModel Mcp { get; }

    public SkillsViewModel Skills { get; }

    public SubagentsViewModel Subagents { get; }

    public UsageViewModel Usage { get; }

    /// <summary>M7.0b/M7.1 local read-only Data &amp; Stats center.</summary>
    public UsageDetailViewModel UsageDetail { get; }

    public RemoteDevicesViewModel Remote { get; }

    public PluginsViewModel Plugins { get; }

    public MemoryViewModel Memory { get; }

    public DiagnosticsViewModel Diagnostics { get; }

    public SystemEditorsViewModel SystemEditors { get; }

    private readonly IWorkspacePreferencesService? _preferences;

    public ObservableCollection<AuthProviderViewModel> Providers { get; } = [];

    public ObservableCollection<ModelDescriptor> Models { get; } = [];

    public ObservableCollection<ProviderRowViewModel> ManagedProviders { get; } = [];

    public bool HasSettingsProvider => _settingsProvider is not null;

    /// <summary>Opens a URL with the platform browser (set by the app; never a shell command).</summary>
    public Func<string, Task>? OpenBrowser { get; set; }

    /// <summary>
    /// Status line under the settings navigation. Internal session ids (`sess_…`) are debug data:
    /// the product surface only says whether a session is active.
    /// </summary>
    public string SessionLabel => _sessionId() is { Length: > 0 } ? "当前会话已连接" : "未创建会话";

    /// <summary>Read status, model catalog and one metrics snapshot.</summary>
    public async Task LoadAsync(CancellationToken ct = default)
    {
        if (IsBusy) return;
        IsBusy = true;
        Error = null;
        try
        {
            var status = await _auth.GetStatusAsync(ct);
            ApplyStatus(status);

            var models = await _auth.ListModelsAsync(_sessionId(), ct);
            Models.Clear();
            foreach (var model in models) Models.Add(model);

            await RefreshMetricsAsync(ct);
            StartMetricsPolling();

            if (_settingsProvider is not null)
            {
                await LoadGeneralSettingsAsync(ct);
                await LoadUserInstructionsAsync(ct);
                await LoadManagedProvidersAsync(ct);
            }

            // M5.2 management tabs. Each child view model catches its own errors and only owns
            // its own status text, so one unavailable surface does not fail the settings load.
            await Mcp.LoadAsync(ct);
            await Skills.LoadAsync(ct);
            await Subagents.LoadAsync(ct);
            await Remote.LoadAsync(ct);
            await Plugins.LoadAsync(ct);
            await Usage.RefreshCommand.ExecuteAsync(null);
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
                    $"hostd pid {_host.Info.Pid} · RSS {rss} · private {priv} · " +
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

    /// <summary>Browser OAuth: start a flow, open the URL, then poll until terminal.</summary>
    [RelayCommand]
    public async Task LoginAsync()
    {
        var provider = string.IsNullOrWhiteSpace(SelectedProvider)
            ? Providers.FirstOrDefault(p => p.Enabled)?.Id
            : SelectedProvider;
        if (string.IsNullOrWhiteSpace(provider))
        {
            Error = "没有可用的登录 provider";
            return;
        }

        await LoginProviderAsync(provider);
    }

    public async Task LoginProviderAsync(string provider, CancellationToken ct = default)
    {
        CancelLogin();
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _loginCts = cts;
        IsBusy = true;
        Error = null;
        LoginPhase = "starting";
        try
        {
            var flow = await _auth.StartAuthAsync(provider, cts.Token);
            VerificationUrl = string.IsNullOrEmpty(flow.VerificationUrl) ? null : flow.VerificationUrl;
            LoginPhase = "waiting";
            AuthStatusText = "等待浏览器完成授权…";
            if (VerificationUrl is { Length: > 0 } url && OpenBrowser is { } open)
            {
                await open(url);
            }

            var deadline = DateTimeOffset.UtcNow.AddMinutes(10);
            while (!cts.IsCancellationRequested && DateTimeOffset.UtcNow < deadline)
            {
                var poll = await _auth.PollAuthAsync(flow.FlowId, cts.Token);
                if (string.Equals(poll.State, "done", StringComparison.Ordinal))
                {
                    LoginPhase = "done";
                    SignedIn = true;
                    Account = poll.Account ?? Account;
                    AuthStatusText = $"已登录：{Account}";
                    var status = await _auth.GetStatusAsync(cts.Token);
                    ApplyStatus(status);
                    return;
                }

                if (string.Equals(poll.State, "failed", StringComparison.Ordinal))
                {
                    LoginPhase = "failed";
                    Error = poll.Error ?? "OAuth 授权失败";
                    AuthStatusText = "登录失败：" + Error;
                    return;
                }

                await Task.Delay(1500, cts.Token);
            }

            LoginPhase = "expired";
            AuthStatusText = "登录超时，请重试";
        }
        catch (OperationCanceledException)
        {
            LoginPhase = "cancelled";
            AuthStatusText = "已取消登录";
        }
        catch (Exception ex)
        {
            LoginPhase = "failed";
            Error = ex.Message;
            AuthStatusText = "登录失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
            if (ReferenceEquals(_loginCts, cts))
            {
                _loginCts = null;
                cts.Dispose();
            }
        }
    }

    [RelayCommand]
    public async Task CancelLoginAsync()
    {
        CancelLogin();
        try
        {
            await _auth.CancelAuthAsync(null);
            AuthStatusText = "已取消登录";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    [RelayCommand]
    public async Task LogoutAsync()
    {
        IsBusy = true;
        try
        {
            await _auth.LogoutAsync(_provider);
            SignedIn = false;
            Account = "未登录";
            AuthStatusText = "已退出登录";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            AuthStatusText = "退出失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void CancelLogin()
    {
        var cts = _loginCts;
        _loginCts = null;
        if (cts is null) return;
        try
        {
            cts.Cancel();
            cts.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private void ApplyStatus(AuthStatus status)
    {
        SignedIn = status.SignedIn;
        Account = status.Account ?? "未登录";
        _provider = status.Provider;
        AuthStatusText = status.SignedIn
            ? $"已登录：{Account}" + (string.IsNullOrEmpty(status.Provider) ? string.Empty : $"（{status.Provider}）")
            : "未登录";

        Providers.Clear();
        foreach (var provider in status.Providers ?? [])
        {
            Providers.Add(new AuthProviderViewModel(provider.Id, provider.DisplayName, provider.Enabled));
        }

        if (string.IsNullOrEmpty(SelectedProvider) || !Providers.Any(p => p.Id == SelectedProvider))
        {
            SelectedProvider = Providers.FirstOrDefault(p => p.Enabled)?.Id ?? string.Empty;
        }
    }

    // ---- M5.1: general settings / user instructions / personal providers ----

    [RelayCommand]
    public async Task LoadGeneralSettingsAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            SettingsStatusText = "未连接 hostd（设置不可用）";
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
            NotificationStatusText = "未连接 hostd（通知设置不可用）";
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
            SettingsStatusText = "未连接 hostd（设置不可用）";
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
            UserInstructionsStatus = "未连接 hostd（用户指令不可用）";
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
            UserInstructionsStatus = "未连接 hostd（用户指令不可用）";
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

    [RelayCommand]
    public async Task LoadManagedProvidersAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            ProviderStatusText = "未连接 hostd（Provider 管理不可用）";
            return;
        }
        try
        {
            var result = await _settingsProvider.ListProvidersAsync(ct: ct);
            ManagedProviders.Clear();
            foreach (var provider in result.Providers)
            {
                ManagedProviders.Add(new ProviderRowViewModel(provider));
            }
            ProviderStatusText = $"{ManagedProviders.Count} 个 Provider · revision {result.Revision}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "读取 Provider 失败：" + ex.Message;
        }
    }

    partial void OnSelectedProviderModelChanged(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        var model = value.Trim();
        var existing = ParseModelIds(ProviderModelId);
        if (existing.Any(m => string.Equals(m, model, StringComparison.OrdinalIgnoreCase))) return;
        existing.Add(model);
        ProviderModelId = string.Join(", ", existing);
    }

    partial void OnProviderStatusTextChanged(string value) =>
        OnPropertyChanged(nameof(HasProviderStatus));

    partial void OnSelectedProviderEnabledChanged(bool value)
    {
        if (_syncingSelectedProviderEnabled) return;
        var provider = SelectedManagedProvider;
        if (provider is null || _settingsProvider is null) return;
        if (provider.Enabled == value) return;
        _ = SetManagedProviderEnabledAsync(provider, value);
    }

    partial void OnProviderModelIdChanged(string value)
    {
        if (!_syncingProviderModels)
        {
            SyncProviderModelCheckboxesFromText();
            SyncProviderModelRowsFromText();
        }
        NotifyProviderModelSelectionSummary();
    }

    partial void OnProviderModelSearchQueryChanged(string value) => RebuildFilteredProviderModels();

    private void OnSelectableProviderModelToggled(SelectableProviderModelViewModel item, bool isSelected)
    {
        if (_syncingProviderModels) return;
        _syncingProviderModels = true;
        try
        {
            var existing = ParseModelIds(ProviderModelId);
            if (isSelected)
            {
                if (!existing.Any(m => string.Equals(m, item.ModelId, StringComparison.OrdinalIgnoreCase)))
                {
                    existing.Add(item.ModelId);
                }
            }
            else
            {
                existing.RemoveAll(m => string.Equals(m, item.ModelId, StringComparison.OrdinalIgnoreCase));
            }
            ProviderModelId = string.Join(", ", existing);
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelRowsFromText();
        NotifyProviderModelSelectionSummary();
    }

    private void SyncProviderModelRowsFromText()
    {
        var ids = ParseModelIds(ProviderModelId);
        var existingById = SelectedProviderModelRows
            .ToDictionary(r => r.ModelId, StringComparer.OrdinalIgnoreCase);
        var defaultCtx = ParseContextWindow();
        _syncingProviderModels = true;
        try
        {
            SelectedProviderModelRows.Clear();
            foreach (var id in ids)
            {
                if (existingById.TryGetValue(id, out var existing))
                {
                    SelectedProviderModelRows.Add(existing);
                }
                else
                {
                    SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
                        id,
                        defaultCtx,
                        supportsVision: false,
                        isEnabled: true,
                        OnProviderModelRowEnabledToggled));
                }
            }
        }
        finally
        {
            _syncingProviderModels = false;
        }
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
    }

    private void SyncProviderModelTextFromRows()
    {
        _syncingProviderModels = true;
        try
        {
            ProviderModelId = string.Join(", ", SelectedProviderModelRows.Select(r => r.ModelId));
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelCheckboxesFromText();
        NotifyProviderModelSelectionSummary();
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
    }

    private void OnProviderModelRowEnabledToggled(ProviderModelRowViewModel row, bool isEnabled)
    {
        if (_syncingProviderModels) return;
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            _ = PersistCurrentProviderModelsAsync();
        }
    }

    private static long? ParseContextWindowString(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var s = text.Trim().ToUpperInvariant();
        if (s.EndsWith('M') && double.TryParse(s[..^1], out var m) && m > 0)
            return (long)Math.Round(m * 1_000_000);
        if (s.EndsWith('K') && double.TryParse(s[..^1], out var k) && k > 0)
            return (long)Math.Round(k * 1_000);
        return long.TryParse(s, out var v) && v > 0 ? v : null;
    }

    private void SyncProviderModelCheckboxesFromText()
    {
        var selected = new HashSet<string>(ParseModelIds(ProviderModelId), StringComparer.OrdinalIgnoreCase);
        _syncingProviderModels = true;
        try
        {
            foreach (var item in SelectableProviderModels)
            {
                item.IsSelected = selected.Contains(item.ModelId);
            }
        }
        finally
        {
            _syncingProviderModels = false;
        }
    }

    private void RebuildFilteredProviderModels()
    {
        var query = ProviderModelSearchQuery?.Trim() ?? string.Empty;
        FilteredProviderModels.Clear();
        foreach (var item in SelectableProviderModels)
        {
            if (query.Length == 0 || item.ModelId.Contains(query, StringComparison.OrdinalIgnoreCase))
            {
                FilteredProviderModels.Add(item);
            }
        }
    }

    private void NotifyProviderModelSelectionSummary()
    {
        OnPropertyChanged(nameof(HasSelectableProviderModels));
        OnPropertyChanged(nameof(ProviderModelSelectionSummary));
    }

    [RelayCommand]
    public void SelectAllFilteredProviderModels()
    {
        if (FilteredProviderModels.Count == 0) return;
        _syncingProviderModels = true;
        try
        {
            var existing = ParseModelIds(ProviderModelId);
            var seen = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
            foreach (var item in FilteredProviderModels)
            {
                item.IsSelected = true;
                if (seen.Add(item.ModelId))
                {
                    existing.Add(item.ModelId);
                }
            }
            ProviderModelId = string.Join(", ", existing);
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelRowsFromText();
        NotifyProviderModelSelectionSummary();
    }

    [RelayCommand]
    public void ClearSelectedProviderModels()
    {
        _syncingProviderModels = true;
        try
        {
            foreach (var item in SelectableProviderModels)
            {
                item.IsSelected = false;
            }
            ProviderModelId = string.Empty;
        }
        finally
        {
            _syncingProviderModels = false;
        }
        SyncProviderModelRowsFromText();
        NotifyProviderModelSelectionSummary();
    }

    private static List<string> ParseModelIds(string? raw)
    {
        var list = new List<string>();
        if (string.IsNullOrWhiteSpace(raw)) return list;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in raw.Split([',', '\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = part.Trim();
            if (trimmed.Length > 0 && seen.Add(trimmed)) list.Add(trimmed);
        }
        return list;
    }

    private long ParseContextWindow()
    {
        if (long.TryParse(ProviderContextWindow?.Trim(), out var value) && value > 0) return value;
        return 200_000;
    }

    /// <summary>Refresh the settings model catalog and notify MainViewModel immediately (P1-1).</summary>
    public async Task RefreshModelsAsync(CancellationToken ct = default)
    {
        try
        {
            var models = await _auth.ListModelsAsync(_sessionId(), ct);
            Models.Clear();
            foreach (var model in models) Models.Add(model);
        }
        catch
        {
            // Best effort; provider list status already reports errors.
        }
        ModelsChanged?.Invoke();
    }

    /// <summary>Reset the managed provider editor to create a brand-new provider (P1-1).</summary>
    [RelayCommand]
    public void NewManagedProvider()
    {
        SelectedManagedProvider = null;
        ProviderName = string.Empty;
        ProviderBaseUrl = string.Empty;
        ProviderApiKey = string.Empty;
        ProviderModelId = string.Empty;
        ProviderApiType = "openai-chat-completions";
        ProviderContextWindow = "200000";
        ProviderModels.Clear();
        SelectableProviderModels.Clear();
        FilteredProviderModels.Clear();
        SelectedProviderModelRows.Clear();
        IsAddModelPanelOpen = false;
        IsFetchModelsPickerOpen = false;
        NewModelId = string.Empty;
        NewModelContextWindow = "200000";
        NewModelSupportsVision = false;
        _syncingSelectedProviderEnabled = true;
        SelectedProviderEnabled = true;
        _syncingSelectedProviderEnabled = false;
        ProviderModelSearchQuery = string.Empty;
        SelectedProviderModel = null;
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
        NotifyProviderModelSelectionSummary();
        ProviderModelListText = "填写 Base URL 或选择已有 Provider 后拉取";
        ProviderStatusText = "新建 Provider：填写信息后点击保存";
    }

    [RelayCommand]
    public async Task SaveManagedProviderAsync(CancellationToken ct = default)
    {
        if (_settingsProvider is null)
        {
            ProviderStatusText = "未连接 hostd（Provider 管理不可用）";
            return;
        }
        if (string.IsNullOrWhiteSpace(ProviderName))
        {
            ProviderStatusText = "Provider 名称不能为空";
            return;
        }

        Error = null;
        var contextWindow = ParseContextWindow();
        ProviderModelInput[] models;
        if (SelectedProviderModelRows.Count > 0)
        {
            models = SelectedProviderModelRows.Select(r => new ProviderModelInput
            {
                ModelId = r.ModelId,
                ContextWindow = r.ContextWindow ?? contextWindow,
                Enabled = r.IsEnabled,
            }).ToArray();
        }
        else
        {
            var modelIds = ParseModelIds(ProviderModelId);
            models = modelIds.Select(id => new ProviderModelInput
            {
                ModelId = id,
                ContextWindow = contextWindow,
                Enabled = true,
            }).ToArray();
        }
        var request = new ProviderSaveParams
        {
            ProviderId = SelectedManagedProvider?.ProviderId,
            ProviderName = ProviderName.Trim(),
            BaseUrl = ProviderBaseUrl.Trim(),
            ApiType = string.IsNullOrWhiteSpace(ProviderApiType) ? "openai-chat-completions" : ProviderApiType,
            ApiKey = string.IsNullOrWhiteSpace(ProviderApiKey) ? null : ProviderApiKey,
            Enabled = SelectedManagedProvider?.Enabled ?? true,
            Models = models,
        };
        try
        {
            var result = await _settingsProvider.SaveProviderAsync(request, ct);
            ProviderApiKey = string.Empty;
            await LoadManagedProvidersAsync(ct);
            await RefreshModelsAsync(ct);
            SelectedManagedProvider = ManagedProviders.FirstOrDefault(provider =>
                provider.ProviderId == result.Provider.ProviderId);
            if (Error is null)
            {
                ProviderStatusText = $"已保存 Provider：{result.Provider.ProviderName}";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "保存 Provider 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task DeleteManagedProviderAsync(ProviderRowViewModel? provider, CancellationToken ct = default)
    {
        provider ??= SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        Error = null;
        try
        {
            await _settingsProvider.DeleteProviderAsync(provider.ProviderId, ct);
            if (SelectedManagedProvider?.ProviderId == provider.ProviderId) SelectedManagedProvider = null;
            await LoadManagedProvidersAsync(ct);
            await RefreshModelsAsync(ct);
            if (Error is null)
            {
                ProviderStatusText = $"已删除 Provider：{provider.ProviderName}";
            }
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "删除 Provider 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task ToggleManagedProviderAsync(ProviderRowViewModel? provider, CancellationToken ct = default)
    {
        provider ??= SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        Error = null;
        try
        {
            var result = await _settingsProvider.SetProviderEnabledAsync(
                provider.ProviderId, !provider.Enabled, ct);
            provider.Apply(result.Provider);
            if (SelectedManagedProvider?.ProviderId == provider.ProviderId)
            {
                _syncingSelectedProviderEnabled = true;
                SelectedProviderEnabled = provider.Enabled;
                _syncingSelectedProviderEnabled = false;
            }
            await RefreshModelsAsync(ct);
            ProviderStatusText = $"{provider.ProviderName} 已{(provider.Enabled ? "启用" : "停用")}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "启停 Provider 失败：" + ex.Message;
        }
    }

    [RelayCommand]
    public async Task TestManagedProviderAsync(ProviderRowViewModel? provider, CancellationToken ct = default)
    {
        provider ??= SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        Error = null;
        const string noModelsMessage = "请先至少勾选或填写 1 个模型后再测试连通性";
        var modelId = provider.ModelIds.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(modelId))
        {
            ProviderStatusText = noModelsMessage;
            return;
        }
        try
        {
            ProviderStatusText = $"正在测试 {provider.ProviderName}…";
            var result = await _settingsProvider.TestProviderConnectivityAsync(
                provider.ProviderId, modelId, ct: ct);
            if (result.Success)
            {
                ProviderStatusText = $"{provider.ProviderName} 连通性正常" + (result.Message is { Length: > 0 } message ? $"：{message}" : string.Empty);
            }
            else if (result.Message?.Contains("provider.no-models", StringComparison.OrdinalIgnoreCase) == true)
            {
                ProviderStatusText = noModelsMessage;
            }
            else
            {
                ProviderStatusText = $"{provider.ProviderName} 连通性失败：" + (result.Message ?? "未知错误");
            }
        }
        catch (Exception ex)
        {
            var friendly = ex.Message.Contains("provider.no-models", StringComparison.OrdinalIgnoreCase)
                ? noModelsMessage
                : ex.Message;
            Error = friendly;
            ProviderStatusText = friendly == noModelsMessage ? noModelsMessage : "连通性测试失败：" + friendly;
        }
    }

    [RelayCommand]
    public void ToggleApiKeyVisibility() => IsApiKeyVisible = !IsApiKeyVisible;

    [RelayCommand]
    public void ToggleFetchModelsPicker()
    {
        IsFetchModelsPickerOpen = !IsFetchModelsPickerOpen;
        if (IsFetchModelsPickerOpen && SelectableProviderModels.Count == 0 && _settingsProvider is not null)
        {
            _ = FetchProviderModelsAsync();
        }
    }

    [RelayCommand]
    public async Task ApplyFetchedModelsAsync(CancellationToken ct = default)
    {
        IsFetchModelsPickerOpen = false;
        SyncProviderModelRowsFromText();
        if (SelectedManagedProvider is not null && !string.IsNullOrWhiteSpace(ProviderName) && _settingsProvider is not null)
        {
            await SaveManagedProviderAsync(ct);
        }
    }

    [RelayCommand]
    public void ToggleAddModelPanel() => IsAddModelPanelOpen = !IsAddModelPanelOpen;

    [RelayCommand]
    public async Task ConfirmAddModelAsync(CancellationToken ct = default)
    {
        var id = NewModelId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(id)) return;
        if (SelectedProviderModelRows.Any(r => string.Equals(r.ModelId, id, StringComparison.OrdinalIgnoreCase)))
        {
            ProviderStatusText = $"模型 {id} 已存在";
            return;
        }
        var ctx = ParseContextWindowString(NewModelContextWindow) ?? ParseContextWindow();
        SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
            id, ctx, NewModelSupportsVision, isEnabled: true, OnProviderModelRowEnabledToggled));
        SyncProviderModelTextFromRows();
        NewModelId = string.Empty;
        NewModelSupportsVision = false;
        IsAddModelPanelOpen = false;
        if (SelectedManagedProvider is not null && !string.IsNullOrWhiteSpace(ProviderName) && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    [RelayCommand]
    public async Task TestModelRowAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        var provider = SelectedManagedProvider;
        if (row is null || _settingsProvider is null || provider is null)
        {
            if (provider is null) ProviderStatusText = "请先保存供应商后再测试模型连通性";
            return;
        }
        row.IsTesting = true;
        try
        {
            ProviderStatusText = $"正在测试 {row.ModelId}…";
            var result = await _settingsProvider.TestProviderConnectivityAsync(
                provider.ProviderId, row.ModelId, ct: ct);
            ProviderStatusText = result.Success
                ? $"{row.ModelId} 连通性正常" + (result.Message is { Length: > 0 } msg ? $"：{msg}" : string.Empty)
                : $"{row.ModelId} 连通性失败：" + (result.Message ?? "未知错误");
        }
        catch (Exception ex)
        {
            ProviderStatusText = $"{row.ModelId} 连通性失败：" + ex.Message;
        }
        finally
        {
            row.IsTesting = false;
        }
    }

    [RelayCommand]
    public void BeginEditModelRow(ProviderModelRowViewModel? row)
    {
        if (row is null) return;
        row.EditModelId = row.ModelId;
        row.EditContextWindowText = row.ContextWindow?.ToString() ?? string.Empty;
        row.EditSupportsVision = row.SupportsVision;
        row.IsEditing = true;
    }

    [RelayCommand]
    public async Task SaveEditModelRowAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        if (row is null) return;
        var newId = row.EditModelId?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(newId)) return;
        row.ModelId = newId;
        row.ContextWindow = ParseContextWindowString(row.EditContextWindowText);
        row.SupportsVision = row.EditSupportsVision;
        row.IsEditing = false;
        SyncProviderModelTextFromRows();
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    [RelayCommand]
    public void CancelEditModelRow(ProviderModelRowViewModel? row)
    {
        if (row is null) return;
        row.IsEditing = false;
    }

    [RelayCommand]
    public async Task RemoveModelRowAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        if (row is null) return;
        SelectedProviderModelRows.Remove(row);
        SyncProviderModelTextFromRows();
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    [RelayCommand]
    public async Task ToggleModelRowEnabledAsync(ProviderModelRowViewModel? row, CancellationToken ct = default)
    {
        if (row is null) return;
        row.SetEnabledSilently(!row.IsEnabled);
        if (SelectedManagedProvider is not null && _settingsProvider is not null)
        {
            await PersistCurrentProviderModelsAsync(ct);
        }
    }

    private async Task SetManagedProviderEnabledAsync(ProviderRowViewModel provider, bool enabled, CancellationToken ct = default)
    {
        if (_settingsProvider is null) return;
        Error = null;
        try
        {
            var result = await _settingsProvider.SetProviderEnabledAsync(provider.ProviderId, enabled, ct);
            provider.Apply(result.Provider);
            await RefreshModelsAsync(ct);
            ProviderStatusText = $"{provider.ProviderName} 已{(provider.Enabled ? "启用" : "停用")}";
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            ProviderStatusText = "启停 Provider 失败：" + ex.Message;
            _syncingSelectedProviderEnabled = true;
            SelectedProviderEnabled = provider.Enabled;
            _syncingSelectedProviderEnabled = false;
        }
    }

    private async Task PersistCurrentProviderModelsAsync(CancellationToken ct = default)
    {
        var provider = SelectedManagedProvider;
        if (_settingsProvider is null || provider is null) return;
        var models = SelectedProviderModelRows.Select(r => new ProviderModelInput
        {
            ModelId = r.ModelId,
            ContextWindow = r.ContextWindow,
            Enabled = r.IsEnabled,
        }).ToArray();
        try
        {
            var result = await _settingsProvider.SaveProviderAsync(new ProviderSaveParams
            {
                ProviderId = provider.ProviderId,
                ProviderName = string.IsNullOrWhiteSpace(ProviderName) ? provider.ProviderName : ProviderName.Trim(),
                BaseUrl = string.IsNullOrWhiteSpace(ProviderBaseUrl) ? provider.BaseUrl : ProviderBaseUrl.Trim(),
                ApiType = string.IsNullOrWhiteSpace(ProviderApiType) ? provider.ApiType : ProviderApiType,
                Enabled = provider.Enabled,
                Models = models,
            }, ct);
            provider.Apply(result.Provider);
            await RefreshModelsAsync(ct);
            ProviderStatusText = $"已更新 {provider.ProviderName} 的模型列表";
        }
        catch (Exception ex)
        {
            ProviderStatusText = "更新模型列表失败：" + ex.Message;
        }
    }

    partial void OnSelectedManagedProviderChanged(ProviderRowViewModel? value)
    {
        if (value is null) return;
        _syncingSelectedProviderEnabled = true;
        _syncingProviderModels = true;
        try
        {
            ProviderName = value.ProviderName;
            ProviderBaseUrl = value.BaseUrl;
            ProviderApiKey = string.Empty;
            ProviderApiType = value.ApiType switch
            {
                "anthropic-messages" => "anthropic-messages",
                "openai-responses" => "openai-responses",
                _ => "openai-chat-completions",
            };
            SelectedProviderEnabled = value.Enabled;
            SelectedProviderModelRows.Clear();
            foreach (var model in value.Models)
            {
                SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
                    model.ModelId,
                    model.ContextWindow > 0 ? model.ContextWindow : null,
                    supportsVision: false,
                    isEnabled: model.Enabled,
                    OnProviderModelRowEnabledToggled));
            }
            if (SelectedProviderModelRows.Count == 0)
            {
                foreach (var id in value.ModelIds)
                {
                    SelectedProviderModelRows.Add(new ProviderModelRowViewModel(
                        id,
                        value.DefaultContextWindow > 0 ? value.DefaultContextWindow : null,
                        supportsVision: false,
                        isEnabled: true,
                        OnProviderModelRowEnabledToggled));
                }
            }
            ProviderModelId = string.Join(", ", value.ModelIds);
            if (value.DefaultContextWindow > 0) ProviderContextWindow = value.DefaultContextWindow.ToString();
            IsAddModelPanelOpen = false;
            IsFetchModelsPickerOpen = false;
        }
        finally
        {
            _syncingProviderModels = false;
            _syncingSelectedProviderEnabled = false;
        }
        SyncProviderModelCheckboxesFromText();
        OnPropertyChanged(nameof(HasSelectedProviderModelRows));
        NotifyProviderModelSelectionSummary();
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
        _metricsCts?.Cancel();
        _metricsCts?.Dispose();
        _metricsCts = null;
        CancelLogin();
    }
}

public sealed record AuthProviderViewModel(string Id, string DisplayName, bool Enabled)
{
    public string Label => string.IsNullOrEmpty(DisplayName) ? Id : DisplayName;
}

/// <summary>One searchable settings topic in the M7.1 three-group settings window.</summary>
public sealed class SettingsTopicViewModel
{
    public SettingsTopicViewModel(string title, string group, string keywords, string icon,
        IRelayCommand openCommand)
    {
        Title = title;
        Group = group;
        Keywords = keywords;
        Icon = icon;
        OpenCommand = openCommand;
    }

    public string Title { get; }

    public string Group { get; }

    public string Keywords { get; }

    public string Icon { get; }

    public IRelayCommand OpenCommand { get; }

    internal bool Matches(string query)
    {
        var haystack = (Title + " " + Group + " " + Keywords).ToLowerInvariant();
        foreach (var token in query.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!haystack.Contains(token, StringComparison.Ordinal)) return false;
        }

        return true;
    }
}

/// <summary>One row in the personal-provider manager (bound to toggle/test/delete buttons).</summary>
public sealed partial class ProviderRowViewModel : ObservableObject
{
    public ProviderRowViewModel(ProviderDto provider)
    {
        ProviderId = provider.ProviderId;
        ProviderName = provider.ProviderName;
        Enabled = provider.Enabled;
        BaseUrl = provider.BaseUrl;
        ApiType = string.IsNullOrWhiteSpace(provider.ApiType) ? "openai-chat-completions" : provider.ApiType;
        HasApiKey = provider.HasApiKey;
        Models = provider.Models;
        ModelIds = provider.Models.Select(model => model.ModelId).ToArray();
        DefaultContextWindow = provider.Models.FirstOrDefault(m => m.ContextWindow > 0)?.ContextWindow ?? 200_000;
        ModelsLabel = ModelIds.Length == 0 ? "无模型" : string.Join(", ", ModelIds);
    }

    public string ProviderId { get; }

    [ObservableProperty]
    private string _providerName;

    [ObservableProperty]
    private bool _enabled;

    [ObservableProperty]
    private string _baseUrl;

    [ObservableProperty]
    private bool _hasApiKey;

    public string ApiType { get; private set; }

    public long DefaultContextWindow { get; private set; }

    public ProviderModelDto[] Models { get; private set; }

    public string[] ModelIds { get; private set; }

    public string ModelsLabel { get; private set; }

    public string ModelCountLabel => ModelIds.Length == 0 ? "无模型" : $"{ModelIds.Length} 个模型";

    public bool IsStatusReady => Enabled && HasApiKey;

    public bool IsStatusWarning => Enabled && !HasApiKey;

    public bool IsStatusDisabled => !Enabled;

    public string StateLabel => Enabled ? "已启用" : "已停用";

    public string KeyLabel => HasApiKey ? "已配置密钥" : "无密钥";

    partial void OnEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(IsStatusReady));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusDisabled));
    }

    partial void OnHasApiKeyChanged(bool value)
    {
        OnPropertyChanged(nameof(KeyLabel));
        OnPropertyChanged(nameof(IsStatusReady));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusDisabled));
    }

    public void Apply(ProviderDto provider)
    {
        ProviderName = provider.ProviderName;
        Enabled = provider.Enabled;
        BaseUrl = provider.BaseUrl;
        ApiType = string.IsNullOrWhiteSpace(provider.ApiType) ? "openai-chat-completions" : provider.ApiType;
        HasApiKey = provider.HasApiKey;
        Models = provider.Models;
        ModelIds = provider.Models.Select(model => model.ModelId).ToArray();
        DefaultContextWindow = provider.Models.FirstOrDefault(m => m.ContextWindow > 0)?.ContextWindow ?? 200_000;
        ModelsLabel = provider.Models.Length == 0
            ? "无模型"
            : string.Join(", ", provider.Models.Select(model => model.ModelId));
        OnPropertyChanged(nameof(StateLabel));
        OnPropertyChanged(nameof(KeyLabel));
        OnPropertyChanged(nameof(ModelsLabel));
        OnPropertyChanged(nameof(ModelCountLabel));
        OnPropertyChanged(nameof(IsStatusReady));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusDisabled));
    }

    public override string ToString() => $"{ProviderName} ({StateLabel})";
}

/// <summary>Localized display option bound to raw persisted/RPC values.</summary>
public sealed record LocalizedOption(string Value, string Label)
{
    public override string ToString() => Label;
}
