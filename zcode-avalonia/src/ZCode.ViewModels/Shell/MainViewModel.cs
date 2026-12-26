using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Models;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.DeepLinks;
using ZCode.ViewModels.Git;
using ZCode.ViewModels.Interaction;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using ZCode.ViewModels.Terminal;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Shell composition root: projects/tasks on the left, transcript + composer in the center,
/// Git/worktree and terminal panels on the right, agent/host status at the bottom.
/// <para>
/// The sidebar is event-driven: <c>evt.task.index</c>, <c>evt.session.index</c> and
/// <c>evt.session.title</c> schedule a coalesced refresh, so creating/archiving/deleting/renaming
/// sessions and task-group moves never need a manual reload.
/// </para>
/// <para>
/// Threading: commands are invoked on the UI thread and deliberately do NOT use
/// <c>ConfigureAwait(false)</c>, so observable-property notifications stay on the UI thread.
/// RPC-thread events are marshalled through <see cref="IUiDispatcher"/>.
/// </para>
/// </summary>
public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly IHostConnection _host;
    private readonly IProjectService _projects;
    private readonly ITaskService _tasks;
    private readonly ISessionService _sessions;
    private readonly IInteractionService _interactions;
    private readonly IAuthModelService _authModels;
    private readonly IAttachmentService? _attachments;
    private readonly ITaskNotificationFeed? _notifications;
    private readonly ICommandsMentionsService? _commandsMentions;
    private readonly ITelemetryService? _telemetry;
    private readonly IUiDispatcher _dispatcher;
    private readonly IInteractionPresenter _presenter;
    private readonly IRpcLogger _log;
    private readonly InteractionCoordinator _coordinator;
    private readonly Action<TranscriptDelta> _onDelta;
    private readonly Action<TranscriptRow> _onRow;
    private readonly Action<SessionSnapshot> _onSnapshot;
    private readonly Action<string> _onResync;
    private readonly Action<SessionFrameCursor> _onFrameCursor;
    private readonly Action<string, string> _onTitle;
    private readonly Action<SessionIndexChanged> _onSessionIndex;
    private readonly Action<TaskIndexChanged> _onTaskIndex;
    private readonly Action<AgentStatus> _onAgentStatus;
    private readonly Action<TransportClosedInfo> _onConnectionClosed;
    private readonly Action<PermissionRequest> _onPromptShown;
    private readonly Action<string, string?> _onPromptResolved;
    private readonly Action<TurnMetricsDto>? _onTurnMetrics;

    private string? _lastSearch;
    private bool _agentLost;
    private int _sidebarRefreshPending;
    private int _sidebarDirty;
    private string _sidebarReason = "task.index";
    private bool _sidebarRefreshing;
    private long _openSessionSeq;

    /// <summary>Prompts answered via <c>interaction.resolve</c>/<c>interaction.cancel</c>.</summary>
    public int PermissionPromptsResolved { get; private set; }

    /// <summary>Raised for card copy buttons; the window owns the clipboard.</summary>
    public event Action<string>? ClipboardTextRequested;

    /// <summary>Raised when a card or menu asks to rewind files; the view shows preview + confirmation first.</summary>
    public event Action<SessionCheckpointTarget?>? RewindRequested;

    /// <summary>Raised when a card requests a fork so the shell can confirm first.</summary>
    public event Action<SessionCheckpointTarget?>? ForkRequested;

    /// <summary>Raised when a sidebar task row requests deletion so the shell can confirm first.</summary>
    public event Action<TaskItemViewModel>? DeleteTaskRequested;

    /// <summary>Inline approval card state (null when no prompt is waiting).</summary>
    [ObservableProperty]
    private PendingApprovalViewModel? _pendingApproval;

    public bool HasPendingApproval => PendingApproval is not null;

    partial void OnPendingApprovalChanged(PendingApprovalViewModel? value) =>
        OnPropertyChanged(nameof(HasPendingApproval));

    /// <summary>
    /// v4 submission mode for new sessions (<c>build</c> by default). The E2E harness sets
    /// <c>guarded</c> so tool calls require the permission round-trip.
    /// </summary>
    public string? DefaultSessionMode { get; set; }

    [ObservableProperty]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isNarrowShell;

    [ObservableProperty]
    private bool _isSessionMenuOpen;

    [ObservableProperty]
    private bool _isGroupManagerOpen;

    private bool _syncingWorkspacePage;

    [ObservableProperty]
    private string _activeWorkspacePage = "chat";

    [ObservableProperty]
    private bool _isSettingsOpen;

    public bool IsChatVisible => ActiveWorkspacePage == "chat";

    public bool IsAutomationPageOpen => ActiveWorkspacePage == "automation";

    public bool IsPluginsPageOpen => ActiveWorkspacePage == "plugins";

    public bool IsInsightsPageOpen => ActiveWorkspacePage == "insights";

    public bool IsSidebarShown => Layout.SidebarVisible && ActiveWorkspacePage != "settings";

    public double EffectiveSidebarWidth => IsSidebarShown ? Layout.SidebarWidth : 0.0;

    public double EffectiveSidebarOpacity => IsSidebarShown ? 1.0 : 0.0;

    partial void OnActiveWorkspacePageChanged(string value)
    {
        var isSettings = value == "settings";
        if (!_syncingWorkspacePage && IsSettingsOpen != isSettings)
        {
            _syncingWorkspacePage = true;
            try { IsSettingsOpen = isSettings; }
            finally { _syncingWorkspacePage = false; }
        }
        OnPropertyChanged(nameof(IsChatVisible));
        OnPropertyChanged(nameof(IsAutomationPageOpen));
        OnPropertyChanged(nameof(IsPluginsPageOpen));
        OnPropertyChanged(nameof(IsInsightsPageOpen));
        OnPropertyChanged(nameof(IsSidebarShown));
        OnPropertyChanged(nameof(EffectiveSidebarWidth));
        OnPropertyChanged(nameof(EffectiveSidebarOpacity));
    }

    partial void OnIsSettingsOpenChanged(bool value)
    {
        if (!_syncingWorkspacePage)
        {
            _syncingWorkspacePage = true;
            try
            {
                if (value) ActiveWorkspacePage = "settings";
                else if (ActiveWorkspacePage == "settings") ActiveWorkspacePage = "chat";
            }
            finally { _syncingWorkspacePage = false; }
        }
        OnPropertyChanged(nameof(IsChatVisible));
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
        if (ActiveWorkspacePage == "chat" && !IsSettingsOpen) return;
        var wasSettings = ActiveWorkspacePage == "settings" || IsSettingsOpen;
        ActiveWorkspacePage = "chat";
        if (wasSettings) Settings.StopMetricsPolling();
    }

    [RelayCommand]
    public void CloseSettings() => CloseWorkspacePage();

    partial void OnIsGroupManagerOpenChanged(bool value) =>
        OnPropertyChanged(nameof(GroupManagerToggleLabel));

    /// <summary>Left title-bar cluster: current workspace identity.</summary>
    public string WorkspaceName => Projects.SelectedProject?.Name ?? "未选择工作区";

    public string WorkspaceIcon => Projects.SelectedProject?.IconLabel ?? "▣";

    public string WorkspaceRootLabel => Projects.SelectedProject?.PrimaryRoot ?? "打开工作区以开始";

    /// <summary>Left title-bar cluster: current session identity.</summary>
    public string SessionHeaderTitle => Session.DisplayTitle;

    public string SessionModelBadge =>
        string.IsNullOrWhiteSpace(Session.Model) ? "模型未选择" : Session.Model;

    public string GroupManagerToggleLabel => IsGroupManagerOpen ? "收起" : "管理";

    [ObservableProperty]
    private string _statusText = "未连接";

    [ObservableProperty]
    private string _agentStatusText = "agent cold";

    [ObservableProperty]
    private string _transportLabel = "—";

    [ObservableProperty]
    private string _hostVersion = "—";

    [ObservableProperty]
    private string _capabilitiesText = string.Empty;

    [ObservableProperty]
    private bool _isMock;

    [ObservableProperty]
    private bool _isConnected;

    [ObservableProperty]
    private string? _lastError;

    public bool HasLastError => !string.IsNullOrWhiteSpace(LastError);

    partial void OnLastErrorChanged(string? value) => OnPropertyChanged(nameof(HasLastError));

    [RelayCommand]
    private void DismissError() => LastError = null;

    [ObservableProperty]
    private bool _isGitPanelVisible;

    [ObservableProperty]
    private bool _isTerminalPanelVisible;

    [ObservableProperty]
    private bool _isFilesPanelVisible;

    [ObservableProperty]
    private bool _isRightPanelVisible = true;

    [ObservableProperty]
    private bool _isPlansPanelVisible;

    [ObservableProperty]
    private bool _isBackgroundPanelVisible;

    [ObservableProperty]
    private bool _isWorkflowsPanelVisible;

    [ObservableProperty]
    private bool _isToolPanelVisible;

    /// <summary>Bottom terminal dock height / visibility are persisted by <see cref="Layout"/>.</summary>
    [ObservableProperty]
    private string _hostMemoryLabel = "host —";

    [ObservableProperty]
    private string _appMemoryLabel = "app —";

    [ObservableProperty]
    private string _tokenRateLabel = "— tok/s";

    [ObservableProperty]
    private string _ttftLabel = "TTFT —";

    [ObservableProperty]
    private string _estimatedCostLabel = "≈ $—";

    /// <summary>True when hostd exposed the M6.3 context/plans/background surfaces.</summary>
    public bool HasSessionContext { get; }

    /// <summary>True when the hooks/MCP trust review is wired (window entry stays visible).</summary>
    public bool HasTrustReview { get; }

    public ContextPanelViewModel Context { get; }

    public PlansPanelViewModel Plans { get; }

    public BackgroundTasksViewModel BackgroundTasks { get; }

    public TrustViewModel Trust { get; }

    /// <summary>Session goal shown in the header and edited inline (M6.4).</summary>
    public SessionGoalViewModel Goal { get; }

    /// <summary>Dynamic workflow viewer (M6.4); the window entry binds to this state.</summary>
    public WorkflowsViewModel Workflows { get; }

    public bool HasWorkflows { get; }

    /// <summary>Raised when the workflow window should be shown.</summary>
    public event Action? WorkflowsRequested;

    public MainViewModel(
        CoreHostServices core,
        IInteractionPresenter presenter,
        WorkspaceFeatureServices? workspace = null,
        SettingsFeatureServices? settings = null,
        IUiDispatcher? dispatcher = null,
        IRpcLogger? logger = null)
    {
        ArgumentNullException.ThrowIfNull(core);
        workspace ??= WorkspaceFeatureServices.Empty;
        settings ??= SettingsFeatureServices.Empty;

        _host = core.Host ?? throw new ArgumentNullException(nameof(core), "CoreHostServices.Host is null.");
        _projects = core.Projects ?? throw new ArgumentNullException(nameof(core), "CoreHostServices.Projects is null.");
        _tasks = core.Tasks ?? throw new ArgumentNullException(nameof(core), "CoreHostServices.Tasks is null.");
        _sessions = core.Sessions ?? throw new ArgumentNullException(nameof(core), "CoreHostServices.Sessions is null.");
        _interactions = core.Interactions ?? throw new ArgumentNullException(nameof(core), "CoreHostServices.Interactions is null.");
        _authModels = core.AuthModels ?? throw new ArgumentNullException(nameof(core), "CoreHostServices.AuthModels is null.");
        _attachments = workspace.Attachments;
        _notifications = workspace.Notifications;
        _commandsMentions = workspace.CommandsMentions;
        _telemetry = workspace.Telemetry;
        _presenter = presenter ?? throw new ArgumentNullException(nameof(presenter));
        _dispatcher = dispatcher ?? InlineUiDispatcher.Instance;
        _log = logger ?? NullRpcLogger.Instance;

        Projects = new ProjectTreeViewModel(_projects, _log);
        Tasks = new TaskListViewModel(_tasks);
        Session = new SessionViewModel(_sessions, _dispatcher);
        Composer = new ComposerViewModel(() => Session.SessionId,
            () => Projects.SelectedProject?.PrimaryRoot, workspace.Goals);
        _coordinator = new InteractionCoordinator(_interactions, _presenter, _dispatcher, _log);

        Git = new GitPanelViewModel(workspace.Git, workspace.Worktrees, () => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        StatusBar = new StatusBarViewModel(workspace.Telemetry, () => Session.SessionId, _dispatcher,
            () => Projects.SelectedProject?.Id);
        Terminal = new TerminalViewModel(workspace.Pty, () => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        Files = new FileTreeViewModel(workspace.Fs, () => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        Groups = new TaskGroupViewModel(workspace.TaskGroups);
        ProjectData = new ProjectDataViewModel(_projects, workspace.ProjectData);
        Automation = new AutomationOffPeakViewModel(workspace.AutomationOffPeak);
        Context = new ContextPanelViewModel(workspace.SessionContext, () => Session.SessionId, _dispatcher);
        Plans = new PlansPanelViewModel(workspace.SessionContext, () => Session.SessionId);
        BackgroundTasks = new BackgroundTasksViewModel(workspace.SessionContext, () => Session.SessionId);
        Trust = new TrustViewModel(workspace.Trust, () => Session.SessionId,
            () => Projects.SelectedProject?.PrimaryRoot);
        Goal = new SessionGoalViewModel(workspace.Goals, () => Session.SessionId,
            () => Projects.SelectedProject?.PrimaryRoot);
        Workflows = new WorkflowsViewModel(workspace.Workflows,
            () => Projects.SelectedProject?.PrimaryRoot);
        Settings = new SettingsViewModel(_host, _authModels, () => Session.SessionId, settings, _dispatcher)
        {
            ActiveWorkspacePath = () => Projects.SelectedProject?.PrimaryRoot,
        };
        ToolDetail = new ToolDetailViewModel();
        Layout = new WorkbenchLayoutViewModel();
        Layout.PropertyChanged += OnLayoutPropertyChanged;
        Layout.PinnedTasksChanged += OnPinnedTasksChanged;
        Tasks.ApplyPinnedIds(Layout.PinnedTaskIds);
        Tasks.PropertyChanged += OnTasksPropertyChanged;
        Tasks.ItemsChanged += OnTasksItemsChanged;
        Tasks.PinToggleRequested += OnTaskPinToggleRequested;
        Settings.ModelsChanged += OnSettingsModelsChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        ApplyRightDrawerTab(Layout.RightDrawerTab);
        IsRightPanelVisible = Layout.RightDrawerOpen;
        RefreshMemoryLabels();
        StatusBar.SetContext(Context.UsageLabel);
        HasGit = workspace.Git is not null;
        HasTerminal = workspace.Pty is not null;
        HasFiles = workspace.Fs is not null;
        HasSessionContext = workspace.SessionContext is not null;
        HasTrustReview = workspace.Trust is not null;
        HasWorkflows = workspace.Workflows is not null;

        _onDelta = delta => _dispatcher.Post(() => Session.ApplyDelta(delta));
        _onRow = row => _dispatcher.Post(() =>
        {
            Session.ApplyRow(row);
            if (string.Equals(row.Kind, "error", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(row.Text))
            {
                LastError = row.Text;
            }
        });
        _onSnapshot = snapshot => _dispatcher.Post(() =>
        {
            // Snapshots belong to one conversation topic; ignore other sessions' frames.
            if (Session.HasSession &&
                !string.Equals(snapshot.SessionId, Session.SessionId, StringComparison.Ordinal))
            {
                return;
            }

            Session.ApplySnapshot(snapshot);
            if (!string.IsNullOrEmpty(Session.Mode)) Composer.SetMode(Session.Mode);
            if (Composer.Models.Count == 0) _ = LoadComposerModelsAsync();
            // The header already shows `Session.WindowLabel`; do not clobber a newer action status
            // (model/mode switch, trust grant, …) with a late snapshot's "synced" line.
            _ = RefreshContextPanelsAsync("snapshot");
        });
        _onResync = sessionId => _dispatcher.Post(() => _ = RecoverSessionAsync(sessionId));
        _onFrameCursor = cursor => _dispatcher.Post(() => Session.ApplyFrameCursor(cursor));
        _onTitle = (sessionId, title) => _dispatcher.Post(() =>
        {
            Tasks.ApplyTitle(sessionId, title);
            if (string.Equals(sessionId, Session.SessionId, StringComparison.Ordinal)) Session.Title = title;
        });
        _onSessionIndex = change => _dispatcher.Post(() =>
        {
            if (Session.SessionId is { Length: > 0 } active &&
                change.Removed.Any(id => string.Equals(id, active, StringComparison.Ordinal)))
            {
                StatusText = "当前会话已被删除（内容保留在窗口中）";
            }

            ScheduleSidebarRefresh("session.index");
        });
        _onTaskIndex = _ => _dispatcher.Post(() => ScheduleSidebarRefresh("task.index"));
        _onAgentStatus = status => _dispatcher.Post(() => ApplyAgentStatus(status));
        _onConnectionClosed = info => _dispatcher.Post(() =>
        {
            IsConnected = false;
            StatusText = "连接已断开：" + info.Reason;
        });
        _onPromptShown = request => _dispatcher.Post(() =>
        {
            PendingApproval = PendingApprovalViewModel.From(request);
            StatusText = $"等待确认：{request.ToolName ?? request.Kind.ToString()}（{request.RequestId}）";
        });
        _onPromptResolved = (requestId, decision) => _dispatcher.Post(() =>
        {
            PermissionPromptsResolved++;
            if (PendingApproval is { } pending &&
                string.Equals(pending.RequestId, requestId, StringComparison.Ordinal))
            {
                PendingApproval = null;
            }

            StatusText = $"交互已解决：{requestId} → {decision ?? "cancel"}";
        });

        _sessions.DeltaReceived += _onDelta;
        _sessions.RowReceived += _onRow;
        _sessions.SnapshotReceived += _onSnapshot;
        _sessions.ResyncRequired += _onResync;
        _sessions.FrameCursorReceived += _onFrameCursor;
        _sessions.TitleChanged += _onTitle;
        _sessions.IndexChanged += _onSessionIndex;
        Session.RecoveryStatus += message => _dispatcher.Post(() => StatusText = message);
        _tasks.IndexChanged += _onTaskIndex;
        _host.AgentStatusChanged += _onAgentStatus;
        _host.ConnectionClosed += _onConnectionClosed;

        Projects.ProjectSelected += OnProjectSelected;
        Composer.SendRequested += OnComposerSend;
        Composer.ModelSelected += OnComposerModelSelected;
        Composer.ModeChanged += OnComposerModeChanged;
        Composer.CompletionRequested += OnComposerCompletionRequested;
        _coordinator.PromptShown += _onPromptShown;
        _coordinator.PromptResolved += _onPromptResolved;

        // M7.2: the transcript footer mirrors the same turn metrics the status bar folds.
        if (_telemetry is not null)
        {
            _onTurnMetrics = metrics => _dispatcher.Post(() =>
            {
                if (string.IsNullOrEmpty(metrics.SessionId) ||
                    string.Equals(metrics.SessionId, Session.SessionId, StringComparison.Ordinal))
                {
                    Session.Cards.ApplyTurnMetrics(metrics);
                    if (metrics.Status is "completed" or "interrupted" or "error" or "failed" or "cancelled")
                    {
                        Session.FinishStreaming();
                    }
                }
            });
            _telemetry.TurnMetricsReceived += _onTurnMetrics;
        }

        // Desktop notifications: hostd decides (background session / idle window); the app layer
        // presents them. Session switches keep the focus report current.
        if (_notifications is not null)
        {
            _notifications.Received += OnTaskNotification;
        }

        Session.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.SessionId))
            {
                RecordSessionVisit(Session.SessionId);
                StatusBar.Reset();
                _ = StatusBar.LoadAsync();
                _ = LoadTranscriptRatesAsync();
                _ = ReportNotificationFocusAsync(IsSessionForeground);
                _ = RefreshContextPanelsAsync("session");
            }
            else if (args.PropertyName == nameof(SessionViewModel.IsStreaming) &&
                     !Session.IsStreaming)
            {
                // A turn ended: the agent may have written plan items, background works or a new
                // context measurement. One coalesced re-read covers all three.
                _ = RefreshContextPanelsAsync("turn");
                _ = StatusBar.RefreshUsageAsync();
            }
        };

        Context.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(ContextPanelViewModel.UsageLabel))
            {
                StatusBar.SetContext(Context.UsageLabel);
            }
        };

        // M7.1: the settings window reuses the shell layout, project data and the three-group
        // navigation, while the Ctrl+K palette is built from the commands above.
        Settings.Layout = Layout;
        Settings.ProjectData = ProjectData;
        CommandPalette = new CommandPaletteViewModel(BuildStaticPaletteEntries())
        {
            DynamicEntries = BuildDynamicPaletteEntries,
        };
        Session.PropertyChanged += OnHeaderSessionChanged;
        Projects.PropertyChanged += OnHeaderProjectsChanged;
    }

    private void OnHeaderSessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionViewModel.Title)
            or nameof(SessionViewModel.DisplayTitle)
            or nameof(SessionViewModel.Model))
        {
            OnPropertyChanged(nameof(SessionHeaderTitle));
            OnPropertyChanged(nameof(SessionModelBadge));
        }
    }

    private void OnHeaderProjectsChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ProjectTreeViewModel.SelectedProject)) return;
        OnPropertyChanged(nameof(WorkspaceName));
        OnPropertyChanged(nameof(WorkspaceIcon));
        OnPropertyChanged(nameof(WorkspaceRootLabel));
        OnPropertyChanged(nameof(SessionHeaderTitle));
        OnPropertyChanged(nameof(SessionModelBadge));
    }

    // ── M6.3 composer completion ───────────────────────────────────────────────────────────

    /// <summary>
    /// Resolve one `/` or `@` token. Slash commands come from the agent's catalog; mentions are
    /// aggregated by hostd (files + skills + plugins). Failures keep the composer usable: the
    /// list closes and the status bar explains what is missing.
    /// </summary>
    private async void OnComposerCompletionRequested(ComposerCompletionRequest request)
    {
        if (_commandsMentions is null)
        {
            Composer.DismissCandidates();
            return;
        }

        var query = request.Query;
        var sessionId = Session.SessionId;
        try
        {
            if (request.Kind == ComposerCompletionKind.Slash)
            {
                var result = await _commandsMentions.QueryCommandsAsync(sessionId, query,
                    limit: 12).ConfigureAwait(true);
                if (!IsCurrentCompletion(request, query)) return;
                Composer.SetCandidates(ComposerCompletionKind.Slash,
                    result.Commands.Select(command => new ComposerCandidateViewModel(
                        "command",
                        "/" + command.Name,
                        string.IsNullOrWhiteSpace(command.InputHint)
                            ? command.Description
                            : command.InputHint,
                        "/" + command.Name + " ")));
                if (result.Commands.Length == 0 && result.Cached == false)
                {
                    StatusText = "斜杠命令目录尚未就绪（会话快照到达后可用）";
                }
            }
            else
            {
                var result = await _commandsMentions.QueryMentionsAsync(sessionId, query,
                    limit: 20).ConfigureAwait(true);
                if (!IsCurrentCompletion(request, query)) return;
                Composer.SetCandidates(ComposerCompletionKind.Mention,
                    result.Items.Select(item => new ComposerCandidateViewModel(
                        item.Kind, item.Label, item.Description, item.InsertText)));
                if (result.Warnings.Length > 0 && result.Items.Length == 0)
                {
                    StatusText = "@ 候选不可用：" + result.Warnings[0];
                }
            }
        }
        catch (Exception ex)
        {
            Composer.DismissCandidates();
            StatusText = "补全失败：" + ex.Message;
        }
    }

    /// <summary>Drop a late answer whose token no longer matches what the composer shows.</summary>
    private bool IsCurrentCompletion(ComposerCompletionRequest request, string query) =>
        ComposerCompletion.TryParse(Composer.Text, out var current) &&
        current.Kind == request.Kind &&
        string.Equals(current.Query, query, StringComparison.Ordinal);

    // ── M6.3 context / plans / background panels ──────────────────────────────────────────

    private int _panelsRefreshRunning;

    /// <summary>Coalesced refresh of the context, plan and background panels.</summary>
    public async Task RefreshContextPanelsAsync(string reason)
    {
        if (Interlocked.Exchange(ref _panelsRefreshRunning, 1) != 0) return;
        try
        {
            if (!Session.HasSession)
            {
                return;
            }
            await Context.RefreshAsync().ConfigureAwait(true);
            await Plans.RefreshAsync().ConfigureAwait(true);
            await BackgroundTasks.RefreshAsync().ConfigureAwait(true);
            _log.Log(RpcLogLevel.Trace, $"context panels refreshed ({reason})");
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "context panel refresh failed: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _panelsRefreshRunning, 0);
        }
    }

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
                Session.FinishStreaming();
            }
            StatusText = $"通知：{notification.Title}";
            NotificationReceived?.Invoke(notification);
        });
    }

    /// <summary>Raised (on the UI thread) for every `evt.notification.task`.</summary>
    public event Action<TaskNotification>? NotificationReceived;

    /// <summary>Raised when the automation/off-peak window should be shown.</summary>

    /// <summary>Observable counters for the E2E harness (no OS popups in headless runs).</summary>
    public int NotificationCount { get; private set; }

    public string? LastNotificationKind { get; private set; }

    public string? LastNotificationSessionId { get; private set; }

    /// <summary>True while the main window is active; the App keeps it in sync on activation.</summary>
    public bool IsSessionForeground { get; private set; } = true;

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

    /// <summary>
    /// Activate the session a notification points at: resume it through `session.create`
    /// (draftSessionId), subscribe, and load its transcript. Returns false when it cannot open.
    /// </summary>
    public async Task<bool> ActivateSessionAsync(string? sessionId, string? workspacePath = null,
        CancellationToken ct = default)
    {
        if (!IsConnected || string.IsNullOrWhiteSpace(sessionId)) return false;
        if (string.Equals(Session.SessionId, sessionId, StringComparison.Ordinal))
        {
            await ReportNotificationFocusAsync(true, ct);
            StatusText = "已切换到通知会话";
            return true;
        }

        var prevId = Session.HasSession ? Session.SessionId : null;
        try
        {
            var info = await _sessions.CreateAsync(
                projectId: null,
                workspacePath: workspacePath,
                title: null,
                mode: null,
                draftSessionId: sessionId,
                ct: ct);
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, info.SessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId, ct); } catch { /* best effort */ }
            }
            await _sessions.SubscribeAsync(info.SessionId, ct);
            await Session.LoadAsync(info, ct);
            await ReportNotificationFocusAsync(true, ct);
            StatusText = $"已切换到通知会话 {info.SessionId}";
            ScheduleSidebarRefresh("notification");
            return true;
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Warning, "activate session failed: " + ex.Message);
            StatusText = "切换通知会话失败：" + ex.Message;
            return false;
        }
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

    public ProjectTreeViewModel Projects { get; }

    public TaskListViewModel Tasks { get; }

    public SessionViewModel Session { get; }

    public ComposerViewModel Composer { get; }

    public GitPanelViewModel Git { get; }

    public TerminalViewModel Terminal { get; }

    public FileTreeViewModel Files { get; }

    public SettingsViewModel Settings { get; }

    public ToolDetailViewModel ToolDetail { get; }

    /// <summary>M7.0 workbench layout (theme/sidebar/drawer/terminal/status bar), persisted.</summary>
    public WorkbenchLayoutViewModel Layout { get; }

    /// <summary>M7.0b live status bar (tok/s, TTFT, tokens, cost, tools, context, git, memory).</summary>
    public StatusBarViewModel StatusBar { get; }

    /// <summary>M7.1 Ctrl+K command center (same-window overlay, never a Flyout).</summary>
    public CommandPaletteViewModel CommandPalette { get; }

    public TaskGroupViewModel Groups { get; }

    public ProjectDataViewModel ProjectData { get; }

    public AutomationOffPeakViewModel Automation { get; }

    public bool HasGit { get; }

    public bool HasTerminal { get; }

    public bool HasFiles { get; }

    public IAuthModelService AuthModels => _authModels;

    /// <summary>Raised with the search query entered in the (IME-safe) search window.</summary>
    public event Action<string>? SearchRequested;

    /// <summary>Raised when the model picker window should be shown.</summary>
    public event Action? ModelPickerRequested;

    /// <summary>Raised after <c>host.shutdown</c> so the app can close windows.</summary>
    public event Action? CloseRequested;

    /// <summary>Open the workflow window: refresh saved workflows and this session's runs.</summary>
    [RelayCommand]
    private async Task OpenWorkflowsAsync()
    {
        await Workflows.LoadAsync();
        await Workflows.LoadSessionRunsAsync(Session.SessionId);
        WorkflowsRequested?.Invoke();
    }

    // ── M7.1 shell entry points ────────────────────────────────────────────────────────────

    /// <summary>Raised when the footer asks the app for a folder-picker open-workspace flow.</summary>
    public event Action? OpenWorkspaceRequested;

    [RelayCommand]
    private void RequestOpenWorkspace() => OpenWorkspaceRequested?.Invoke();

    [RelayCommand]
    private void ToggleSessionMenu() => IsSessionMenuOpen = !IsSessionMenuOpen;

    [RelayCommand]
    private void CloseSessionMenu() => IsSessionMenuOpen = false;

    [RelayCommand]
    private void ToggleGroupManager() => IsGroupManagerOpen = !IsGroupManagerOpen;

    // ── M90 Sidebar: search toggle, session history, account label, project tree actions ────

    private readonly List<string> _sessionHistory = [];
    private int _sessionHistoryIndex = -1;
    private bool _navigatingHistory;

    [ObservableProperty]
    private bool _isSidebarSearchOpen;

    public bool IsSidebarSearchVisible => IsSidebarSearchOpen || Tasks.HasSearchQuery;

    public double SidebarSearchAnimatedHeight => IsSidebarSearchVisible ? 34.0 : 0.0;

    public double SidebarSearchOpacity => IsSidebarSearchVisible ? 1.0 : 0.0;

    partial void OnIsSidebarSearchOpenChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSidebarSearchVisible));
        OnPropertyChanged(nameof(SidebarSearchAnimatedHeight));
        OnPropertyChanged(nameof(SidebarSearchOpacity));
    }

    [RelayCommand]
    private void ToggleSidebarSearch() => IsSidebarSearchOpen = !IsSidebarSearchOpen;

    public bool CanNavigateSessionBack => _sessionHistoryIndex > 0;

    public bool CanNavigateSessionForward =>
        _sessionHistoryIndex >= 0 && _sessionHistoryIndex < _sessionHistory.Count - 1;

    private void RecordSessionVisit(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId) || _navigatingHistory) return;
        if (_sessionHistoryIndex >= 0 &&
            _sessionHistoryIndex < _sessionHistory.Count &&
            string.Equals(_sessionHistory[_sessionHistoryIndex], sessionId, StringComparison.Ordinal))
        {
            return;
        }

        if (_sessionHistoryIndex < _sessionHistory.Count - 1)
        {
            _sessionHistory.RemoveRange(_sessionHistoryIndex + 1, _sessionHistory.Count - _sessionHistoryIndex - 1);
        }

        _sessionHistory.Add(sessionId);
        if (_sessionHistory.Count > 30)
        {
            _sessionHistory.RemoveAt(0);
        }

        _sessionHistoryIndex = _sessionHistory.Count - 1;
        NotifySessionHistoryChanged();
    }

    private void NotifySessionHistoryChanged()
    {
        OnPropertyChanged(nameof(CanNavigateSessionBack));
        OnPropertyChanged(nameof(CanNavigateSessionForward));
        NavigateSessionBackCommand.NotifyCanExecuteChanged();
        NavigateSessionForwardCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanNavigateSessionBack))]
    private async Task NavigateSessionBackAsync()
    {
        if (!CanNavigateSessionBack) return;
        await NavigateToHistoryIndexAsync(_sessionHistoryIndex - 1);
    }

    [RelayCommand(CanExecute = nameof(CanNavigateSessionForward))]
    private async Task NavigateSessionForwardAsync()
    {
        if (!CanNavigateSessionForward) return;
        await NavigateToHistoryIndexAsync(_sessionHistoryIndex + 1);
    }

    private async Task NavigateToHistoryIndexAsync(int index)
    {
        if (index < 0 || index >= _sessionHistory.Count) return;
        var sessionId = _sessionHistory[index];
        _sessionHistoryIndex = index;
        NotifySessionHistoryChanged();

        var existing = Tasks.Items.FirstOrDefault(t =>
            string.Equals(t.TaskId, sessionId, StringComparison.Ordinal));
        var target = existing ?? new TaskItemViewModel(new TaskItem(
            sessionId,
            Projects.SelectedProject?.Id ?? string.Empty,
            sessionId,
            "idle",
            null,
            DateTimeOffset.UtcNow,
            false,
            false));

        CloseSettings();
        _navigatingHistory = true;
        try
        {
            await OpenTaskAsync(target);
        }
        finally
        {
            _navigatingHistory = false;
        }
    }

    public string AccountDisplayName =>
        string.IsNullOrWhiteSpace(Settings.Account) || string.Equals(Settings.Account, "未登录", StringComparison.Ordinal)
            ? "本地账户"
            : Settings.Account;

    public string AccountMonogram =>
        string.IsNullOrWhiteSpace(Settings.Account)
        || string.Equals(Settings.Account, "未登录", StringComparison.Ordinal)
        || string.Equals(AccountDisplayName, "本地账户", StringComparison.Ordinal)
            ? "Z"
            : AccountDisplayName.Trim()[..1].ToUpperInvariant();

    private void OnSettingsPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.Account))
        {
            OnPropertyChanged(nameof(AccountDisplayName));
            OnPropertyChanged(nameof(AccountMonogram));
        }
    }

    private void OnTasksItemsChanged() => Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);

    [RelayCommand]
    private void ToggleAndSelectProject(ProjectViewModel? project)
    {
        if (project is null) return;
        project.IsExpanded = !project.IsExpanded;
        Projects.Select(project);
    }

    [RelayCommand]
    private async Task SelectTaskAsync(TaskItemViewModel? task)
    {
        if (task is null) return;
        Tasks.SelectedTask = task;
        await OpenTaskAsync(task);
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

    private static readonly string?[] ProjectIconCycle =
        [null, "🚀", "🧩", "🎨", "💡", "🛠", "📦", "🧪"];

    /// <summary>Sidebar "设图标": cycle a small emoji sidecar through <c>project.setIcon</c>.</summary>
    [RelayCommand]
    private async Task CycleProjectIconAsync(ProjectViewModel? project)
    {
        project ??= Projects.SelectedProject;
        if (project is null) return;
        try
        {
            var current = project.HasCustomIcon ? project.Model.Icon : null;
            var index = Array.IndexOf(ProjectIconCycle, current);
            var next = ProjectIconCycle[(index + 1) % ProjectIconCycle.Length];
            var result = await _projects.SetIconAsync(project.Id, next);
            project.ApplyIcon(result.Icon);
            OnPropertyChanged(nameof(WorkspaceIcon));
            StatusText = string.IsNullOrEmpty(result.Icon)
                ? $"已清除「{project.Name}」的项目图标"
                : $"「{project.Name}」项目图标：{result.Icon}";
        }
        catch (Exception ex)
        {
            StatusText = "设置项目图标失败：" + ex.Message;
        }
    }

    /// <summary>Sidebar "在资源管理器打开": uses the hostd system-editor service, never a shell call.</summary>
    [RelayCommand]
    private async Task OpenProjectFolderAsync(ProjectViewModel? project)
    {
        project ??= Projects.SelectedProject;
        if (project is null) return;
        Settings.SystemEditors.TargetPath = project.PrimaryRoot;
        await Settings.SystemEditors.OpenInFileManagerAsync();
        StatusText = Settings.SystemEditors.StatusText;
    }

    private IEnumerable<CommandPaletteEntryViewModel> BuildStaticPaletteEntries()
    {
        yield return Palette("新建会话", "创建一个新的工作会话", "会话", "Ctrl+N",
            "new session 新建 会话", async () => await NewSessionCommand.ExecuteAsync(null));
        yield return Palette("切换深/浅主题", "在深色与浅色之间切换", "外观", "Ctrl+Shift+L",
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
        yield return Palette("打开设置", "基础设置 / Agent 能力 / 数据与统计", "设置", "Ctrl+,",
            "settings 设置 preferences", async () => await OpenSettingsAtAsync("basics"));
        yield return Palette("打开统计中心", "用量、模型、会话、项目与成本明细", "设置", "",
            "stats usage 统计 用量 token 费用", async () => await OpenInsightsPageAsync());
        yield return Palette("开关左侧栏", "显示或隐藏项目与任务列表", "布局", "Ctrl+B",
            "sidebar 侧栏 项目 任务", () =>
        {
            Layout.ToggleSidebarCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("开关右侧抽屉", "显示或隐藏检查器抽屉", "布局", "Ctrl+Alt+B",
            "drawer inspector 右抽屉 检查器", () =>
        {
            Layout.ToggleRightDrawerCommand.Execute(null);
            return Task.CompletedTask;
        });
        yield return Palette("开关底部终端", "显示或隐藏 PTY 终端", "布局", "Ctrl+J",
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
        yield return Palette("压缩上下文", "执行 /compact 释放上下文窗口", "Agent", "",
            "compact context 压缩 上下文", async () => await CompactContextCommand.ExecuteAsync(null));
        yield return Palette("搜索会话内容", "在转录中查找文本", "会话", "",
            "search find 搜索 查找", async () => await SearchCommand.ExecuteAsync(null));
        yield return Palette("打开工作流窗口", "独立工作流编辑器", "窗口", "",
            "workflow window 工作流 窗口", async () => await OpenWorkflowsCommand.ExecuteAsync(null));
        yield return Palette("打开自动化", "定时任务与 Off-Peak", "窗口", "",
            "automation cron 自动化 定时", async () => await OpenAutomationCommand.ExecuteAsync(null));
        yield return Palette("信任与权限设置", "Hooks / MCP 信任审查", "窗口", "",
            "trust hooks mcp 信任 权限", async () => await OpenTrustReviewCommand.ExecuteAsync(null));
        yield return Palette("打开工作区", "选择一个本地文件夹作为工作区", "工作区", "Ctrl+O",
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

    private Task? _initTask;

    /// <summary>
    /// Idempotent initialization gate: concurrent callers (e.g. <c>MainWindow.OnOpened</c> and
    /// <c>GuiTestHarness.CreateAsync</c>) await the exact same in-flight task rather than returning
    /// early while <see cref="IsBusy"/> is true.
    /// </summary>
    public Task EnsureInitializedAsync()
    {
        if (_initTask is { IsCompleted: false } inFlight)
            return inFlight;

        if (_initTask is { IsCompletedSuccessfully: true } done && IsConnected)
            return done;

        _initTask = InitializeCoreAsync();
        return _initTask;
    }

    [RelayCommand]
    private Task InitializeAsync() => EnsureInitializedAsync();

    private async Task InitializeCoreAsync()
    {
        if (IsBusy) return;

        IsBusy = true;
        LastError = null;
        StatusText = "正在连接 zcode-hostd…";

        try
        {
            await _host.ConnectAsync();

            IsConnected = _host.IsConnected;
            IsMock = _host.IsMock;
            TransportLabel = _host.TransportName;
            HostVersion = _host.Info.HostdVersion;
            CapabilitiesText = string.Join(" · ", _host.Info.Capabilities);
            ApplyAgentStatus(_host.Agent);
            StatusText = IsMock ? "Mock 模式：离线演示数据" : $"已连接 hostd {HostVersion}";

            await Projects.LoadAsync();
            Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);
            await Groups.LoadAsync();
            await ProjectData.LoadRemovedAsync();
            if (!string.IsNullOrEmpty(Projects.Error))
            {
                LastError = Projects.Error;
                StatusText = "项目列表加载失败：" + Projects.Error;
            }

            if (Projects.Projects.Count > 0)
            {
                Projects.Select(Projects.Projects[0]);
                await NewSessionAsync();
            }
            else if (string.IsNullOrEmpty(Projects.Error))
            {
                // Real hostd may start with no configured projects (and therefore no workspace).
                // Do not fire session.create blindly: surface the state instead of an error dialog.
                StatusText = "已连接 hostd；未发现项目（可重试或先在 hostd 侧配置 workspace）";
            }

            await LoadComposerModelsAsync();

            if (HasGit)
            {
                if (!IsFilesPanelVisible && !IsPlansPanelVisible && !IsBackgroundPanelVisible &&
                    !IsWorkflowsPanelVisible)
                {
                    IsGitPanelVisible = true;
                }

                await Git.RefreshAsync();
                StatusBar.SetGit(Git.BranchLabel, Git.CountLabel);
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "启动失败：" + ex.Message;
            _log.Log(RpcLogLevel.Error, "initialize failed", ex);
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task NewSessionAsync() => await NewSessionInProjectAsync(Projects.SelectedProject);

    [RelayCommand]
    public async Task NewSessionInProjectAsync(ProjectViewModel? project)
    {
        CloseSettings();
        if (!IsConnected) return;

        var prevId = Session.HasSession ? Session.SessionId : null;
        IsBusy = true;
        try
        {
            if (project is not null) Projects.SelectedProject = project;
            // Send both projectId and workspacePath: hostd resolves either form (§4.4).
            var info = await _sessions.CreateAsync(project?.Id, project?.PrimaryRoot, mode: DefaultSessionMode);
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, info.SessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId); } catch { /* best effort */ }
            }
            await _sessions.SubscribeAsync(info.SessionId);
            await Session.LoadAsync(info);
            Tasks.SetActiveTask(info.SessionId);

            Composer.Clear();
            Composer.IsEnabled = true;
            await LoadComposerModelsAsync();
            ScheduleSidebarRefresh("session.create");
            StatusText = $"新会话 {info.SessionId} · {Session.WindowLabel}";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "创建会话失败：" + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private async Task LoadOlderAsync()
    {
        IsSessionMenuOpen = false;
        if (!Session.HasMoreBefore || Session.IsLoadingOlder) return;

        try
        {
            bool loaded = await Session.LoadOlderAsync();
            StatusText = loaded ? $"向上翻页：{Session.WindowLabel}" : "已经到最早的一行";
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "翻页失败：" + ex.Message;
        }
    }

    /// <summary>Bound to the send button / Enter: takes text from the composer, then sends.</summary>
    [RelayCommand]
    private void Send() => Composer.SendCommand.Execute(null);

    [RelayCommand]
    private async Task StopAsync()
    {
        IsSessionMenuOpen = false;
        try
        {
            await Session.StopAsync();
            StatusText = "已请求停止当前回合";
        }
        catch (Exception ex)
        {
            StatusText = "停止失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task RenameAsync()
    {
        IsSessionMenuOpen = false;
        if (!Session.HasSession) return;

        string? title;
        try
        {
            title = await _presenter.ShowRenameAsync(Session.Title);
        }
        catch (Exception ex)
        {
            StatusText = "重命名窗口失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(title) || string.Equals(title, Session.Title, StringComparison.Ordinal)) return;

        try
        {
            await Session.RenameAsync(title.Trim());
            StatusText = "已重命名会话";
        }
        catch (Exception ex)
        {
            StatusText = "重命名失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private async Task SearchAsync()
    {
        IsSessionMenuOpen = false;
        string? query;
        try
        {
            query = await _presenter.ShowSearchAsync(_lastSearch ?? string.Empty);
        }
        catch (Exception ex)
        {
            StatusText = "搜索窗口失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(query)) return;

        _lastSearch = query.Trim();
        SearchRequested?.Invoke(_lastSearch);
        StatusText = $"搜索：{_lastSearch}";
    }

    /// <summary>
    /// Manual IME/UI check for the permission window without needing the Rust host.
    /// Shows the real window and reports the chosen option; no RPC round-trip.
    /// </summary>
    [RelayCommand]
    private async Task ShowPermissionDemoAsync()
    {
        var demoId = "demo-" + Guid.NewGuid().ToString("N")[..6];
        var request = new PermissionRequest(
            demoId,
            demoId,
            PermissionKind.Permission,
            Session.SessionId ?? "sess_demo",
            "shell",
            "medium",
            "演示：允许在 Mock 工作区执行 `git status` 吗？（可试中文输入）",
            [
                new PermissionOption("allow_once", "允许一次", "allow_once"),
                new PermissionOption("allow_session", "本会话允许", "allow_session"),
                new PermissionOption("deny", "拒绝", "deny"),
            ],
            DateTimeOffset.UtcNow.AddMinutes(5));

        var decision = await _presenter.ShowPermissionAsync(new PermissionDialogViewModel(request));
        StatusText = decision is null ? "权限弹窗已取消" : $"权限弹窗选择：{decision.OptionId}";
    }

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

    /// <summary>Raised when the trust review window should be shown.</summary>
    public event Action? TrustRequested;

    [RelayCommand]
    private async Task CloseTerminalAsync()
    {
        await Terminal.CloseAsync();
        Layout.TerminalVisible = false;
        StatusText = Terminal.StatusText;
    }

    [RelayCommand]
    private async Task ShutdownAsync()
    {
        try
        {
            await _host.ShutdownAsync();
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Warning, "shutdown failed: " + ex.Message);
        }

        CloseRequested?.Invoke();
    }

    /// <summary>Load the model catalog for the composer (session-scoped selection).</summary>
    public async Task LoadComposerModelsAsync(CancellationToken ct = default)
    {
        try
        {
            var models = await _authModels.ListModelsAsync(Session.SessionId, ct);
            Session.Cards.SetModelCatalog(models);
            Composer.SetModels(models, Session.Model);
            if (!string.IsNullOrEmpty(Session.Mode)) Composer.SetMode(Session.Mode);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "model.list failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Deep-link entry point: <c>workspace/open</c> confirms in an independent window and opens a
    /// session there; <c>oauth/callback</c> is attributed by hostd.
    /// </summary>
    public async Task HandleDeepLinkAsync(DeepLink link, CancellationToken ct = default)
    {
        switch (link.Kind)
        {
            case DeepLinkKind.WorkspaceOpen:
                if (link.Path is not { Length: > 0 } path) return;
                bool confirmed;
                try
                {
                    confirmed = await _presenter.ConfirmOpenWorkspaceAsync(path, ct);
                }
                catch (Exception ex)
                {
                    StatusText = "打开工作区窗口失败：" + ex.Message;
                    return;
                }

                if (!confirmed)
                {
                    StatusText = "已取消打开工作区：" + path;
                    return;
                }

                await OpenWorkspaceAsync(path, ct);
                break;

            case DeepLinkKind.OAuthCallback:
                var state = link.Parameters.TryGetValue("state", out var value) ? value : string.Empty;
                var code = link.Parameters.TryGetValue("code", out var forwarded) ? forwarded : null;
                await ForwardOAuthCallbackAsync(state, code, ct);
                break;
        }
    }

    /// <summary>Create + subscribe a session on an explicit workspace path (deep link).</summary>
    public async Task<bool> OpenWorkspaceAsync(string path, CancellationToken ct = default)
    {
        if (!IsConnected)
        {
            StatusText = "未连接 hostd，无法打开工作区";
            return false;
        }

        var prevId = Session.HasSession ? Session.SessionId : null;
        IsBusy = true;
        try
        {
            var info = await _sessions.CreateAsync(null, path, ct: ct);
            if (!string.IsNullOrEmpty(prevId) && !string.Equals(prevId, info.SessionId, StringComparison.Ordinal))
            {
                try { await _sessions.UnsubscribeAsync(prevId, ct); } catch { /* best effort */ }
            }
            await _sessions.SubscribeAsync(info.SessionId, ct);
            await Session.LoadAsync(info, ct);
            Composer.Clear();
            Composer.IsEnabled = true;
            await LoadComposerModelsAsync(ct);
            StatusText = $"已打开工作区 {path} · 会话 {info.SessionId}";
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "打开工作区失败：" + ex.Message;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ForwardOAuthCallbackAsync(string state, string? code = null, CancellationToken ct = default)
    {
        try
        {
            var poll = await _authModels.NotifyCallbackAsync(state, code, ct: ct);
            StatusText = string.Equals(poll.State, "done", StringComparison.Ordinal)
                ? $"OAuth 回调已归因：{poll.Account ?? "已登录"}"
                : "OAuth 回调已转发给 hostd，等待授权完成";
        }
        catch (Exception ex)
        {
            StatusText = "OAuth 回调转发失败：" + ex.Message;
        }
    }

    private void OnProjectSelected(ProjectViewModel project)
    {
        _ = LoadProjectAsync(project);
    }

    private async Task LoadProjectAsync(ProjectViewModel project)
    {
        try
        {
            await Tasks.LoadAsync(project.Id);
            Tasks.ApplyPinnedIds(Layout.PinnedTaskIds);
            Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);
            StatusText = $"项目：{project.Name} · {Tasks.CountLabel}";
            if (IsFilesPanelVisible && HasFiles) await Files.LoadAsync();
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    /// <summary>Coalesced sidebar reload: one refresh per burst of index events.</summary>
    private async void ScheduleSidebarRefresh(string reason)
    {
        _sidebarReason = reason;
        Interlocked.Exchange(ref _sidebarDirty, 1);
        if (Interlocked.Exchange(ref _sidebarRefreshPending, 1) != 0) return;
        try
        {
            await Task.Delay(150);
            _dispatcher.Post(() => _ = RefreshSidebarAsync());
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "sidebar refresh scheduling failed: " + ex.Message);
        }
        finally
        {
            Interlocked.Exchange(ref _sidebarRefreshPending, 0);
        }
    }

    private async Task RefreshSidebarAsync()
    {
        while (true)
        {
            if (_sidebarRefreshing) return;
            if (Interlocked.Exchange(ref _sidebarDirty, 0) == 0) return;

            _sidebarRefreshing = true;
            var reason = _sidebarReason;
            try
            {
                await Projects.RefreshAsync();
                await Tasks.RefreshAsync();
                Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);
                await Groups.LoadAsync();
                await ProjectData.LoadRemovedAsync();
                StatusText = $"侧栏已更新（{reason}）· {Tasks.CountLabel}";
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
            }
            finally
            {
                _sidebarRefreshing = false;
            }
        }
    }

    private void OnComposerSend(string text) => _ = SendTextAsync(text);

    /// <summary>Remove the selected project (soft delete; the folder on disk stays).</summary>
    [RelayCommand]
    private async Task RemoveSelectedProjectAsync()
    {
        var project = Projects.SelectedProject;
        if (project is null) return;
        await RemoveProjectAsync(project.Id);
    }

    /// <summary>
    /// Soft-remove one project by id. Callers that already hold the id do not depend on the
    /// mutable sidebar selection, which makes the operation deterministic while index events are
    /// still refreshing the tree (the Windows E2E flake).
    /// </summary>
    /// <summary>Create a project (used by the E2E ordering fix and workspace pickers).</summary>
    public async Task<Project?> CreateProjectAsync(string name, IReadOnlyList<string> roots)
    {
        try
        {
            var project = await _projects.CreateAsync(name, roots);
            await Projects.LoadAsync();
            StatusText = "已创建项目 " + project.Name;
            return project;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "创建项目失败：" + ex.Message;
            return null;
        }
    }

    public async Task<bool> RemoveProjectAsync(string projectId)
    {
        var removed = await ProjectData.RemoveProjectAsync(projectId);
        await Projects.LoadAsync();
        if (Projects.Projects.Count > 0) Projects.Select(Projects.Projects[0]);
        StatusText = ProjectData.StatusText;
        return removed;
    }

    /// <summary>Admit the current task list to task groups (system tasks use hostd defaults).</summary>
    [RelayCommand]
    private async Task SyncTaskGroupsAsync()
    {
        var workspace = Projects.SelectedProject?.PrimaryRoot;
        if (string.IsNullOrEmpty(workspace)) return;
        var refs = Tasks.Items
            .Select(task => new TaskGroupTaskRefDto
            {
                HostId = "local",
                WorkspacePath = workspace,
                TaskId = task.TaskId,
            })
            .ToArray();
        await Groups.AdmitAsync(refs);
        StatusText = Groups.StatusText;
    }

    [RelayCommand]
    private async Task RestoreProjectAsync(RemovedProjectViewModel? project)
    {
        await ProjectData.RestoreAsync(project);
        await Projects.LoadAsync();
        StatusText = ProjectData.StatusText;
    }

    [RelayCommand]
    private async Task PurgeProjectDataAsync(RemovedProjectViewModel? project)
    {
        await ProjectData.PurgeAsync(project);
        StatusText = ProjectData.StatusText;
    }

    private async Task SendTextAsync(string text)
    {
        if (!Session.HasSession)
        {
            StatusText = "没有活动会话";
            return;
        }

        var attachments = Composer.PendingAttachments.ToArray();
        try
        {
            var receipt = await Session.SendAsync(text, attachments);
            if (receipt.Accepted)
            {
                Composer.ClearAttachments();
                ScheduleSidebarRefresh("session.send");
            }
            StatusText = receipt.Accepted
                ? $"已发送 {receipt.TurnId}{(attachments.Length > 0 ? $" · {attachments.Length} 个附件" : string.Empty)}"
                : "hostd 拒绝了这次发送";
        }
        catch (RpcException ex)
        {
            LastError = ex.Message;
            StatusText = ex.DomainCode switch
            {
                DomainErrorCodes.AgentStarting => "agent 正在启动，请稍后重试",
                DomainErrorCodes.AgentNotReady => "agent 尚未就绪",
                DomainErrorCodes.AgentExited => "agent 已退出",
                _ => "发送失败：" + ex.Message,
            };
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            StatusText = "发送失败：" + ex.Message;
        }
    }

    /// <summary>Upload a local file and add its committed ref to the composer.</summary>
    public async Task<bool> AddAttachmentAsync(string filePath)
    {
        if (Session.SessionId is not { Length: > 0 } sessionId)
        {
            StatusText = "没有活动会话，无法添加附件";
            return false;
        }
        if (_attachments is null)
        {
            StatusText = "附件服务不可用";
            return false;
        }

        try
        {
            StatusText = "正在上传附件…";
            var uploaded = await _attachments.UploadFileAsync(sessionId, filePath);
            Composer.AddAttachment(uploaded.ToRef());
            StatusText = $"已添加附件：{uploaded.FileName}（{uploaded.TotalBytes / 1024.0:0.#} KiB，{uploaded.Chunks} 分块）";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = "附件上传失败：" + ex.Message;
            return false;
        }
    }

    public void RemoveAttachment(AttachmentRefDto? attachment) => Composer.RemoveAttachment(attachment);

    /// <summary>Files changed by the newest turn (or the supplied checkpoint).</summary>
    public async Task<SessionFileChangesResult?> LoadFileChangesAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.GetFileChangesAsync(target);
            StatusText = result.Files == 0
                ? "当前 checkpoint 没有文件改动"
                : $"文件改动：{result.Files} 个文件 +{result.Additions} -{result.Deletions}";
            return result;
        }
        catch (Exception ex)
        {
            StatusText = "读取文件改动失败：" + ex.Message;
            return null;
        }
    }

    public async Task<SessionRewindPreviewResult?> PreviewRewindAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.PreviewRewindAsync(target);
            StatusText = result.CanApply
                ? $"可回退：恢复 {result.SafeFiles.Length} 个文件"
                : $"无法回退：{result.UnsafeFiles.Length} 个冲突文件";
            return result;
        }
        catch (Exception ex)
        {
            StatusText = ex.Message.Contains("guard.actionUnavailable", StringComparison.OrdinalIgnoreCase)
                ? "当前轮次没有可回退的文件变更"
                : "读取回退预览失败：" + ex.Message;
            return null;
        }
    }

    public async Task<bool> RewindAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.RewindAsync(target);
            StatusText = result.Applied
                ? "文件已恢复到选定 checkpoint"
                : result.Preview is { CanApply: false }
                    ? "回退被拒绝：存在冲突或缺失 checkpoint"
                    : "回退未应用";
            return result.Applied;
        }
        catch (Exception ex)
        {
            StatusText = "回退失败：" + ex.Message;
            return false;
        }
    }

    /// <summary>Seed every assistant card with its turn rate line (history + latest).</summary>
    private async Task LoadTranscriptRatesAsync()
    {
        if (_telemetry is null || Session.SessionId is not { Length: > 0 } sessionId) return;
        try
        {
            var result = await _telemetry.GetTurnMetricsAsync(sessionId).ConfigureAwait(true);
            if (!string.Equals(sessionId, Session.SessionId, StringComparison.Ordinal)) return;
            if (result.Turns.Length > 0) Session.Cards.ApplyTurnMetrics(result.Turns);
            else if (result.Latest is { } latest) Session.Cards.ApplyTurnMetrics(latest);
            if (result.Active is { } active) Session.Cards.ApplyTurnMetrics(active);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Debug, "turn rate history unavailable: " + ex.Message);
        }
    }

    /// <summary>Copy one transcript card (window owns the clipboard).</summary>
    [RelayCommand]
    private void CopyCard(TranscriptCardViewModel? card)
    {
        if (card is null) return;
        var text = card.CopyText;
        if (string.IsNullOrEmpty(text)) return;
        ClipboardTextRequested?.Invoke(text);
        StatusText = card.IsThinking
            ? "已复制思考过程"
            : card.IsAssistant ? "已复制回答" : "已复制消息";
    }

    /// <summary>Fork from a specific card (row id + entity id) instead of the newest turn.</summary>
    [RelayCommand]
    private void ForkCard(TranscriptCardViewModel? card)
    {
        if (card is null) return;
        ForkRequested?.Invoke(CheckpointFor(card));
    }

    /// <summary>Rewind files to a specific card's checkpoint via preview + confirmation (P0-4).</summary>
    [RelayCommand]
    private void RewindCard(TranscriptCardViewModel? card)
    {
        if (card is null) return;
        RewindRequested?.Invoke(CheckpointFor(card));
    }

    /// <summary>Open the right drawer on the real tool detail surface (P0-5).</summary>
    [RelayCommand]
    private void OpenCardDetail(TranscriptCardViewModel? card)
    {
        if (card is not null)
        {
            ToolDetail.LoadFrom(card);
        }
        Layout.RightDrawerOpen = true;
        Layout.RightDrawerTab = "tool";
        ApplyRightDrawerTab("tool");
        StatusText = card is null
            ? "已打开工具详情"
            : $"已在右侧抽屉打开 {ToolDetail.ToolName} 详情";
    }

    [RelayCommand]
    private void CopyToolDetail()
    {
        var text = ToolDetail.CopyText;
        if (string.IsNullOrEmpty(text)) return;
        ClipboardTextRequested?.Invoke(text);
        StatusText = $"已复制 {ToolDetail.ToolName} 详情";
    }

    private static SessionCheckpointTarget? CheckpointFor(TranscriptCardViewModel? card) =>
        card is { RowId: > 0 }
            ? new SessionCheckpointTarget { RowId = card.RowId, EntityId = card.PartId }
            : null;

    /// <summary>Answer the inline approval card without leaving the timeline.</summary>
    [RelayCommand]
    private void ResolvePendingApproval(PendingApprovalOption? option)
    {
        if (option is null || PendingApproval is not { } pending) return;
        if (_coordinator.ResolveInline(pending.RequestId, option.OptionId))
        {
            StatusText = $"已选择：{option.Label}";
        }
    }

    /// <summary>Fork a new session from the newest assistant reply (hostd picks the row).</summary>
    public async Task<SessionForkResult?> ForkAsync(SessionCheckpointTarget? target = null)
    {
        try
        {
            var result = await Session.ForkAsync(target);
            StatusText = $"已分叉新会话：{result.SessionId}";
            return result;
        }
        catch (Exception ex)
        {
            StatusText = "分叉失败：" + ex.Message;
            return null;
        }
    }

    private void OnComposerModelSelected(ModelDescriptor model) => _ = SwitchModelAsync(model);

    private async Task SwitchModelAsync(ModelDescriptor model)
    {
        if (!Session.HasSession || Session.SessionId is not { Length: > 0 } sessionId)
        {
            StatusText = "请先创建会话再切换模型（model.select 需要 sessionId）";
            return;
        }

        Composer.IsModelSwitching = true;
        try
        {
            var selection = await _authModels.SelectAsync(model.ProviderId, model.ModelId, "session", sessionId);
            Composer.ConfirmModelSelection();
            StatusText = $"模型已切换：{model.DisplayName}";
            Session.Model = string.IsNullOrEmpty(selection.ProviderId)
                ? $"{model.ProviderId}/{model.ModelId}"
                : $"{selection.ProviderId}/{selection.ModelId}";
        }
        catch (Exception ex)
        {
            Composer.RevertModelSelection();
            LastError = "切换模型失败：" + ex.Message;
            StatusText = "切换模型失败：" + ex.Message;
        }
        finally
        {
            Composer.IsModelSwitching = false;
        }
    }

    private void OnComposerModeChanged(string mode) => _ = SwitchModeAsync(mode);

    private async Task SwitchModeAsync(string mode)
    {
        if (!Session.HasSession || Session.SessionId is not { Length: > 0 } sessionId)
        {
            StatusText = "请先创建会话再切换模式";
            return;
        }

        try
        {
            await _sessions.SetModeAsync(sessionId, mode);
            Composer.ConfirmMode();
            StatusText = $"模式：{mode}";
            Session.Mode = mode;
        }
        catch (Exception ex)
        {
            Composer.RevertMode();
            LastError = "切换模式失败：" + ex.Message;
            StatusText = "切换模式失败：" + ex.Message;
        }
    }

    private void ApplyAgentStatus(AgentStatus status)
    {
        HostMemoryLabel = status.RssMb > 0 ? $"host {status.RssMb:0} MB" : "host —";
        StatusBar.SetMemory(HostMemoryLabel, AppMemoryLabel);
        RefreshMemoryLabels();
        AgentStatusText = status.State switch
        {
            AgentState.Ready =>
                $"agent ready · pid {status.Pid?.ToString() ?? "—"} · {status.RssMb:0} MB · {status.Workspaces} workspace",
            AgentState.Starting => "agent starting…",
            AgentState.Degraded => "agent degraded" + (status.LastError is null ? "" : " · " + status.LastError),
            AgentState.Exited => "agent exited" + (status.LastError is null ? "" : " · " + status.LastError),
            _ => "agent cold",
        };

        switch (status.State)
        {
            case AgentState.Exited:
            case AgentState.Cold:
                // Idle reaping or a crash: resident deltas are dead, but the transcript window is
                // still valid. The next send cold-starts the agent; the re-subscribe then replays a
                // snapshot so the session never goes blank.
                if (!_agentLost && IsConnected)
                {
                    StatusText = status.State == AgentState.Exited
                        ? "agent 已退出（空闲回收或异常），会话内容保留；发送消息会自动冷启动"
                        : "agent 已回收空闲进程，发送消息会自动冷启动";
                }

                _agentLost = status.State == AgentState.Exited || _agentLost;
                break;

            case AgentState.Ready:
                if (_agentLost)
                {
                    _agentLost = false;
                    StatusText = "agent 已就绪，正在恢复会话…";
                    if (Session.SessionId is { Length: > 0 } sessionId) _ = RecoverSessionAsync(sessionId);
                }

                break;
        }
    }

    /// <summary>
    /// Re-subscribe + reload after the agent restarted (idle reap, crash, logEpoch change). The
    /// subscription returns a fresh snapshot, which <see cref="SessionViewModel.ApplySnapshot"/>
    /// renders, so an idle-recycled session is never left blank.
    /// </summary>
    private async Task RecoverSessionAsync(string sessionId)
    {
        if (!IsConnected) return;
        if (Session.SessionId is { Length: > 0 } active &&
            !string.Equals(active, sessionId, StringComparison.Ordinal))
        {
            return;
        }

        try
        {
            await _sessions.SubscribeAsync(sessionId);
            await Session.LoadInitialAsync();
            StatusText = $"会话已恢复 · {Session.WindowLabel}";
        }
        catch (RpcException ex)
        {
            StatusText = ex.DomainCode switch
            {
                DomainErrorCodes.AgentStarting => "agent 正在启动，稍后重试",
                DomainErrorCodes.AgentNotReady => "agent 尚未就绪",
                _ => "会话恢复失败：" + ex.Message,
            };
        }
        catch (Exception ex)
        {
            StatusText = "会话恢复失败：" + ex.Message;
        }
    }

    private void OnLayoutPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(WorkbenchLayoutViewModel.RightDrawerOpen):
                IsRightPanelVisible = Layout.RightDrawerOpen;
                break;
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

    /// <summary>Point every right-column panel at one persisted drawer tab.</summary>
    private void ApplyRightDrawerTab(string tab)
    {
        IsGitPanelVisible = tab == "git";
        IsFilesPanelVisible = tab == "files";
        IsPlansPanelVisible = tab == "plans";
        IsBackgroundPanelVisible = tab == "background";
        IsWorkflowsPanelVisible = tab == "workflows";
        IsToolPanelVisible = tab == "tool";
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

    partial void OnIsRightPanelVisibleChanged(bool value)
    {
        if (Layout is not null && Layout.RightDrawerOpen != value) Layout.RightDrawerOpen = value;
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

    private void OnSettingsModelsChanged() =>
        _dispatcher.Post(() => _ = LoadComposerModelsAsync());

    private void OnPinnedTasksChanged() =>
        Tasks.ApplyPinnedIds(Layout.PinnedTaskIds);

    private void OnTaskPinToggleRequested(TaskItemViewModel task) =>
        Layout.SetTaskPinned(task.TaskId, task.IsPinned);

    private void OnTasksPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TaskListViewModel.HasSearchQuery))
        {
            OnPropertyChanged(nameof(IsSidebarSearchVisible));
            OnPropertyChanged(nameof(SidebarSearchAnimatedHeight));
            OnPropertyChanged(nameof(SidebarSearchOpacity));
            return;
        }
        if (e.PropertyName != nameof(TaskListViewModel.SelectedTask)) return;
        if (Tasks.SelectedTask is { } task) _ = OpenTaskAsync(task);
    }

    /// <summary>Switch the active transcript to the selected task's session (P0-2/P0-3).</summary>
    public async Task OpenTaskAsync(TaskItemViewModel? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId)) return;
        CloseSettings();
        if (string.Equals(Session.SessionId, task.TaskId, StringComparison.Ordinal)) return;
        var seq = Interlocked.Increment(ref _openSessionSeq);
        var workspace = Projects.SelectedProject?.PrimaryRoot ?? string.Empty;
        var info = new SessionInfo(
            task.TaskId,
            task.ProjectId,
            workspace,
            task.Title,
            Session.Model ?? string.Empty,
            Session.Mode ?? DefaultSessionMode ?? string.Empty);
        var prevId = Session.HasSession ? Session.SessionId : null;
        try
        {
            if (!string.IsNullOrEmpty(prevId))
            {
                try { await _sessions.UnsubscribeAsync(prevId); } catch { /* best effort */ }
                if (Volatile.Read(ref _openSessionSeq) != seq) return;
            }
            await _sessions.SubscribeAsync(info.SessionId);
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await Session.LoadAsync(info);
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await LoadTranscriptRatesAsync();
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            Tasks.SetActiveTask(info.SessionId);
            Tasks.SetUnread(task.TaskId, false);
            if (!string.IsNullOrEmpty(Session.Mode)) Composer.SetMode(Session.Mode);
            await LoadComposerModelsAsync();
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            await RefreshContextPanelsAsync("task");
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            StatusText = $"已切换会话：{task.DisplayTitle}";
        }
        catch (Exception ex)
        {
            if (Volatile.Read(ref _openSessionSeq) != seq) return;
            StatusText = "切换会话失败：" + ex.Message;
        }
    }

    /// <summary>Rename a specific sidebar task (even if it is not the active session).</summary>
    [RelayCommand]
    private async Task RenameTaskAsync(TaskItemViewModel? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId)) return;
        string? title;
        try
        {
            title = await _presenter.ShowRenameAsync(task.Title);
        }
        catch (Exception ex)
        {
            StatusText = "重命名窗口失败：" + ex.Message;
            return;
        }

        if (string.IsNullOrWhiteSpace(title) || string.Equals(title.Trim(), task.Title, StringComparison.Ordinal))
        {
            return;
        }

        var trimmed = title.Trim();
        try
        {
            await _sessions.SetTitleAsync(task.TaskId, trimmed);
            Tasks.ApplyTitle(task.TaskId, trimmed);
            if (string.Equals(Session.SessionId, task.TaskId, StringComparison.Ordinal))
            {
                Session.Title = trimmed;
            }
            StatusText = $"已重命名会话：{trimmed}";
        }
        catch (Exception ex)
        {
            StatusText = "重命名失败：" + ex.Message;
        }
    }

    [RelayCommand]
    private void RequestDeleteTask(TaskItemViewModel? task)
    {
        if (task is null) return;
        DeleteTaskRequested?.Invoke(task);
    }

    /// <summary>Delete a confirmed session/task and cleanly switch or reset if it was active.</summary>
    public async Task DeleteTaskAsync(TaskItemViewModel? task)
    {
        if (task is null || string.IsNullOrWhiteSpace(task.TaskId)) return;
        var deletedId = task.TaskId;
        var wasActive = string.Equals(Session.SessionId, deletedId, StringComparison.Ordinal);
        var workspace = Projects.Projects
            .FirstOrDefault(proj => string.Equals(proj.Id, task.ProjectId, StringComparison.Ordinal))
            ?.PrimaryRoot ?? Projects.SelectedProject?.PrimaryRoot;
        try
        {
            await _tasks.DeleteAsync(deletedId, workspace);
            Tasks.RemoveLocal(deletedId);
            if (wasActive)
            {
                var next = Tasks.Items.FirstOrDefault();
                if (next is not null)
                {
                    await OpenTaskAsync(next);
                }
                else
                {
                    Session.Clear();
                    Tasks.SetActiveTask(null);
                }
            }
            ScheduleSidebarRefresh("task.delete");
            StatusText = $"已删除会话：{task.Title}";
        }
        catch (Exception ex)
        {
            StatusText = "删除会话失败：" + ex.Message;
        }
    }

    partial void OnIsTerminalPanelVisibleChanged(bool value)
    {
        if (Layout is not null && Layout.TerminalVisible != value) Layout.TerminalVisible = value;
    }

    /// <summary>Status-bar memory readouts: host RSS (agent status) and the app working set.</summary>
    private void RefreshMemoryLabels()
    {
        try
        {
            var rss = System.Diagnostics.Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);
            AppMemoryLabel = $"app {rss:0} MB";
        }
        catch (Exception)
        {
            AppMemoryLabel = "app —";
        }

        StatusBar.SetMemory(HostMemoryLabel, AppMemoryLabel);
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

    public void Dispose()
    {
        _sessions.DeltaReceived -= _onDelta;
        _sessions.RowReceived -= _onRow;
        _sessions.SnapshotReceived -= _onSnapshot;
        _sessions.ResyncRequired -= _onResync;
        _sessions.FrameCursorReceived -= _onFrameCursor;
        _sessions.TitleChanged -= _onTitle;
        _sessions.IndexChanged -= _onSessionIndex;
        _tasks.IndexChanged -= _onTaskIndex;
        _host.AgentStatusChanged -= _onAgentStatus;
        _host.ConnectionClosed -= _onConnectionClosed;
        Projects.ProjectSelected -= OnProjectSelected;
        Projects.PropertyChanged -= OnHeaderProjectsChanged;
        Session.PropertyChanged -= OnHeaderSessionChanged;
        Composer.SendRequested -= OnComposerSend;
        Composer.ModelSelected -= OnComposerModelSelected;
        Composer.ModeChanged -= OnComposerModeChanged;
        Composer.CompletionRequested -= OnComposerCompletionRequested;
        _coordinator.PromptShown -= _onPromptShown;
        _coordinator.PromptResolved -= _onPromptResolved;
        if (_telemetry is not null && _onTurnMetrics is not null)
        {
            _telemetry.TurnMetricsReceived -= _onTurnMetrics;
        }
        if (_notifications is not null) _notifications.Received -= OnTaskNotification;
        Layout.PropertyChanged -= OnLayoutPropertyChanged;
        Layout.SaveNow();
        Layout.PinnedTasksChanged -= OnPinnedTasksChanged;
        Tasks.PropertyChanged -= OnTasksPropertyChanged;
        Tasks.ItemsChanged -= OnTasksItemsChanged;
        Tasks.PinToggleRequested -= OnTaskPinToggleRequested;
        Settings.ModelsChanged -= OnSettingsModelsChanged;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        _coordinator.Dispose();
        Settings.Dispose();
        StatusBar.Dispose();
        Terminal.Dispose();
        Files.Dispose();
        Context.Dispose();
        Session.Dispose();
    }
}
