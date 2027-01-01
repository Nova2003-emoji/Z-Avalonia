using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ZCode.Domain.Localization;
using ZCode.Domain.Models;
using ZCode.Domain.Preview;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.DeepLinks;
using ZCode.Services.WebRemote;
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

    private readonly LocalWebRemoteService? _localWebRemote;

    private readonly DesktopWebRemoteBridge? _webRemoteBridge;

    private readonly Action<string>? _onWebRemoteClipboardText;

    private readonly ClientPluginRegistry _clientPlugins;

    private readonly AutonomousPermissionGate _decisionGate;

    private readonly Dictionary<string, string> _latestUserPromptBySession = new(StringComparer.Ordinal);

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

    private readonly Action<string> _onRecoveryStatus;

    private readonly System.ComponentModel.PropertyChangedEventHandler _onSessionPropertyChanged;

    private readonly System.ComponentModel.PropertyChangedEventHandler _onComposerPropertyChanged;

    private readonly System.ComponentModel.PropertyChangedEventHandler _onContextPropertyChanged;

    private int _disposed;

    private readonly HashSet<string> _sendingSessions = new(StringComparer.Ordinal);

    private readonly HashSet<string> _dispatchingQueueSessions = new(StringComparer.Ordinal);

    private readonly HashSet<string> _pendingAutoDispatchSessions = new(StringComparer.Ordinal);

    private string? _lastSearch;

    private bool _agentLost;

    private int _sidebarRefreshPending;

    private int _sidebarDirty;

    private string _sidebarReason = "task.index";

    private bool _sidebarRefreshing;

    private long _openSessionSeq;

    /// <summary>
    /// Set while <see cref="SelectTaskAsync"/> drives the switch itself, so the
    /// <see cref="TaskListViewModel.SelectedTask"/> change notification does not open it a second time.
    /// </summary>
    private bool _suppressTaskSelectionOpen;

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
    public partial PendingApprovalViewModel? PendingApproval { get; set; }

    public bool HasPendingApproval => PendingApproval is not null;

    partial void OnPendingApprovalChanged(PendingApprovalViewModel? value) =>
        OnPropertyChanged(nameof(HasPendingApproval));

    /// <summary>
    /// v4 submission mode for new sessions (<c>build</c> by default). The E2E harness sets
    /// <c>guarded</c> so tool calls require the permission round-trip.
    /// </summary>
    public string? DefaultSessionMode { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial bool IsNarrowShell { get; set; }

    [ObservableProperty]
    public partial bool IsSessionMenuOpen { get; set; }

    [ObservableProperty]
    public partial bool IsGroupManagerOpen { get; set; }

    [ObservableProperty]
    public partial string ActiveWorkspacePage { get; set; } = "chat";

    public bool IsChatVisible => ActiveWorkspacePage == "chat";

    public bool IsSettingsOpen => ActiveWorkspacePage == "settings";

    public bool IsAutomationPageOpen => ActiveWorkspacePage == "automation";

    public bool IsPluginsPageOpen => ActiveWorkspacePage == "plugins";

    public bool IsInsightsPageOpen => ActiveWorkspacePage == "insights";

    public bool IsSidebarShown => Layout.SidebarVisible && ActiveWorkspacePage != "settings";

    public double EffectiveSidebarWidth => IsSidebarShown ? Layout.SidebarWidth : 0.0;

    public double EffectiveSidebarOpacity => IsSidebarShown ? 1.0 : 0.0;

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
    public partial string StatusText { get; set; } = "未连接";

    [ObservableProperty]
    public partial string AgentStatusText { get; set; } = "agent cold";

    [ObservableProperty]
    public partial string TransportLabel { get; set; } = "—";

    [ObservableProperty]
    public partial string HostVersion { get; set; } = "—";

    [ObservableProperty]
    public partial string CapabilitiesText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool IsMock { get; set; }

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    private bool _humanizingLastError;

    [ObservableProperty]
    public partial string? LastError { get; set; }

    public bool HasLastError => !string.IsNullOrWhiteSpace(LastError);

    partial void OnLastErrorChanged(string? value)
    {
        if (!_humanizingLastError && !string.IsNullOrWhiteSpace(value))
        {
            var humanized = HumanizeErrorText(value);
            if (!string.Equals(humanized, value, StringComparison.Ordinal))
            {
                _humanizingLastError = true;
                try
                {
                    LastError = humanized;
                }
                finally
                {
                    _humanizingLastError = false;
                }
                return;
            }
        }
        OnPropertyChanged(nameof(HasLastError));
    }

    private string HumanizeErrorText(string text)
    {
        Dictionary<string, string>? providerNames = null;
        if (Settings?.ManagedProviders is { Count: > 0 } managed)
        {
            providerNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in managed)
            {
                if (!string.IsNullOrWhiteSpace(p.ProviderId) && !string.IsNullOrWhiteSpace(p.ProviderName))
                {
                    providerNames[p.ProviderId] = p.ProviderName;
                }
            }
        }
        return ModelDisplayFormatter.HumanizeText(text, Composer?.Models, providerNames);
    }

    [RelayCommand]
    private void DismissError() => LastError = null;

    [ObservableProperty]
    public partial bool IsHomePanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsGitPanelVisible { get; set; }

    public ObservableCollection<RightDrawerTabItem> OpenRightDrawerTabs { get; } = [];

    [ObservableProperty]
    public partial bool IsTerminalPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsFilesPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsFileViewerPanelVisible { get; set; }

    [ObservableProperty]
    public partial OpenFileTabViewModel? ActiveFileTab { get; set; }

    [ObservableProperty]
    public partial bool IsPlansPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsBackgroundPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsWorkflowsPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsToolPanelVisible { get; set; }

    [ObservableProperty]
    public partial bool IsWebPreviewPanelVisible { get; set; }

    private IReadOnlyList<HtmlPreviewConsoleError> _previewConsoleErrors = [];

    [ObservableProperty]
    public partial int PreviewConsoleErrorCount { get; set; }

    public IReadOnlyList<HtmlPreviewConsoleError> PreviewConsoleErrors => _previewConsoleErrors;

    public bool HasPreviewConsoleErrors => PreviewConsoleErrorCount > 0;

    public bool ShowPreviewErrorBadge => IsWebPreviewStudioActive && PreviewConsoleErrorCount > 0;

    public string PreviewErrorBadgeLabel =>
        AppStrings.Pick($"{PreviewConsoleErrorCount} 报错", $"{PreviewConsoleErrorCount} err");

    /// <summary>Raised when the user clears captured preview console errors so the runtime manager clears its buffer.</summary>
    public event Action? PreviewErrorsClearRequested;

    /// <summary>Bottom terminal dock height / visibility are persisted by <see cref="Layout"/>.</summary>
    [ObservableProperty]
    public partial string HostMemoryLabel { get; set; } = "host —";

    [ObservableProperty]
    public partial string AppMemoryLabel { get; set; } = "app —";

    [ObservableProperty]
    public partial string TokenRateLabel { get; set; } = "— tok/s";

    [ObservableProperty]
    public partial string TtftLabel { get; set; } = "TTFT —";

    [ObservableProperty]
    public partial string EstimatedCostLabel { get; set; } = "≈ $—";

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
        IRpcLogger? logger = null,
        string? layoutPath = null)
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
        _clientPlugins = settings.ClientPlugins ?? new ClientPluginRegistry();
        _decisionGate = new AutonomousPermissionGate(
            _clientPlugins,
            BuildPermissionGateContext,
            settings.DecisionModelClient);
        _coordinator = new InteractionCoordinator(_interactions, _presenter, _dispatcher, _log, _decisionGate);

        Git = new GitPanelViewModel(workspace.Git, workspace.Worktrees, () => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        StatusBar = new StatusBarViewModel(workspace.Telemetry, () => Session.SessionId, _dispatcher,
            () => Projects.SelectedProject?.Id);
        SystemMonitor = new SystemMonitorViewModel(() => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        Terminal = new TerminalViewModel(workspace.Pty, () => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        Files = new FileTreeViewModel(workspace.Fs, () => Projects.SelectedProject?.PrimaryRoot, _dispatcher);
        Files.FileTabOpened += OnFileTabOpened;
        Files.FileTabDirtyChanged += OnFileTabDirtyChanged;
        Files.WorkspaceFileTabsCleared += OnWorkspaceFileTabsCleared;
        ProjectData = new ProjectDataViewModel(_projects, workspace.ProjectData);
        Automation = new AutomationOffPeakViewModel(workspace.AutomationOffPeak);
        Context = new ContextPanelViewModel(workspace.SessionContext, () => Session.SessionId, _dispatcher,
            () => Composer.Models);
        Plans = new PlansPanelViewModel(workspace.SessionContext, () => Session.SessionId);
        BackgroundTasks = new BackgroundTasksViewModel(workspace.SessionContext, () => Session.SessionId);
        Trust = new TrustViewModel(workspace.Trust, () => Session.SessionId,
            () => Projects.SelectedProject?.PrimaryRoot);
        Goal = new SessionGoalViewModel(workspace.Goals, () => Session.SessionId,
            () => Projects.SelectedProject?.PrimaryRoot);
        Workflows = new WorkflowsViewModel(workspace.Workflows,
            () => Projects.SelectedProject?.PrimaryRoot);
        Settings = new SettingsViewModel(_host, _authModels, () => Session.SessionId,
            settings with { ClientPlugins = _clientPlugins, AutomationOffPeak = workspace.AutomationOffPeak, Telemetry = workspace.Telemetry },
            _dispatcher, decisionGate: _decisionGate)
        {
            ActiveWorkspacePath = () => Projects.SelectedProject?.PrimaryRoot,
        };
        _localWebRemote = settings.LocalWebRemote;
        if (_localWebRemote is not null)
        {
            _webRemoteBridge = new DesktopWebRemoteBridge(
                this,
                _sessions,
                _projects,
                _tasks,
                _interactions,
                _coordinator,
                _dispatcher);
            _localWebRemote.AttachBridge(_webRemoteBridge);
        }
        _onWebRemoteClipboardText = text => ClipboardTextRequested?.Invoke(text);
        Settings.WebRemote.ClipboardTextRequested += _onWebRemoteClipboardText;
        Settings.SettingsModelCatalogChanged += models => Automation.SyncAvailableModels(models);
        _clientPlugins.PluginStateChanged += OnClientPluginStateChanged;
        ToolDetail = new ToolDetailViewModel();
        WebPreview = new WebPreviewDevServerViewModel(_clientPlugins.GetWebPreviewStudioConfig().DefaultDevServerUrl);
        // Callers that must not touch the user's real profile (GUI tests) pass their own layout
        // file; everything else keeps $ZCODE_HOME/avalonia-layout.json.
        Layout = new WorkbenchLayoutViewModel(layoutPath);
        Layout.PropertyChanged += OnLayoutPropertyChanged;
        Layout.PinnedTasksChanged += OnPinnedTasksChanged;
        Layout.UiLanguageChanged += OnUiLanguageChanged;
        Tasks.ApplyPinnedIds(Layout.PinnedTaskIds);
        Tasks.PropertyChanged += OnTasksPropertyChanged;
        Tasks.ItemsChanged += OnTasksItemsChanged;
        Tasks.PinToggleRequested += OnTaskPinToggleRequested;
        Settings.ModelsChanged += OnSettingsModelsChanged;
        Settings.PropertyChanged += OnSettingsPropertyChanged;
        ApplyRightDrawerTab(Layout.RightDrawerTab);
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
            // A background session's error must not land in the active session's error banner.
            if (string.Equals(row.Kind, "error", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(row.Text) &&
                string.Equals(row.SessionId, Session.SessionId, StringComparison.Ordinal))
            {
                LastError = row.Text;
                if (!Session.IsStreaming && Composer.GetQueuedCount(row.SessionId) > 0)
                {
                    Composer.PauseQueue(row.SessionId, "已暂停（发生错误）");
                }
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
            foreach (var removedId in change.Removed)
            {
                Composer.RemoveSessionQueue(removedId);
            }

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
            if (Session.SessionId is { Length: > 0 } closedSessionId &&
                Composer.GetQueuedCount(closedSessionId) > 0)
            {
                Composer.PauseQueue(closedSessionId, "已暂停（连接已断开）");
            }
            // The transport is gone: no turn can keep streaming and no prompt can be answered.
            Session.FinishStreaming(TurnEndReason.Error);
            PendingApproval = null;
            _coordinator.CancelAll("connection-closed");
            StatusText = "连接已断开：" + info.Reason;
        });
        _onPromptShown = request => _dispatcher.Post(() =>
        {
            // Only surface a prompt that belongs to the session on screen; another session's
            // prompt would otherwise answer the wrong card.
            if (!string.IsNullOrEmpty(request.SessionId) &&
                !string.Equals(request.SessionId, Session.SessionId, StringComparison.Ordinal))
            {
                return;
            }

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
        _onRecoveryStatus = message => _dispatcher.Post(() => StatusText = message);
        Session.RecoveryStatus += _onRecoveryStatus;
        Session.TurnEnded += OnSessionTurnEnded;
        Session.SessionCleared += OnSessionCleared;
        _tasks.IndexChanged += _onTaskIndex;
        _host.AgentStatusChanged += _onAgentStatus;
        _host.ConnectionClosed += _onConnectionClosed;

        Projects.ProjectSelected += OnProjectSelected;
        Composer.SendRequested += OnComposerSend;
        Composer.ModelSelected += OnComposerModelSelected;
        Composer.ReasoningLevelChanged += OnComposerReasoningLevelChanged;
        Composer.ModeChanged += OnComposerModeChanged;
        Composer.CompletionRequested += OnComposerCompletionRequested;
        _coordinator.PromptShown += _onPromptShown;
        _coordinator.PromptResolved += _onPromptResolved;
        _coordinator.PromptAutoResolved += OnPermissionAutoResolved;

        // M7.2: the transcript footer mirrors the same turn metrics the status bar folds.
        if (_telemetry is not null)
        {
            _onTurnMetrics = metrics => _dispatcher.Post(() =>
            {
                if (string.IsNullOrEmpty(metrics.SessionId) ||
                    string.Equals(metrics.SessionId, Session.SessionId, StringComparison.Ordinal))
                {
                    Session.Cards.ApplyTurnMetrics(metrics);
                    TurnEndReason? endReason = metrics.Status switch
                    {
                        "completed" => TurnEndReason.Completed,
                        "interrupted" or "cancelled" or "canceled" => TurnEndReason.Cancelled,
                        "error" or "failed" => TurnEndReason.Error,
                        _ => null,
                    };
                    if (endReason is { } reason)
                    {
                        var matchesActiveTurn =
                            string.IsNullOrEmpty(Session.ActiveTurnId) ||
                            string.IsNullOrEmpty(metrics.TurnId) ||
                            string.Equals(Session.ActiveTurnId, metrics.TurnId, StringComparison.Ordinal);
                        if (matchesActiveTurn)
                        {
                            Session.FinishStreaming(reason);
                        }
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

        _onSessionPropertyChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(SessionViewModel.SessionId))
            {
                Composer.SyncActiveSession(Session.SessionId);
                OnPropertyChanged(nameof(IsSending));
                OnPropertyChanged(nameof(CanQueueCurrentInput));
                OnPropertyChanged(nameof(CanResumeInputQueue));
                RecordSessionVisit(Session.SessionId);
                StatusBar.Reset();
                _ = StatusBar.LoadAsync();
                _ = LoadTranscriptRatesAsync();
                _ = ReportNotificationFocusAsync(IsSessionForeground);
                _ = RefreshContextPanelsAsync("session");
            }
            else if (args.PropertyName == nameof(SessionViewModel.HasSession))
            {
                OnPropertyChanged(nameof(CanQueueCurrentInput));
                OnPropertyChanged(nameof(CanResumeInputQueue));
            }
            else if (args.PropertyName == nameof(SessionViewModel.IsStreaming))
            {
                OnPropertyChanged(nameof(CanResumeInputQueue));
                OnPropertyChanged(nameof(ComposerPlaceholder));
                if (!Session.IsStreaming)
                {
                    // A turn ended: the agent may have written plan items, background works or a new
                    // context measurement. One coalesced re-read covers all three.
                    _ = RefreshContextPanelsAsync("turn");
                    _ = StatusBar.RefreshUsageAsync();
                }
            }
        };
        Session.PropertyChanged += _onSessionPropertyChanged;

        _onComposerPropertyChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(ComposerViewModel.CanSend))
            {
                OnPropertyChanged(nameof(CanQueueCurrentInput));
            }
            else if (args.PropertyName is nameof(ComposerViewModel.HasQueuedMessages)
                     or nameof(ComposerViewModel.IsQueuePaused))
            {
                OnPropertyChanged(nameof(CanResumeInputQueue));
            }
        };
        Composer.PropertyChanged += _onComposerPropertyChanged;

        _onContextPropertyChanged = (_, args) =>
        {
            if (args.PropertyName == nameof(ContextPanelViewModel.UsageLabel))
            {
                StatusBar.SetContext(Context.UsageLabel);
            }
        };
        Context.PropertyChanged += _onContextPropertyChanged;

        // M7.1: the settings window reuses the shell layout, project data and the three-group
        // navigation, while the Ctrl+K palette is built from the commands above.
        Settings.Layout = Layout;
        Settings.ProjectData = ProjectData;
        CommandPalette = new CommandPaletteViewModel(BuildStaticPaletteEntries())
        {
            DynamicEntries = BuildDynamicPaletteEntries,
        };
        Settings.Shortcuts.BindingsChanged += OnShortcutBindingsChanged;
        Session.PropertyChanged += OnHeaderSessionChanged;
        Projects.PropertyChanged += OnHeaderProjectsChanged;
    }

    private void OnShortcutBindingsChanged() =>
        CommandPalette.SetStaticEntries(BuildStaticPaletteEntries());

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

    // ── M6.3 context / plans / background panels ──────────────────────────────────────────

    private int _panelsRefreshRunning;

    /// <summary>Raised (on the UI thread) for every `evt.notification.task`.</summary>
    public event Action<TaskNotification>? NotificationReceived;

    /// <summary>Raised when the automation/off-peak window should be shown.</summary>

    /// <summary>Observable counters for the E2E harness (no OS popups in headless runs).</summary>
    public int NotificationCount { get; private set; }

    public string? LastNotificationKind { get; private set; }

    public string? LastNotificationSessionId { get; private set; }

    /// <summary>True while the main window is active; the App keeps it in sync on activation.</summary>
    public bool IsSessionForeground { get; private set; } = true;

    public ProjectTreeViewModel Projects { get; }

    public TaskListViewModel Tasks { get; }

    public SessionViewModel Session { get; }

    public ComposerViewModel Composer { get; }

    public GitPanelViewModel Git { get; }

    public TerminalViewModel Terminal { get; }

    public FileTreeViewModel Files { get; }

    public SettingsViewModel Settings { get; }

    public ToolDetailViewModel ToolDetail { get; }

    /// <summary>Local Dev Server live preview panel (active only when Web Preview Studio plugin is enabled).</summary>
    public WebPreviewDevServerViewModel WebPreview { get; }

    /// <summary>M7.0 workbench layout (theme/sidebar/drawer/terminal/status bar), persisted.</summary>
    public WorkbenchLayoutViewModel Layout { get; }

    /// <summary>M7.0b live status bar (tok/s, TTFT, tokens, cost, tools, context, git, memory).</summary>
    public StatusBarViewModel StatusBar { get; }

    public SystemMonitorViewModel SystemMonitor { get; }

    public ClientPluginRegistry ClientPlugins => _clientPlugins;

    public AutonomousPermissionGate DecisionGate => _decisionGate;

    /// <summary>True when the System Monitor client plugin is installed and enabled.</summary>
    public bool IsSystemMonitorActive => _clientPlugins.IsActive(ClientPluginIds.SystemMonitor);

    /// <summary>True when the Context Insights client plugin is installed and enabled.</summary>
    public bool IsContextInsightsActive => _clientPlugins.IsActive(ClientPluginIds.ContextInsights);

    /// <summary>True when the Autonomous Decision Gate client plugin is installed and enabled.</summary>
    public bool IsAutonomousDecisionActive => _clientPlugins.IsActive(ClientPluginIds.AutonomousDecision);

    /// <summary>True when the Web Preview Studio client plugin is installed and enabled.</summary>
    public bool IsWebPreviewStudioActive => _clientPlugins.IsActive(ClientPluginIds.WebPreviewStudio);

    /// <summary>M7.1 Ctrl+K command center (same-window overlay, never a Flyout).</summary>
    public CommandPaletteViewModel CommandPalette { get; }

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

    // ── M7.1 shell entry points ────────────────────────────────────────────────────────────

    /// <summary>Raised when the footer asks the app for a folder-picker open-workspace flow.</summary>
    public event Action? OpenWorkspaceRequested;

    /// <summary>Raised when the user requests exporting the current transcript to Markdown.</summary>
    public event Action? ExportMarkdownRequested;

    // ── M90 Sidebar: search toggle, session history, account label, project tree actions ────

    private readonly List<string> _sessionHistory = [];

    private int _sessionHistoryIndex = -1;

    private bool _navigatingHistory;

    [ObservableProperty]
    public partial bool IsSidebarSearchOpen { get; set; }

    public bool IsSidebarSearchVisible => IsSidebarSearchOpen || Tasks.HasSearchQuery;

    public double SidebarSearchAnimatedHeight => IsSidebarSearchVisible ? 34.0 : 0.0;

    public double SidebarSearchOpacity => IsSidebarSearchVisible ? 1.0 : 0.0;

    public string AccountDisplayName =>
        string.IsNullOrWhiteSpace(Settings.Account) || string.Equals(Settings.Account, "未登录", StringComparison.Ordinal)
            ? AppStrings.Pick("本地账户", "Local account")
            : Settings.Account;

    public string AccountMonogram =>
        string.IsNullOrWhiteSpace(Settings.Account)
        || string.Equals(Settings.Account, "未登录", StringComparison.Ordinal)
        || string.Equals(AccountDisplayName, "本地账户", StringComparison.Ordinal)
        || string.Equals(AccountDisplayName, "Local account", StringComparison.Ordinal)
            ? "Z"
            : AccountDisplayName.Trim()[..1].ToUpperInvariant();

    private void OnUiLanguageChanged(string _)
    {
        foreach (var tab in OpenRightDrawerTabs) tab.RefreshLocalizedTitle();
        Files.RefreshLocalizedLabels();
        Composer.RefreshLocalizedLabels();
        Context.RefreshLocalizedLabels();
        StatusBar.RefreshLocalizedLabels();
        Session.RefreshLocalizedLabels();
        Settings.RefreshLocalizedLabels();
        OnPropertyChanged(nameof(AccountDisplayName));
        OnPropertyChanged(nameof(ComposerPlaceholder));
        OnPropertyChanged(nameof(SessionHeaderTitle));
        OnPropertyChanged(nameof(PreviewErrorBadgeLabel));
    }

    private static readonly string?[] ProjectIconCycle =
        [null, "🚀", "🧩", "🎨", "💡", "🛠", "📦", "🧪"];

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
        StatusText = "正在连接宿主…";
        if (IsSystemMonitorActive) SystemMonitor.Start();

        try
        {
            await _host.ConnectAsync();

            IsConnected = _host.IsConnected;
            IsMock = _host.IsMock;
            TransportLabel = _host.TransportName;
            HostVersion = _host.Info.HostdVersion;
            CapabilitiesText = string.Join(" · ", _host.Info.Capabilities);
            ApplyAgentStatus(_host.Agent);
            StatusText = IsMock ? "Mock 模式：离线演示数据" : $"本地服务已就绪 {HostVersion}";

            await Projects.LoadAsync();
            Projects.SyncTasks(Tasks.Items, Tasks.SearchQuery);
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
                StatusText = "已就绪，尚未添加项目（点击左侧“添加项目”开始）";
            }

            await LoadComposerModelsAsync();

            if (_localWebRemote is not null)
            {
                await _localWebRemote.StartIfEnabledAsync();
            }

            if (HasGit)
            {
                if (!IsHomePanelVisible && !IsFilesPanelVisible && !IsFileViewerPanelVisible && !IsPlansPanelVisible &&
                    !IsBackgroundPanelVisible && !IsWorkflowsPanelVisible && !IsToolPanelVisible && !IsWebPreviewPanelVisible)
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

    /// <summary>Raised when the trust review window should be shown.</summary>
    public event Action? TrustRequested;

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

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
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
        Session.RecoveryStatus -= _onRecoveryStatus;
        Session.TurnEnded -= OnSessionTurnEnded;
        Session.SessionCleared -= OnSessionCleared;
        Session.PropertyChanged -= _onSessionPropertyChanged;
        Composer.PropertyChanged -= _onComposerPropertyChanged;
        Context.PropertyChanged -= _onContextPropertyChanged;
        Composer.SendRequested -= OnComposerSend;
        Composer.ModelSelected -= OnComposerModelSelected;
        Composer.ReasoningLevelChanged -= OnComposerReasoningLevelChanged;
        Composer.ModeChanged -= OnComposerModeChanged;
        Composer.CompletionRequested -= OnComposerCompletionRequested;
        _coordinator.PromptShown -= _onPromptShown;
        _coordinator.PromptResolved -= _onPromptResolved;
        _coordinator.PromptAutoResolved -= OnPermissionAutoResolved;
        _clientPlugins.PluginStateChanged -= OnClientPluginStateChanged;
        if (_telemetry is not null && _onTurnMetrics is not null)
        {
            _telemetry.TurnMetricsReceived -= _onTurnMetrics;
        }
        if (_notifications is not null) _notifications.Received -= OnTaskNotification;
        Layout.PropertyChanged -= OnLayoutPropertyChanged;
        Layout.SaveNow();
        Layout.PinnedTasksChanged -= OnPinnedTasksChanged;
        Layout.UiLanguageChanged -= OnUiLanguageChanged;
        Tasks.PropertyChanged -= OnTasksPropertyChanged;
        Tasks.ItemsChanged -= OnTasksItemsChanged;
        Tasks.PinToggleRequested -= OnTaskPinToggleRequested;
        Settings.ModelsChanged -= OnSettingsModelsChanged;
        Settings.PropertyChanged -= OnSettingsPropertyChanged;
        Settings.Shortcuts.BindingsChanged -= OnShortcutBindingsChanged;
        if (_onWebRemoteClipboardText is not null)
        {
            Settings.WebRemote.ClipboardTextRequested -= _onWebRemoteClipboardText;
        }
        if (_localWebRemote is not null)
        {
            _localWebRemote.AttachBridge(null);
        }
        _webRemoteBridge?.Dispose();
        _coordinator.Dispose();
        _decisionGate.Dispose();
        Settings.Dispose();
        SystemMonitor.Dispose();
        StatusBar.Dispose();
        Terminal.Dispose();
        Files.FileTabOpened -= OnFileTabOpened;
        Files.FileTabDirtyChanged -= OnFileTabDirtyChanged;
        Files.WorkspaceFileTabsCleared -= OnWorkspaceFileTabsCleared;
        Files.Dispose();
        Context.Dispose();
        Session.Dispose();
    }
}
