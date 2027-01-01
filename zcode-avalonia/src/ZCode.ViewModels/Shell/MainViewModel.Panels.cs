using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.DeepLinks;
using ZCode.ViewModels.Git;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Terminal;

namespace ZCode.ViewModels.Shell;

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    partial void OnActiveWorkspacePageChanged(string value)
    {
        if (!string.Equals(value, "settings", StringComparison.Ordinal))
        {
            Settings.Shortcuts.CancelRecording();
        }
        OnPropertyChanged(nameof(IsChatVisible));
        OnPropertyChanged(nameof(IsSettingsOpen));
        OnPropertyChanged(nameof(IsAutomationPageOpen));
        OnPropertyChanged(nameof(IsPluginsPageOpen));
        OnPropertyChanged(nameof(IsInsightsPageOpen));
        OnPropertyChanged(nameof(IsSidebarShown));
        OnPropertyChanged(nameof(EffectiveSidebarWidth));
        OnPropertyChanged(nameof(EffectiveSidebarOpacity));
    }

    [RelayCommand]
    public void CloseWorkspacePage()
    {
        if (ActiveWorkspacePage == "chat") return;
        var wasSettings = IsSettingsOpen;
        ActiveWorkspacePage = "chat";
        if (wasSettings) Settings.StopMetricsPolling();
    }

    [RelayCommand]
    public void CloseSettings() => CloseWorkspacePage();

    partial void OnIsGroupManagerOpenChanged(bool value) =>
        OnPropertyChanged(nameof(GroupManagerToggleLabel));

    private void OnTaskNotification(TaskNotification notification)
    {
        _dispatcher.Post(() =>
        {
            NotificationCount++;
            LastNotificationKind = notification.Kind;
            LastNotificationSessionId = notification.SessionId;
            if (string.Equals(notification.Kind, "turn_completed", StringComparison.Ordinal) &&
                !string.IsNullOrEmpty(notification.SessionId) &&
                string.Equals(notification.SessionId, Session.SessionId, StringComparison.Ordinal))
            {
                Session.FinishStreaming(TurnEndReason.Completed);
            }
            StatusText = $"通知：{notification.Title}";
            NotificationReceived?.Invoke(notification);
        });
    }

    /// <summary>Tell hostd which session is visible so background completions can notify.</summary>
    public async Task ReportNotificationFocusAsync(bool focused, CancellationToken ct = default)
    {
        IsSessionForeground = focused;
        if (_notifications is null || !IsConnected) return;
        try
        {
            await _notifications.ReportFocusAsync(Session.SessionId, focused, ct);
        }
        catch (Exception ex)
        {
            // Shutdown/unload closes the transport while this fire-and-forget report is in
            // flight. That is expected cancellation, not an error: keep it out of the error log.
            if (IsTeardownCancellation(ex, ct))
            {
                _log.Log(RpcLogLevel.Debug, "notification focus report skipped during teardown");
            }
            else
            {
                _log.Log(RpcLogLevel.Info, "notification focus report failed: " + ex.Message);
            }
        }
    }

    private static bool IsTeardownCancellation(Exception ex, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return true;
        if (ex is OperationCanceledException or ObjectDisposedException) return true;
        var message = ex.Message;
        return message.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("closed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("disposed", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("connection reset", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("broken pipe", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Open standalone Automation workspace page inside MainWindow (sidebar stays visible).</summary>
    [RelayCommand]
    private async Task OpenAutomationAsync()
    {
        IsSessionMenuOpen = false;
        if (ActiveWorkspacePage == "settings") Settings.StopMetricsPolling();
        ActiveWorkspacePage = "automation";
        try
        {
            await Automation.LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText = "读取自动化任务失败：" + ex.Message;
        }
    }

    /// <summary>Open standalone Plugins workspace page inside MainWindow (sidebar stays visible).</summary>
    [RelayCommand]
    private async Task OpenPluginsPageAsync()
    {
        IsSessionMenuOpen = false;
        if (ActiveWorkspacePage == "settings") Settings.StopMetricsPolling();
        ActiveWorkspacePage = "plugins";
        try
        {
            await Settings.Plugins.LoadAsync();
            await Settings.Mcp.LoadAsync();
            await Settings.Skills.LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText = "读取插件信息失败：" + ex.Message;
        }
    }

    /// <summary>Open standalone Context Insights workspace page inside MainWindow (sidebar stays visible).</summary>
    [RelayCommand]
    private async Task OpenInsightsPageAsync()
    {
        if (!IsContextInsightsActive)
        {
            StatusText = "「上下文洞察」插件未安装或已停用，可在扩展中心启用。";
            return;
        }
        IsSessionMenuOpen = false;
        if (ActiveWorkspacePage == "settings") Settings.StopMetricsPolling();
        ActiveWorkspacePage = "insights";
        try
        {
            await Settings.UsageDetail.RefreshCommand.ExecuteAsync(null);
        }
        catch (Exception ex)
        {
            StatusText = "读取上下文洞察失败：" + ex.Message;
        }
    }

    private void OnClientPluginStateChanged(string pluginId)
    {
        if (Volatile.Read(ref _disposed) != 0) return;
        _dispatcher.Post(() =>
        {
            if (Volatile.Read(ref _disposed) != 0) return;
            OnPropertyChanged(nameof(IsSystemMonitorActive));
            OnPropertyChanged(nameof(IsContextInsightsActive));
            OnPropertyChanged(nameof(IsAutonomousDecisionActive));
            OnPropertyChanged(nameof(IsWebPreviewStudioActive));
            OnPropertyChanged(nameof(ShowPreviewErrorBadge));

            if (string.Equals(pluginId, ClientPluginIds.SystemMonitor, StringComparison.Ordinal))
            {
                if (IsSystemMonitorActive) SystemMonitor.Start();
                else SystemMonitor.Stop();
            }
            else if (string.Equals(pluginId, ClientPluginIds.ContextInsights, StringComparison.Ordinal))
            {
                if (!IsContextInsightsActive && ActiveWorkspacePage == "insights")
                {
                    ActiveWorkspacePage = "chat";
                }
            }
            else if (string.Equals(pluginId, ClientPluginIds.WebPreviewStudio, StringComparison.Ordinal))
            {
                if (!IsWebPreviewStudioActive)
                {
                    UpdatePreviewConsoleErrors([]);
                    CloseRightDrawerTab("webpreview");
                    if (IsWebPreviewPanelVisible)
                    {
                        ApplyRightDrawerTab("home");
                    }
                    WebPreview.Reset();
                }
                else
                {
                    WebPreview.ApplyConfigDefaultUrl(_clientPlugins.GetWebPreviewStudioConfig().DefaultDevServerUrl);
                }
            }

            CommandPalette.SetStaticEntries(BuildStaticPaletteEntries());
        });
    }

    private PermissionGateContext BuildPermissionGateContext(string sessionId)
    {
        var key = string.IsNullOrWhiteSpace(sessionId) ? (Session.SessionId ?? string.Empty) : sessionId;
        string? latestUser = null;
        if (!string.IsNullOrEmpty(key) && _latestUserPromptBySession.TryGetValue(key, out var cached))
        {
            latestUser = cached;
        }
        else
        {
            // Fallback to the latest raw user card in the active session (strictly excluding assistant text/reasoning).
            for (var i = Session.Cards.Cards.Count - 1; i >= 0; i--)
            {
                var card = Session.Cards.Cards[i];
                if (card.IsUser && !string.IsNullOrWhiteSpace(card.Text))
                {
                    latestUser = card.Text;
                    break;
                }
            }
        }

        var mode = !string.IsNullOrWhiteSpace(Composer.Mode)
            ? Composer.Mode
            : Session.Mode;
        var root = !string.IsNullOrWhiteSpace(Session.WorkspacePath)
            ? Session.WorkspacePath
            : Projects.SelectedProject?.PrimaryRoot;
        return new PermissionGateContext(mode, root, latestUser);
    }

    private void OnPermissionAutoResolved(PermissionRequest request, PermissionGateResult result)
    {
        _dispatcher.Post(() =>
        {
            var action = result.Outcome == PermissionGateOutcome.AutoApprove ? "已自动放行" : "已自动拦截";
            var tool = string.IsNullOrWhiteSpace(request.ToolName) ? "操作" : request.ToolName;
            var ms = result.LatencyMs.HasValue ? $" ({result.LatencyMs.Value}ms)" : string.Empty;
            StatusText = $"[决策门控] {action} {tool}{ms}：{result.Reason}";
        });
    }

    /// <summary>Open the workflow window: refresh saved workflows and this session's runs.</summary>
    [RelayCommand]
    private async Task OpenWorkflowsAsync()
    {
        await Workflows.LoadAsync();
        await Workflows.LoadSessionRunsAsync(Session.SessionId);
        WorkflowsRequested?.Invoke();
    }

    [RelayCommand]
    private void RequestOpenWorkspace() => OpenWorkspaceRequested?.Invoke();

    [RelayCommand]
    private void ToggleSessionMenu() => IsSessionMenuOpen = !IsSessionMenuOpen;

    [RelayCommand]
    private void CloseSessionMenu() => IsSessionMenuOpen = false;

    [RelayCommand]
    private void ToggleGroupManager() => IsGroupManagerOpen = !IsGroupManagerOpen;

    partial void OnIsSidebarSearchOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSidebarSearchVisible));
        OnPropertyChanged(nameof(SidebarSearchAnimatedHeight));
        OnPropertyChanged(nameof(SidebarSearchOpacity));
    }

    [RelayCommand]
    private void ToggleSidebarSearch() => IsSidebarSearchOpen = !IsSidebarSearchOpen;

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.Account))
        {
            OnPropertyChanged(nameof(AccountDisplayName));
            OnPropertyChanged(nameof(AccountMonogram));
        }
    }

    [RelayCommand]
    private async Task OpenRecycleBinAsync() => await OpenSettingsAtAsync("projects");

    [RelayCommand]
    private void OpenCommandPalette() => CommandPalette.Open();

    /// <summary>One-key light/dark switch for the title bar and Ctrl+Shift+L.</summary>
    [RelayCommand]
    private void ToggleLightDarkTheme() => Layout.ThemeMode = Layout.IsDarkTheme ? "light" : "dark";

    [RelayCommand]
    private async Task OpenSettingsAtAsync(string? section)
    {
        IsSessionMenuOpen = false;
        Settings.SelectSection(string.IsNullOrWhiteSpace(section) ? "basics" : section);
        ActiveWorkspacePage = "settings";
        Settings.StartMetricsPolling();
        try
        {
            await Settings.LoadAsync();
        }
        catch (Exception ex)
        {
            StatusText = "读取设置失败：" + ex.Message;
        }
    }

    private IEnumerable<CommandPaletteEntryViewModel> BuildStaticPaletteEntries()
    {
        var shortcuts = Settings.Shortcuts;
        yield return Palette("新建会话", "创建一个新的工作会话", "会话", shortcuts.GetGesture(ShortcutActionIds.NewSession),
            "new session 新建 会话", async () => await NewSessionCommand.ExecuteAsync(null));
        yield return Palette("切换深/浅主题", "在深色与浅色之间切换", "外观", shortcuts.GetGesture(ShortcutActionIds.ToggleTheme),
            "theme dark light 主题 深色 浅色", () =>
        {
            ToggleLightDarkThemeCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("切换状态条样式", "默认 / 胶囊 / 紧凑循环切换", "外观", "",
            "status bar 状态条 默认 胶囊 紧凑", () =>
        {
            Layout.CycleStatusBarStyleCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("打开设置", "基础设置 / Agent 能力 / 数据与统计", "设置", shortcuts.GetGesture(ShortcutActionIds.OpenSettings),
            "settings 设置 preferences", async () => await OpenSettingsAtAsync("basics"));
        if (IsContextInsightsActive)
        {
            yield return Palette("打开上下文洞察", "用量、模型、会话、项目与成本明细", "设置", "",
                "stats usage insights 统计 洞察 用量 token 费用", async () => await OpenInsightsPageAsync());
        }
        yield return Palette("开关左侧栏", "显示或隐藏项目与任务列表", "布局", shortcuts.GetGesture(ShortcutActionIds.ToggleSidebar),
            "sidebar 侧栏 项目 任务", () =>
        {
            Layout.ToggleSidebarCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("开关右侧抽屉", "显示或隐藏检查器抽屉", "布局", shortcuts.GetGesture(ShortcutActionIds.ToggleRightDrawer),
            "drawer inspector 右抽屉 检查器", () =>
        {
            Layout.ToggleRightDrawerCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("开关底部终端", "显示或隐藏 PTY 终端", "布局", shortcuts.GetGesture(ShortcutActionIds.ToggleTerminal),
            "terminal pty 终端", () =>
        {
            Layout.ToggleTerminalCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("右侧抽屉：文件", "文件树、搜索与预览", "抽屉", "",
            "files 文件 树 搜索", async () => await OpenFilesCommand.ExecuteAsync(null));
        yield return Palette("右侧抽屉：Git", "变更、暂存、提交与工作树", "抽屉", "",
            "git 变更 提交 工作树", async () => await RefreshGitCommand.ExecuteAsync(null));
        yield return Palette("右侧抽屉：计划", "Todo 与 ExitPlanMode 提议", "抽屉", "",
            "plans todo 计划", async () => await OpenPlansCommand.ExecuteAsync(null));
        yield return Palette("右侧抽屉：工作流", "动态工作流列表与运行", "抽屉", "",
            "workflows 工作流", () =>
        {
            Layout.SetRightDrawerTabCommand.Execute("workflows");
            return Task.CompletedTask;
        });
        yield return Palette("右侧抽屉：后台任务", "后台 bash 与捕获输出", "抽屉", "",
            "background bash 后台", async () => await OpenBackgroundTasksCommand.ExecuteAsync(null));
        if (IsWebPreviewStudioActive)
        {
            yield return Palette("右侧抽屉：Web 预览", "本地 Dev Server 实时预览与控制台报错捕获", "抽屉", "",
                "web preview dev server localhost 预览 调试", () =>
            {
                OpenWebPreviewCommand.Execute(null);
                return Task.CompletedTask;
            });
        }
        yield return Palette("压缩上下文", "执行 /compact 释放上下文窗口", "Agent", "",
            "compact context 压缩 上下文", async () => await CompactContextCommand.ExecuteAsync(null));
        yield return Palette("搜索会话内容", "在转录中查找文本", "会话", shortcuts.GetGesture(ShortcutActionIds.SearchTranscript),
            "search find 搜索 查找", async () => await SearchCommand.ExecuteAsync(null));
        yield return Palette("导出会话为 Markdown", "将当前会话转录导出为 .md 文件", "会话", "",
            "export markdown md 导出 会话", () =>
        {
            ExportMarkdownRequested?.Invoke();
            return Task.CompletedTask;
        });
        yield return Palette("打开工作流窗口", "独立工作流编辑器", "窗口", "",
            "workflow window 工作流 窗口", async () => await OpenWorkflowsCommand.ExecuteAsync(null));
        yield return Palette("打开自动化", "定时任务与 Off-Peak", "窗口", "",
            "automation cron 自动化 定时", async () => await OpenAutomationCommand.ExecuteAsync(null));
        yield return Palette("信任与权限设置", "Hooks / MCP 信任审查", "窗口", "",
            "trust hooks mcp 信任 权限", async () => await OpenTrustReviewCommand.ExecuteAsync(null));
        yield return Palette("打开工作区", "选择一个本地文件夹作为工作区", "工作区", shortcuts.GetGesture(ShortcutActionIds.OpenWorkspace),
            "workspace folder 工作区 文件夹 打开", () =>
        {
            RequestOpenWorkspaceCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("切换模型", "打开模型选择窗口", "会话", "",
            "model provider 模型", async () => await OpenModelPickerCommand.ExecuteAsync(null));
    }

    private IEnumerable<CommandPaletteEntryViewModel> BuildDynamicPaletteEntries()
    {
        foreach (var project in Projects.Projects.Take(8))
        {
            var target = project;
            yield return new CommandPaletteEntryViewModel(
                "打开项目：" + target.Name,
                target.PrimaryRoot,
                "最近项目",
                string.Empty,
                target.Name + " project 项目",
                () =>
                {
                    Projects.Select(target);
                    StatusText = "项目：" + target.Name;
                    return Task.CompletedTask;
                });
        }

        foreach (var task in Tasks.Items.Take(8))
        {
            var target = task;
            yield return new CommandPaletteEntryViewModel(
                "打开会话：" + target.Title,
                target.PhaseLabel + " · " + target.UpdatedLabel,
                "最近会话",
                string.Empty,
                target.Title + " session 会话",
                async () =>
                {
                    await ActivateSessionAsync(target.TaskId,
                        Projects.SelectedProject?.PrimaryRoot);
                });
        }
    }

    private static CommandPaletteEntryViewModel Palette(string title, string subtitle, string group,
        string shortcut, string keywords, Func<Task> invoke) =>
        new(title, subtitle, group, shortcut, keywords, invoke);

    /// <summary>Open settings inside the main window (account/model/runtime).</summary>
    [RelayCommand]
    private async Task OpenSettingsAsync() => await OpenSettingsAtAsync("basics");

    /// <summary>Show the independent model picker window (never a Flyout).</summary>
    [RelayCommand]
    private async Task OpenModelPickerAsync()
    {
        IsSessionMenuOpen = false;
        await LoadComposerModelsAsync();
        if (!Session.HasSession)
        {
            StatusText = "请先创建会话再切换模型（model.select 需要 sessionId）";
            return;
        }

        ModelPickerRequested?.Invoke();
    }

    [RelayCommand]
    private async Task RefreshGitAsync()
    {
        Layout.RightDrawerTab = "git";
        Layout.RightDrawerOpen = true;
        ApplyRightDrawerTab("git");
        await Git.RefreshAsync();
        StatusBar.SetGit(Git.BranchLabel, Git.CountLabel);
        StatusText = Git.StatusLabel;
    }

    [RelayCommand]
    private async Task OpenTerminalAsync()
    {
        Layout.TerminalVisible = true;
        IsTerminalPanelVisible = true;
        await Terminal.OpenAsync();
        StatusText = Terminal.StatusText;
    }

    /// <summary>Show the workspace file browser (fs.list/read/write + fs.watch refresh).</summary>
    [RelayCommand]
    private async Task OpenFilesAsync()
    {
        Layout.RightDrawerTab = "files";
        Layout.RightDrawerOpen = true;
        ApplyRightDrawerTab("files");
        if (HasFiles) await Files.LoadAsync();
        StatusText = Files.StatusText;
    }

    [RelayCommand]
    private async Task RefreshFilesAsync()
    {
        if (!HasFiles) return;
        await Files.RefreshAsync();
        StatusText = Files.StatusText;
    }

    [RelayCommand]
    private void ToggleRightPanel() => Layout.RightDrawerOpen = !Layout.RightDrawerOpen;

    /// <summary>Open the minimal plan/todo panel (right column, never a Flyout).</summary>
    [RelayCommand]
    private async Task OpenPlansAsync()
    {
        Layout.RightDrawerTab = "plans";
        Layout.RightDrawerOpen = true;
        ApplyRightDrawerTab("plans");
        await Plans.RefreshAsync();
        StatusText = Plans.StatusText;
    }

    /// <summary>Open the background bash/task panel.</summary>
    [RelayCommand]
    private async Task OpenBackgroundTasksAsync()
    {
        Layout.RightDrawerTab = "background";
        Layout.RightDrawerOpen = true;
        ApplyRightDrawerTab("background");
        await BackgroundTasks.RefreshAsync();
        StatusText = BackgroundTasks.StatusText;
    }

    /// <summary>One-click context compaction from the status bar.</summary>
    [RelayCommand]
    private async Task CompactContextAsync()
    {
        await Context.CompactAsync();
        StatusText = Context.StatusText;
    }

    /// <summary>Refresh the context occupancy readout (status bar / header).</summary>
    [RelayCommand]
    private async Task RefreshContextAsync()
    {
        await Context.RefreshAsync();
        StatusText = Context.StatusText;
    }

    /// <summary>Open the standalone hooks/MCP trust review window (never a Flyout).</summary>
    [RelayCommand]
    private async Task OpenTrustReviewAsync()
    {
        IsSessionMenuOpen = false;
        TrustRequested?.Invoke();
        await Trust.LoadAsync();
        if (!string.IsNullOrEmpty(Trust.StatusText)) StatusText = Trust.StatusText;
    }

    /// <summary>Terminate the shell process (Ctrl+J/E2E shortcut path expects the dock gone too).</summary>
    [RelayCommand]
    private async Task CloseTerminalAsync()
    {
        await Terminal.CloseAsync();
        Layout.TerminalVisible = false;
        StatusText = Terminal.StatusText;
    }

    /// <summary>Collapse the dock without touching the PTY, so a running dev server keeps going.</summary>
    [RelayCommand]
    private void HideTerminal()
    {
        Layout.TerminalVisible = false;
        StatusText = Terminal.IsOpen
            ? "已隐藏终端（进程仍在后台运行）"
            : "已隐藏终端";
    }

    private void OnLayoutPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(WorkbenchLayoutViewModel.RightDrawerTab):
                ApplyRightDrawerTab(Layout.RightDrawerTab);
                LoadRightDrawerTab(Layout.RightDrawerTab);
                break;
            case nameof(WorkbenchLayoutViewModel.TerminalVisible):
                IsTerminalPanelVisible = Layout.TerminalVisible;
                break;
            case nameof(WorkbenchLayoutViewModel.SidebarVisible):
            case nameof(WorkbenchLayoutViewModel.SidebarWidth):
                OnPropertyChanged(nameof(IsSidebarShown));
                OnPropertyChanged(nameof(EffectiveSidebarWidth));
                OnPropertyChanged(nameof(EffectiveSidebarOpacity));
                break;
        }
    }

    /// <summary>Point every right-column panel at one persisted drawer tab or an open file tab.</summary>
    private void ApplyRightDrawerTab(string tab)
    {
        if (RightDrawerTabItem.ExtractFilePath(tab) is { Length: > 0 } filePath)
        {
            var openTab = Files.SelectFileTab(filePath);
            if (openTab is null)
            {
                tab = "files";
            }
            else
            {
                IsHomePanelVisible = false;
                IsGitPanelVisible = false;
                IsFilesPanelVisible = false;
                IsPlansPanelVisible = false;
                IsBackgroundPanelVisible = false;
                IsWorkflowsPanelVisible = false;
                IsToolPanelVisible = false;
                IsWebPreviewPanelVisible = false;
                ActiveFileTab = openTab;
                IsFileViewerPanelVisible = true;
                EnsureRightDrawerTabOpen(openTab.TabKey);
                OnFileTabDirtyChanged(openTab);
                return;
            }
        }

        if (tab == "webpreview" && !IsWebPreviewStudioActive)
        {
            tab = "home";
        }

        IsFileViewerPanelVisible = false;
        IsHomePanelVisible = tab == "home";
        IsGitPanelVisible = tab == "git";
        IsFilesPanelVisible = tab == "files";
        IsPlansPanelVisible = tab == "plans";
        IsBackgroundPanelVisible = tab == "background";
        IsWorkflowsPanelVisible = tab == "workflows";
        IsToolPanelVisible = tab == "tool";
        IsWebPreviewPanelVisible = tab == "webpreview";
        if (IsWebPreviewPanelVisible)
        {
            WebPreview.EnsureInitialized();
        }
        EnsureRightDrawerTabOpen(tab);
    }

    private void OnFileTabOpened(OpenFileTabViewModel tab)
    {
        ActiveFileTab = tab;
        Layout.RightDrawerOpen = true;
        ApplyRightDrawerTab(tab.TabKey);
    }

    private void OnFileTabDirtyChanged(OpenFileTabViewModel tab)
    {
        foreach (var item in OpenRightDrawerTabs)
        {
            if (string.Equals(item.Key, tab.TabKey, StringComparison.Ordinal))
            {
                item.IsDirty = tab.IsDirty;
                break;
            }
        }
    }

    private void OnWorkspaceFileTabsCleared()
    {
        for (var i = OpenRightDrawerTabs.Count - 1; i >= 0; i--)
        {
            if (OpenRightDrawerTabs[i].IsFileTab)
            {
                OpenRightDrawerTabs.RemoveAt(i);
            }
        }

        ActiveFileTab = null;
        if (IsFileViewerPanelVisible)
        {
            ApplyRightDrawerTab("files");
        }
    }

    private void EnsureRightDrawerTabOpen(string tab)
    {
        var key = string.IsNullOrWhiteSpace(tab) ? "home" : tab;
        RightDrawerTabItem? existing = null;
        foreach (var item in OpenRightDrawerTabs)
        {
            if (string.Equals(item.Key, key, StringComparison.Ordinal))
            {
                existing = item;
                break;
            }
        }

        if (existing is null)
        {
            existing = new RightDrawerTabItem(key, RightDrawerTabItem.TitleFor(key), isActive: true);
            OpenRightDrawerTabs.Add(existing);
        }

        foreach (var item in OpenRightDrawerTabs)
        {
            item.IsActive = ReferenceEquals(item, existing);
        }
    }

    [RelayCommand]
    private void OpenNewDrawerTab()
    {
        Layout.RightDrawerOpen = true;
        Layout.RightDrawerTab = "home";
        ApplyRightDrawerTab("home");
    }

    [RelayCommand]
    private void SelectRightDrawerTab(string? key)
    {
        var target = string.IsNullOrWhiteSpace(key) ? "home" : key;
        Layout.RightDrawerOpen = true;
        if (!RightDrawerTabItem.IsFileTabKey(target))
        {
            Layout.RightDrawerTab = target;
        }
        ApplyRightDrawerTab(target);
    }

    [RelayCommand]
    private void CloseRightDrawerTab(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var index = -1;
        for (var i = 0; i < OpenRightDrawerTabs.Count; i++)
        {
            if (string.Equals(OpenRightDrawerTabs[i].Key, key, StringComparison.Ordinal))
            {
                index = i;
                break;
            }
        }

        if (index < 0) return;
        var wasActive = OpenRightDrawerTabs[index].IsActive;
        OpenRightDrawerTabs.RemoveAt(index);

        if (RightDrawerTabItem.ExtractFilePath(key) is { Length: > 0 } rel)
        {
            Files.CloseFileTab(rel);
            if (ReferenceEquals(ActiveFileTab?.RelativePath, rel) ||
                string.Equals(ActiveFileTab?.RelativePath, rel, StringComparison.Ordinal))
            {
                ActiveFileTab = Files.ActiveFileTab;
            }
        }

        if (OpenRightDrawerTabs.Count == 0)
        {
            if (string.Equals(key, "home", StringComparison.Ordinal))
            {
                Layout.RightDrawerOpen = false;
                EnsureRightDrawerTabOpen("home");
            }
            else
            {
                Layout.RightDrawerTab = "home";
                ApplyRightDrawerTab("home");
            }

            return;
        }

        if (wasActive)
        {
            var next = OpenRightDrawerTabs[Math.Clamp(index - 1, 0, OpenRightDrawerTabs.Count - 1)];
            if (!next.IsFileTab)
            {
                Layout.RightDrawerTab = next.Key;
            }
            ApplyRightDrawerTab(next.Key);
        }
    }

    [RelayCommand]
    private async Task SearchFilesFromDrawerHomeAsync()
    {
        Layout.RightDrawerOpen = true;
        Layout.RightDrawerTab = "files";
        ApplyRightDrawerTab("files");
        if (HasFiles)
        {
            if (Files.Entries.Count == 0)
            {
                await Files.LoadAsync();
            }

            if (!string.IsNullOrWhiteSpace(Files.SearchQuery))
            {
                await Files.SearchCommand.ExecuteAsync(null);
            }

            StatusText = Files.StatusText;
        }
    }

    [RelayCommand]
    private async Task OpenRecentFileFromHomeAsync(RecentFileItem? item)
    {
        if (item is null) return;
        Layout.RightDrawerOpen = true;
        if (HasFiles)
        {
            if (Files.Entries.Count == 0)
            {
                await Files.LoadAsync();
            }

            await Files.OpenFileAsync(item.RelativePath);
            StatusText = Files.StatusText;
        }
    }

    /// <summary>Lazily populate a drawer tab the first time it becomes visible.</summary>
    private void LoadRightDrawerTab(string tab)
    {
        switch (tab)
        {
            case "files" when HasFiles:
                _ = Files.LoadAsync();
                break;
            case "plans":
                _ = Plans.RefreshAsync();
                break;
            case "background":
                _ = BackgroundTasks.RefreshAsync();
                break;
            case "workflows" when HasWorkflows:
                _ = Workflows.LoadAsync();
                break;
        }
    }

    partial void OnIsHomePanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "home") Layout.RightDrawerTab = "home";
    }

    partial void OnIsGitPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "git") Layout.RightDrawerTab = "git";
    }

    partial void OnIsFilesPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "files") Layout.RightDrawerTab = "files";
    }

    partial void OnIsPlansPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "plans") Layout.RightDrawerTab = "plans";
    }

    partial void OnIsBackgroundPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "background")
        {
            Layout.RightDrawerTab = "background";
        }
    }

    partial void OnIsWorkflowsPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "workflows")
        {
            Layout.RightDrawerTab = "workflows";
        }
    }

    partial void OnIsToolPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "tool")
        {
            Layout.RightDrawerTab = "tool";
        }
    }

    partial void OnIsWebPreviewPanelVisibleChanged(bool value)
    {
        if (value && Layout is not null && Layout.RightDrawerTab != "webpreview")
        {
            Layout.RightDrawerTab = "webpreview";
        }
    }

    partial void OnPreviewConsoleErrorCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasPreviewConsoleErrors));
        OnPropertyChanged(nameof(ShowPreviewErrorBadge));
        OnPropertyChanged(nameof(PreviewErrorBadgeLabel));
        ActiveFileTab?.SetPreviewConsoleErrorCount(value);
    }

    /// <summary>Updates the active preview's captured console/runtime errors (called on UI thread).</summary>
    public void UpdatePreviewConsoleErrors(IReadOnlyList<ZCode.Domain.Preview.HtmlPreviewConsoleError> errors)
    {
        var snapshot = errors is null || errors.Count == 0 ? [] : errors.ToArray();
        _previewConsoleErrors = snapshot;
        PreviewConsoleErrorCount = snapshot.Length;
        OnPropertyChanged(nameof(PreviewConsoleErrors));
        ActiveFileTab?.SetPreviewConsoleErrorCount(snapshot.Length);
    }

    [RelayCommand]
    public void OpenWebPreview()
    {
        if (!IsWebPreviewStudioActive)
        {
            StatusText = ZCode.Domain.Localization.AppStrings.Pick(
                "「Web 预览增强」插件未安装或已停用，可在扩展中心启用。",
                "Web Preview Studio plugin is not enabled. Enable it in Extensions.");
            return;
        }

        Layout.RightDrawerOpen = true;
        Layout.RightDrawerTab = "webpreview";
        ApplyRightDrawerTab("webpreview");
    }

    [RelayCommand]
    public void SendPreviewErrorsToAgent()
    {
        if (!IsWebPreviewStudioActive || _previewConsoleErrors.Count == 0) return;

        var targetLabel = IsWebPreviewPanelVisible
            ? (WebPreview.ActiveUrl ?? WebPreview.UrlInput)
            : ActiveFileTab is { IsHtmlFile: true } tab
                ? tab.RelativePath
                : null;

        var prompt = ZCode.Domain.Preview.HtmlPreviewConsoleErrorBuffer.FormatForAgentPrompt(
            _previewConsoleErrors,
            targetLabel);
        if (string.IsNullOrWhiteSpace(prompt)) return;

        Composer.InsertPromptAndFocus(prompt);
        StatusText = ZCode.Domain.Localization.AppStrings.Pick(
            $"已将 {_previewConsoleErrors.Count} 条预览报错插入输入框",
            $"Inserted {_previewConsoleErrors.Count} preview error(s) into Composer");
    }

    [RelayCommand]
    public void ClearPreviewErrors()
    {
        UpdatePreviewConsoleErrors([]);
        PreviewErrorsClearRequested?.Invoke();
    }

    partial void OnIsTerminalPanelVisibleChanged(bool value)
    {
        if (Layout is not null && Layout.TerminalVisible != value) Layout.TerminalVisible = value;
    }

    /// <summary>Title-bar toggle: show the bottom terminal dock and cold-start the PTY once.</summary>
    [RelayCommand]
    private async Task ToggleTerminalDockAsync()
    {
        Layout.TerminalVisible = !Layout.TerminalVisible;
        if (Layout.TerminalVisible && !Terminal.IsOpen)
        {
            await Terminal.OpenAsync();
            StatusText = Terminal.StatusText;
        }
    }

    /// <summary>Show the workflows tab in the right drawer (the full editor stays a window).</summary>
    [RelayCommand]
    private async Task OpenWorkflowsDrawerAsync()
    {
        Layout.RightDrawerTab = "workflows";
        Layout.RightDrawerOpen = true;
        ApplyRightDrawerTab("workflows");
        await Workflows.LoadAsync();
        await Workflows.LoadSessionRunsAsync(Session.SessionId);
        StatusText = Workflows.StatusText;
    }
}
