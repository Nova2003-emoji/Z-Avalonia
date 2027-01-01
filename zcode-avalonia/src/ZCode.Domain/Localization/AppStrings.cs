using System.Globalization;

namespace ZCode.Domain.Localization;

/// <summary>
/// Single source of truth for ZCode Avalonia UI localization (<c>zh-CN</c> and <c>en-US</c>).
/// <para>
/// Zero reflection and 100% NativeAOT safe: XAML views bind <c>{DynamicResource Str_*}</c> keys
/// populated into <c>Application.Resources</c> on startup and updated live on language switch,
/// while ViewModels and Domain formatters call <see cref="Pick"/> / <see cref="Get"/> and listen
/// to <see cref="LanguageChanged"/>.
/// </para>
/// </summary>
public static class AppStrings
{
    public const string ZhCn = "zh-CN";
    public const string EnUs = "en-US";
    public const string System = "system";

    private static volatile string _mode = ZhCn;
    private static volatile string _effective = ZhCn;

    /// <summary>Persisted user preference: <c>zh-CN</c> | <c>en-US</c> | <c>system</c>.</summary>
    public static string Mode => _mode;

    /// <summary>Resolved active UI language: <c>zh-CN</c> | <c>en-US</c>.</summary>
    public static string EffectiveLanguage => _effective;

    public static bool IsEnglish => string.Equals(_effective, EnUs, StringComparison.Ordinal);

    public static bool IsChinese => !IsEnglish;

    /// <summary>Raised whenever <see cref="EffectiveLanguage"/> changes.</summary>
    public static event Action<string>? LanguageChanged;

    /// <summary>Normalize a raw preference token to <c>zh-CN</c>, <c>en-US</c>, or <c>system</c>.</summary>
    public static string NormalizeMode(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        "en" or "en-us" or "en_us" or "english" => EnUs,
        "system" or "auto" => System,
        _ => ZhCn,
    };

    /// <summary>Resolve a preference token to the concrete language (<c>zh-CN</c> or <c>en-US</c>).</summary>
    public static string ResolveEffective(string? mode, CultureInfo? systemCulture = null)
    {
        var normalized = NormalizeMode(mode);
        if (normalized != System) return normalized;
        var culture = systemCulture ?? CultureInfo.CurrentUICulture;
        return culture.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase)
            ? ZhCn
            : EnUs;
    }

    /// <summary>Switch active UI language mode and notify listeners when the effective language changes.</summary>
    public static bool SetMode(string? mode, CultureInfo? systemCulture = null)
    {
        var normalized = NormalizeMode(mode);
        var nextEffective = ResolveEffective(normalized, systemCulture);
        _mode = normalized;
        if (string.Equals(_effective, nextEffective, StringComparison.Ordinal))
        {
            return false;
        }

        _effective = nextEffective;
        LanguageChanged?.Invoke(nextEffective);
        return true;
    }

    /// <summary>Inline bilingual selector for dynamic ViewModel / Domain strings.</summary>
    public static string Pick(string zh, string en) => IsEnglish ? en : zh;

    /// <summary>Look up a localized resource string by its <c>Str_*</c> key.</summary>
    public static string Get(string key, string? effectiveLanguage = null)
    {
        if (!Catalog.TryGetValue(key, out var pair)) return key;
        var en = effectiveLanguage is not null
            ? string.Equals(effectiveLanguage, EnUs, StringComparison.Ordinal)
            : IsEnglish;
        return en ? pair.En : pair.Zh;
    }

    /// <summary>All registered <c>Str_*</c> keys with their <c>(Zh, En)</c> translations.</summary>
    public static IReadOnlyDictionary<string, (string Zh, string En)> Entries => Catalog;

    private static readonly Dictionary<string, (string Zh, string En)> Catalog = new(StringComparer.Ordinal)
    {
        // ── Common actions ───────────────────────────────────────────────────────
        ["Str_Common_Cancel"] = ("取消", "Cancel"),
        ["Str_Common_Confirm"] = ("确认", "Confirm"),
        ["Str_Common_Save"] = ("保存", "Save"),
        ["Str_Common_Refresh"] = ("刷新", "Refresh"),
        ["Str_Common_Delete"] = ("删除", "Delete"),
        ["Str_Common_Remove"] = ("移除", "Remove"),
        ["Str_Common_Edit"] = ("编辑", "Edit"),
        ["Str_Common_Close"] = ("关闭", "Close"),
        ["Str_Common_Clear"] = ("清除", "Clear"),
        ["Str_Common_Open"] = ("打开", "Open"),
        ["Str_Common_Create"] = ("新建", "New"),
        ["Str_Common_Add"] = ("添加", "Add"),
        ["Str_Common_Apply"] = ("应用", "Apply"),
        ["Str_Common_Copy"] = ("复制", "Copy"),
        ["Str_Common_Search"] = ("搜索", "Search"),
        ["Str_Common_Enable"] = ("启用", "Enable"),
        ["Str_Common_Disable"] = ("停用", "Disable"),
        ["Str_Common_Retry"] = ("重试", "Retry"),
        ["Str_Common_Reset"] = ("重置", "Reset"),
        ["Str_Common_Back"] = ("返回", "Back"),
        ["Str_Common_Details"] = ("详情", "Details"),
        ["Str_Common_Update"] = ("更新", "Update"),
        ["Str_Common_Uninstall"] = ("卸载", "Uninstall"),
        ["Str_Common_Install"] = ("安装", "Install"),
        ["Str_Common_Run"] = ("运行", "Run"),
        ["Str_Common_Stop"] = ("停止", "Stop"),
        ["Str_Common_Deny"] = ("拒绝", "Deny"),
        ["Str_Common_Export"] = ("导出", "Export"),
        ["Str_Common_Send"] = ("发送", "Send"),
        ["Str_Common_Hide"] = ("隐藏", "Hide"),
        ["Str_Common_Ready"] = ("就绪", "Ready"),
        ["Str_Common_Generating"] = ("生成中", "Generating"),

        // ── Title bar ────────────────────────────────────────────────────────────
        ["Str_TitleBar_ToggleSidebar"] = ("切换侧栏 (Ctrl+B)", "Toggle sidebar (Ctrl+B)"),
        ["Str_TitleBar_SearchPlaceholder"] = ("搜索命令、会话或文件…", "Search commands, sessions, or files…"),
        ["Str_TitleBar_SysMonitorTip"] = ("切换监控范围（整机系统 / ZCode 应用）", "Switch monitor scope (System / ZCode App)"),
        ["Str_TitleBar_SysTemp"] = ("温度", "Temp"),
        ["Str_TitleBar_SysThreads"] = ("线程", "Threads"),
        ["Str_TitleBar_SysScopeHeader"] = ("监控范围", "Monitor scope"),
        ["Str_TitleBar_SysScopeSystem"] = ("整机系统", "Entire system"),
        ["Str_TitleBar_SysScopeApp"] = ("ZCode 应用", "ZCode app"),
        ["Str_TitleBar_MoreActions"] = ("会话操作", "Session actions"),
        ["Str_TitleBar_ToggleDrawer"] = ("切换右侧抽屉 (Ctrl+Alt+B)", "Toggle right panel (Ctrl+Alt+B)"),
        ["Str_TitleBar_ToggleTerminal"] = ("切换底部终端 (Ctrl+`)", "Toggle terminal (Ctrl+`)"),
        ["Str_TitleBar_OpenSettings"] = ("设置 (Ctrl+,)", "Settings (Ctrl+,)"),

        // ── Sidebar ──────────────────────────────────────────────────────────────
        ["Str_Sidebar_Back"] = ("返回上一个会话", "Previous session"),
        ["Str_Sidebar_Forward"] = ("前进到下一个会话", "Next session"),
        ["Str_Sidebar_NewTask"] = ("新建任务", "New task"),
        ["Str_Sidebar_NewTaskTip"] = ("新建任务 (Ctrl+N)", "New task (Ctrl+N)"),
        ["Str_Sidebar_ClearSearch"] = ("清空搜索", "Clear search"),
        ["Str_Sidebar_SwitchViewMode"] = ("切换视图模式", "Switch view mode"),
        ["Str_Sidebar_ClickSwitchFilter"] = ("点击切换筛选视图", "Click to switch filter view"),
        ["Str_Sidebar_SearchPlaceholder"] = ("搜索任务…", "Search tasks…"),
        ["Str_Sidebar_Automation"] = ("自动化", "Automation"),
        ["Str_Sidebar_Plugins"] = ("扩展中心", "Extensions"),
        ["Str_Sidebar_Insights"] = ("上下文洞察", "Context Insights"),
        ["Str_Sidebar_Tasks"] = ("任务列表", "Tasks"),
        ["Str_Sidebar_RecycleBin"] = ("回收站 / 已移除项目", "Recycle bin / removed projects"),
        ["Str_Sidebar_SearchTasks"] = ("筛选会话", "Filter sessions"),
        ["Str_Sidebar_FilterTasks"] = ("按状态筛选", "Filter by status"),
        ["Str_Sidebar_FilterPlaceholder"] = ("筛选任务或会话…", "Filter tasks or sessions…"),
        ["Str_Sidebar_SortMode"] = ("切换任务分组方式", "Switch task grouping"),
        ["Str_Sidebar_AddProject"] = ("打开或添加项目目录", "Open or add project folder"),
        ["Str_Sidebar_LocalAccount"] = ("本地账户", "Local account"),
        ["Str_Sidebar_WebRemote"] = ("局域网远程控制", "LAN Web Remote"),
        ["Str_Sidebar_Settings"] = ("设置", "Settings"),
        ["Str_Sidebar_NewSessionInProject"] = ("在此项目新建会话", "New session in project"),
        ["Str_Sidebar_OpenInExplorer"] = ("在文件管理器中打开", "Open in file manager"),
        ["Str_Sidebar_ChangeIcon"] = ("更换图标", "Change icon"),
        ["Str_Sidebar_RemoveProject"] = ("移除项目", "Remove project"),
        ["Str_Sidebar_CollapseProjects"] = ("折叠/展开全部项目", "Collapse / expand all projects"),
        ["Str_Sidebar_OpenWorkspaceTip"] = ("打开/添加项目 (Ctrl+O)", "Open / add project (Ctrl+O)"),
        ["Str_Sidebar_RemoteDevices"] = ("远端设备 (SSH)", "Remote hosts (SSH)"),
        ["Str_Sidebar_EmptyPinned"] = ("暂无置顶会话", "No pinned sessions yet"),
        ["Str_Sidebar_EmptyTimeline"] = ("暂无会话", "No sessions yet"),
        ["Str_Sidebar_EmptyUnread"] = ("当前没有未读会话。", "No unread sessions."),
        ["Str_Sidebar_RenameSession"] = ("重命名会话", "Rename session"),
        ["Str_Sidebar_PinTask"] = ("置顶 / 取消置顶", "Pin / unpin"),
        ["Str_Sidebar_RenameTask"] = ("重命名", "Rename"),
        ["Str_Sidebar_DeleteTask"] = ("删除会话", "Delete session"),
        ["Str_StatusBar_ToggleCurrencyTip"] = ("点击切换 $ / ¥", "Click to switch $ / ¥"),
        ["Str_StatusBar_StyleTip"] = ("状态条样式：默认 / 胶囊 / 紧凑", "Status bar style: Default / Pill / Compact"),

        // ── Main window splitters ────────────────────────────────────────────────
        ["Str_Splitter_Sidebar"] = ("拖动调整侧栏宽度（双击恢复默认）", "Drag to resize sidebar (double-click to reset)"),
        ["Str_Splitter_Terminal"] = ("拖动调整终端高度（双击恢复默认）", "Drag to resize terminal (double-click to reset)"),
        ["Str_Splitter_Drawer"] = ("拖动调整右侧栏宽度（双击恢复默认）", "Drag to resize right panel (double-click to reset)"),

        // ── Transcript & Cards ───────────────────────────────────────────────────
        ["Str_Transcript_DismissError"] = ("关闭错误提示", "Dismiss error"),
        ["Str_Transcript_LoadOlder"] = ("加载更早消息", "Load earlier messages"),
        ["Str_Transcript_ScrollBottom"] = ("回到底部", "Scroll to bottom"),
        ["Str_Transcript_WelcomeTitle"] = ("有什么可以帮你？", "How can I help you?"),
        ["Str_Transcript_StarterArch"] = ("分析当前仓库架构", "Analyze repository architecture"),
        ["Str_Transcript_StarterGit"] = ("检查未提交的 Git 改动", "Check uncommitted Git changes"),
        ["Str_Transcript_StarterPlan"] = ("规划下一步功能", "Plan next steps"),
        ["Str_Transcript_PendingConfirm"] = ("待确认", "Approval required"),
        ["Str_Card_Copy"] = ("复制", "Copy"),
        ["Str_Card_Rewind"] = ("回退", "Rewind"),
        ["Str_Card_Fork"] = ("分叉", "Fork"),
        ["Str_Card_Streaming"] = ("正在生成…", "Generating…"),
        ["Str_Card_ToggleThinking"] = ("展开 / 收起推理过程", "Expand / collapse reasoning"),
        ["Str_Card_OpenInDrawer"] = ("在右侧抽屉查看", "Inspect in right panel"),

        // ── Composer ─────────────────────────────────────────────────────────────
        ["Str_Composer_ModePlan"] = ("计划模式", "Plan mode"),
        ["Str_Composer_ModePlanDesc"] = ("编辑前先出计划。", "Draft a plan before editing."),
        ["Str_Composer_ModeGuarded"] = ("变更前确认", "Ask before edits"),
        ["Str_Composer_ModeGuardedDesc"] = ("改文件前先问我。", "Confirm before modifying files."),
        ["Str_Composer_ModeBuild"] = ("自主模式", "Autonomous"),
        ["Str_Composer_ModeBuildDesc"] = ("在有风险时询问", "Ask only on risky actions."),
        ["Str_Composer_ModeYolo"] = ("完全访问", "Full access"),
        ["Str_Composer_ModeYoloDesc"] = ("减少确认次数。", "Minimize confirmation prompts."),
        ["Str_Composer_AddAttachment"] = ("添加附件", "Attach file"),
        ["Str_Composer_Predict"] = ("预测下一句（/predict）", "Predict next input (/predict)"),
        ["Str_Composer_Goal"] = ("会话目标（/goal）", "Session goal (/goal)"),
        ["Str_Composer_SendTip"] = ("发送 (Enter · Shift+Enter 换行)", "Send (Enter · Shift+Enter for newline)"),
        ["Str_Composer_Queue"] = ("排队", "Queue"),

        // ── Context Window Popover ───────────────────────────────────────────────
        ["Str_Context_Title"] = ("上下文窗口", "Context Window"),
        ["Str_Context_RefreshTip"] = ("刷新上下文占用", "Refresh context usage"),
        ["Str_Context_EmptyHint"] = ("发送一条消息后可查看上下文构成", "Send a message to inspect context breakdown"),
        ["Str_Context_BreakdownHeader"] = ("构成明细", "Breakdown"),
        ["Str_Context_CompactAction"] = ("压缩上下文 (/compact)", "Compact Context (/compact)"),
        ["Str_Context_Compacting"] = ("正在压缩…", "Compacting…"),
        ["Str_Composer_QueueTip"] = ("加入待发送队列 (Enter · Shift+Enter 换行)", "Add to send queue (Enter · Shift+Enter for newline)"),
        ["Str_Composer_StopTip"] = ("停止当前回合", "Stop current turn"),
        ["Str_Composer_ResumeQueue"] = ("继续发送", "Resume"),
        ["Str_Composer_ClearQueue"] = ("清空队列", "Clear"),
        ["Str_Composer_AcceptPrediction"] = ("采纳", "Accept"),
        ["Str_Composer_AcceptPredictionTip"] = ("把建议追加到输入框", "Append suggestion to input"),
        ["Str_Composer_DismissPrediction"] = ("忽略", "Dismiss"),
        ["Str_Composer_DismissPredictionTip"] = ("丢弃这条建议", "Dismiss this suggestion"),
        ["Str_Composer_EditQueueTip"] = ("放回输入框编辑", "Move back to input for editing"),
        ["Str_Composer_RemoveAttachmentTip"] = ("移除附件", "Remove attachment"),
        ["Str_Composer_GoalTitle"] = ("会话目标", "Session goal"),
        ["Str_Composer_GoalPlaceholder"] = ("输入会话目标（留空保存以清除）", "Enter session goal (leave blank and save to clear)"),
        ["Str_Composer_SaveGoal"] = ("保存目标", "Save goal"),

        // ── Right Drawer ─────────────────────────────────────────────────────────
        ["Str_Drawer_NewTabTip"] = ("新标签页", "New tab"),
        ["Str_Drawer_OpenNewTabTip"] = ("打开新标签页", "Open new tab"),
        ["Str_Drawer_CloseTabTip"] = ("关闭标签页", "Close tab"),
        ["Str_Drawer_CloseDrawerTip"] = ("收起侧面板 (Ctrl+Alt+B)", "Collapse right panel (Ctrl+Alt+B)"),
        ["Str_Drawer_SearchWorkspace"] = ("搜索工作区文件…", "Search workspace files…"),
        ["Str_Drawer_SearchFilesTip"] = ("搜索文件", "Search files"),
        ["Str_Drawer_OpenSection"] = ("打开", "Open"),
        ["Str_Drawer_RecentFiles"] = ("最近打开", "Recent files"),
        ["Str_Drawer_Files"] = ("文件", "Files"),
        ["Str_Drawer_Review"] = ("审查", "Review"),
        ["Str_Drawer_Terminal"] = ("终端", "Terminal"),
        ["Str_Drawer_Plans"] = ("计划", "Plans"),
        ["Str_Drawer_Workflows"] = ("工作流", "Workflows"),
        ["Str_Drawer_Background"] = ("后台任务", "Background"),
        ["Str_Drawer_Workspace"] = ("工作区", "Workspace"),
        ["Str_Drawer_CollapseDirs"] = ("折叠所有目录", "Collapse all folders"),
        ["Str_Drawer_RefreshDirs"] = ("刷新目录", "Refresh directory"),
        ["Str_Drawer_FilterFilesPlaceholder"] = ("筛选文件…（回车全文搜索）", "Filter files… (Enter for content search)"),
        ["Str_Drawer_ClearFilter"] = ("清空筛选", "Clear filter"),
        ["Str_Drawer_BackToDir"] = ("目录", "Files"),
        ["Str_Drawer_BackToDirTip"] = ("返回文件目录", "Back to file tree"),
        ["Str_Drawer_UnsavedTip"] = ("有未保存的修改（Ctrl+S 保存）", "Unsaved changes (Ctrl+S to save)"),
        ["Str_Drawer_SaveFileTip"] = ("保存文件（Ctrl+S）", "Save file (Ctrl+S)"),
        ["Str_Drawer_PreviewMode"] = ("预览", "Preview"),
        ["Str_Drawer_SourceMode"] = ("源码", "Source"),
        ["Str_Drawer_HtmlOpenExternalTip"] = ("在系统浏览器中打开预览", "Open preview in system browser"),
        ["Str_Drawer_HtmlScriptsOnTip"] = ("页面脚本已启用（点击切换为无脚本只读模式）", "Page scripts enabled (click for script-free mode)"),
        ["Str_Drawer_HtmlScriptsOffTip"] = ("页面脚本已禁用（点击允许页面脚本）", "Page scripts disabled (click to allow page scripts)"),
        ["Str_Drawer_WebPreview"] = ("Web 预览", "Web Preview"),
        ["Str_Drawer_WebPreviewUrlPlaceholder"] = ("http://localhost:5173", "http://localhost:5173"),
        ["Str_Drawer_WebPreviewGo"] = ("前往", "Go"),
        ["Str_Drawer_WebPreviewReloadTip"] = ("重新加载预览", "Reload preview"),
        ["Str_Drawer_WebPreviewOpenExternalTip"] = ("在系统浏览器中打开当前地址", "Open current URL in system browser"),
        ["Str_Drawer_WebPreviewSendErrors"] = ("发给 Agent 修复", "Send Errors to Agent"),
        ["Str_Drawer_WebPreviewSendErrorsTip"] = ("将捕获到的控制台与运行时报错插入输入框，方便 Agent 定位修复", "Insert captured runtime/console errors into the Composer for the agent to fix"),
        ["Str_Drawer_WebPreviewClearErrorsTip"] = ("清空当前错误计数", "Clear captured errors"),
        ["Str_Drawer_ReloadFileTip"] = ("从磁盘重新加载文件", "Reload file from disk"),
        ["Str_Drawer_TruncatedBanner"] = ("文件超过 256 KB，当前仅预览前 256 KB（只读）", "File exceeds 256 KB — previewing first 256 KB (read-only)"),
        ["Str_Drawer_BinaryPlaceholder"] = ("二进制文件暂不支持文本预览", "Binary file cannot be previewed as text"),
        ["Str_Drawer_GitChanges"] = ("变更", "Changes"),
        ["Str_Drawer_GitWorktrees"] = ("工作树", "Worktrees"),
        ["Str_Drawer_GitCommitPlaceholder"] = ("输入提交信息…", "Commit message…"),
        ["Str_Drawer_GitGenerateMsg"] = ("AI 生成", "AI message"),
        ["Str_Drawer_GitCommit"] = ("提交", "Commit"),
        ["Str_Drawer_GitStageAll"] = ("全部暂存", "Stage all"),
        ["Str_Drawer_GitUnstageAll"] = ("全部取消", "Unstage all"),
        ["Str_Drawer_PlansTodo"] = ("待办（Todo）", "Tasks (Todo)"),
        ["Str_Drawer_PlansProposals"] = ("计划提议（ExitPlanMode）", "Plan proposals (ExitPlanMode)"),
        ["Str_Drawer_ToolDetailTitle"] = ("工具详情", "Tool details"),
        ["Str_Drawer_ToolDetailEmpty"] = ("点击时间线里的工具卡片可在此查看完整输出", "Click any tool card in the timeline to inspect full output"),

        // ── Terminal Dock ────────────────────────────────────────────────────────
        ["Str_Terminal_Title"] = ("终端", "Terminal"),
        ["Str_Terminal_HideTip"] = ("只收起面板，运行中的进程继续保留", "Hide dock while keeping running process alive"),
        ["Str_Terminal_KillProcess"] = ("结束进程", "Kill process"),
        ["Str_Terminal_KillTip"] = ("终止当前终端中的 shell 进程", "Terminate the running shell process"),
        ["Str_Terminal_Clear"] = ("清屏", "Clear"),
        ["Str_Terminal_InputPlaceholder"] = ("输入命令后回车发送", "Type a command and press Enter"),
        ["Str_Terminal_Cols"] = ("列数", "Cols"),
        ["Str_Terminal_Rows"] = ("行数", "Rows"),

        // ── Settings Navigation & Sections ───────────────────────────────────────
        ["Str_Settings_BackToChat"] = ("返回对话", "Back to chat"),
        ["Str_Settings_BackToChatTip"] = ("返回对话 (Esc)", "Back to chat (Esc)"),
        ["Str_Settings_SearchPlaceholder"] = ("搜索设置…", "Search settings…"),
        ["Str_Settings_NoNavMatch"] = ("未找到匹配的设置项", "No matching settings found"),
        ["Str_Settings_SecBasics"] = ("基础设置", "General"),
        ["Str_Settings_NavAppearance"] = ("外观与工作台", "Appearance & Workspace"),
        ["Str_Settings_NavAccount"] = ("账号与模型", "Account & Models"),
        ["Str_Settings_NavProviders"] = ("自定义 Provider", "Custom Providers"),
        ["Str_Settings_NavRemote"] = ("远端设备 (SSH)", "Remote Hosts (SSH)"),
        ["Str_Settings_NavNotifications"] = ("通知与系统偏好", "Notifications & System"),
        ["Str_Settings_NavShortcuts"] = ("快捷键", "Shortcuts"),
        ["Str_Settings_SecAgent"] = ("Agent 能力", "Agent Capabilities"),
        ["Str_Settings_NavInstructions"] = ("指令与记忆", "Instructions & Memory"),
        ["Str_Settings_NavSubagents"] = ("Subagents", "Subagents"),
        ["Str_Settings_SecData"] = ("数据与统计", "Data & Analytics"),
        ["Str_Settings_NavProjects"] = ("项目与回收站", "Projects & Trash"),
        ["Str_Settings_NavDiagnostics"] = ("诊断与日志", "Diagnostics & Logs"),

        // ── Settings: Appearance & Language ──────────────────────────────────────
        ["Str_Settings_AppearanceGroup"] = ("界面", "Interface"),
        ["Str_Settings_ThemeMode"] = ("主题", "Theme"),
        ["Str_Settings_ThemeLight"] = ("浅色", "Light"),
        ["Str_Settings_ThemeDark"] = ("深色", "Dark"),
        ["Str_Settings_ThemeSystem"] = ("跟随系统", "System"),
        ["Str_Settings_UiLanguage"] = ("界面语言", "Language"),
        ["Str_Settings_LangZhCn"] = ("简体中文", "简体中文"),
        ["Str_Settings_LangEnUs"] = ("English", "English"),
        ["Str_Settings_LangSystem"] = ("跟随系统", "System"),
        ["Str_Settings_UiFontSize"] = ("界面字号", "UI font size"),
        ["Str_Settings_DecUiFont"] = ("减小界面字号", "Decrease UI font size"),
        ["Str_Settings_IncUiFont"] = ("增大界面字号", "Increase UI font size"),
        ["Str_Settings_CodeGroup"] = ("代码", "Code"),
        ["Str_Settings_LightCodeTheme"] = ("浅色代码主题", "Light code theme"),
        ["Str_Settings_DarkCodeTheme"] = ("深色代码主题", "Dark code theme"),
        ["Str_Settings_ShowLineNumbers"] = ("显示行号", "Show line numbers"),
        ["Str_Settings_WordWrap"] = ("长行自动换行", "Word wrap"),
        ["Str_Settings_CodeFontSize"] = ("代码字号", "Code font size"),
        ["Str_Settings_DecCodeFont"] = ("减小代码字号", "Decrease code font size"),
        ["Str_Settings_IncCodeFont"] = ("增大代码字号", "Increase code font size"),
        ["Str_Settings_LayoutGroup"] = ("状态栏", "Status bar"),
        ["Str_Settings_StatusBarStyle"] = ("状态栏样式", "Status bar style"),
        ["Str_Settings_ShowStatusBar"] = ("显示底部状态条", "Show bottom status bar"),

        // ── Settings: Account & Models ───────────────────────────────────────────
        ["Str_Settings_Login"] = ("登录", "Sign in"),
        ["Str_Settings_CancelLogin"] = ("取消登录", "Cancel sign-in"),
        ["Str_Settings_Logout"] = ("退出登录", "Sign out"),
        ["Str_Settings_AuthProvider"] = ("认证 Provider", "Auth provider"),
        ["Str_Settings_OfficialQuota"] = ("官方订阅额度", "Official plan quota"),
        ["Str_Settings_RefreshQuotaTip"] = ("刷新套餐额度", "Refresh plan quota"),
        ["Str_Settings_ModelProviders"] = ("自定义模型供应商", "Custom model providers"),
        ["Str_Settings_AddProvider"] = ("新建供应商", "Add provider"),
        ["Str_Settings_ApplySelectedModels"] = ("应用所选模型", "Apply selected models"),
        ["Str_Settings_SaveProvider"] = ("保存配置", "Save provider"),
        ["Str_Settings_TestConnectivity"] = ("测试连通性", "Test connection"),
        ["Str_Settings_FetchModels"] = ("拉取模型列表", "Fetch models"),

        // ── Settings: Other sections ─────────────────────────────────────────────
        ["Str_Settings_SavePreferences"] = ("保存偏好", "Save preferences"),
        ["Str_Settings_SaveInstructions"] = ("保存指令", "Save instructions"),
        ["Str_Settings_RestoreProject"] = ("恢复项目", "Restore project"),
        ["Str_Settings_CheckUpdates"] = ("检查更新", "Check for updates"),
        ["Str_Settings_ExportDiagnostics"] = ("导出脱敏快照", "Export sanitized snapshot"),
        ["Str_Settings_ApplyAndRestart"] = ("应用并重启", "Apply & restart"),
        ["Str_Settings_SaveHost"] = ("保存主机", "Save host"),

        // ── Plugins / Automation / Insights / Command Palette ────────────────────
        ["Str_Plugins_Title"] = ("扩展中心", "Extensions"),
        ["Str_Plugins_LocalScope"] = ("本机 · 用户", "Local · User"),
        ["Str_Plugins_TabPlugins"] = ("插件", "Plugins"),
        ["Str_Plugins_TabSkills"] = ("技能", "Skills"),
        ["Str_Plugins_SearchPlugins"] = ("搜索已安装插件…", "Search installed plugins…"),
        ["Str_Plugins_SearchMcp"] = ("搜索 MCP 服务器…", "Search MCP servers…"),
        ["Str_Plugins_SearchSkills"] = ("搜索技能…", "Search skills…"),
        ["Str_Plugins_RefreshTip"] = ("刷新插件列表", "Refresh plugins"),
        ["Str_Plugins_NativeSection"] = ("Z-Avalonia 原生扩展", "Z-Avalonia Native Extensions"),
        ["Str_Plugins_Installed"] = ("已安装", "Installed"),
        ["Str_Plugins_BrowseMarketplace"] = ("浏览插件市场", "Browse marketplace"),
        ["Str_Plugins_Add"] = ("添加", "Add"),
        ["Str_Automation_Title"] = ("自动化", "Automation"),
        ["Str_Automation_New"] = ("新建自动化", "New automation"),
        ["Str_Insights_Title"] = ("上下文洞察", "Context Insights"),
        ["Str_Insights_Scope"] = ("范围", "Scope"),
        ["Str_Insights_Window"] = ("时间窗", "Window"),
        ["Str_Insights_Sort"] = ("排序", "Sort"),
        ["Str_Palette_Placeholder"] = ("输入命令、设置项或快捷键…", "Type a command, setting, or shortcut…"),

        // ── Dialogs ──────────────────────────────────────────────────────────────
        ["Str_Dialog_ModelPickerTitle"] = ("选择模型", "Select model"),
        ["Str_Dialog_ModelSearchPlaceholder"] = ("搜索模型或供应商…", "Search models or providers…"),
        ["Str_Dialog_RenameTitle"] = ("重命名会话", "Rename session"),
        ["Str_Dialog_SearchTitle"] = ("搜索对话内容", "Find in transcript"),
        ["Str_Dialog_OpenWorkspaceTitle"] = ("打开工作区", "Open workspace"),
        ["Str_Dialog_TrustTitle"] = ("工作区信任管理", "Workspace trust"),
        ["Str_Dialog_WorkflowsTitle"] = ("项目工作流", "Project workflows"),
        ["Str_Dialog_ChangesTitle"] = ("本轮文件改动", "Turn file changes"),
    };
}
