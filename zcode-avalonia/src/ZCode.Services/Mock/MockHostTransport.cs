using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services.Mock;

/// <summary>
/// In-process stand-in for <c>ZCode.Host</c>: answers Domain RPC v1 requests over NDJSON and
/// emits scripted events (agent status, streamed frames, a permission prompt).
/// <para>
/// This is the "UI without Rust" path: <c>ZCODE_MOCK=1</c> launches the real Avalonia shell with
/// no hostd binary present, and the same transport drives the transport-level tests.
/// </para>
/// </summary>

public sealed partial class MockHostTransport : IHostTransport
{
    private sealed record MockSession(string SessionId, string ProjectId, string WorkspacePath, string Model, string Mode, string Title);

    private readonly MockHostOptions _options;

    private readonly IRpcLogger _log;

    private readonly Channel<byte[]> _frames = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = false,
    });

    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly Lock _stateGate = new();

    private readonly Dictionary<string, List<TranscriptPartDto>> _transcripts = new(StringComparer.Ordinal);

    private readonly List<ProjectDto> _projects;

    private readonly List<TaskItemDto> _tasks;

    private readonly Dictionary<string, MockSession> _sessions = new(StringComparer.Ordinal);

    private readonly HashSet<string> _pendingInteractions = new(StringComparer.Ordinal);

    private readonly Dictionary<string, List<TurnMetricsDto>> _turnHistory = new(StringComparer.Ordinal);

    private readonly Dictionary<string, string> _projectIcons = new(StringComparer.Ordinal);

    private int _sessionCounter;

    private int _interactionCounter;

    private int _prompted;

    private int _closed;

    private int _disposed;

    // Git / worktree / PTY mock state (mirrors what hostd would report without a real repo).
    private readonly List<GitChangeDto> _gitChanges =
    [
        new GitChangeDto
        {
            Path = "/mock/workspace/src/App.cs",
            RepoRelativePath = "src/App.cs",
            Section = "unstaged",
            Kind = "modified",
            X = " ",
            Y = "M",
            Added = 4,
            Removed = 1,
        },
        new GitChangeDto
        {
            Path = "/mock/workspace/docs/notes.md",
            RepoRelativePath = "docs/notes.md",
            Section = "untracked",
            Kind = "added",
            X = "?",
            Y = "?",
            Added = 12,
            IsUntracked = true,
        },
    ];

    private readonly List<WorktreeEntryDto> _worktrees = [];

    private readonly List<AutomationDto> _automations = [];

    private readonly List<OffPeakTaskDto> _offPeakTasks = [
        new OffPeakTaskDto
        {
            OffPeakTaskId = "offpeak-mock-1",
            Title = "夜间整理文档",
            Prompt = "Summarize the docs.",
            PermissionMode = "default",
            WorkspaceKey = "/mock/workspace",
            WorkspacePath = "/mock/workspace",
            Status = "queued",
            QueuedAt = 1,
            CreatedAt = 1,
            UpdatedAt = 1,
            ModelSelection = new ModelSelectionDto { ProviderId = "mock", ModelId = "mock-model" },
        },
    ];

    private int _automationCounter;

    private readonly HashSet<string> _ptySessions = new(StringComparer.Ordinal);

    private int _ptyCounter;

    private long _ptyChunkSeq;

    private long _gitRevision = 1;

    public MockHostTransport(MockHostOptions? options = null, IRpcLogger? logger = null)
    {
        _options = options ?? new MockHostOptions();
        _log = logger ?? NullRpcLogger.Instance;

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(home)) home = ".";

        var zcode = Path.Combine(home, "zcode-demo");
        _projects =
        [
            new ProjectDto
            {
                Id = "proj-zcode",
                Name = "zcode (mock)",
                Roots = [new ProjectRootDto { RootPath = zcode, Position = 0, IsPrimary = true }],
                PrimaryRoot = zcode,
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-12),
            },
            new ProjectDto
            {
                Id = "proj-notes",
                Name = "notes (mock)",
                Roots = [new ProjectRootDto { RootPath = Path.Combine(home, "notes-demo"), Position = 0, IsPrimary = true }],
                PrimaryRoot = Path.Combine(home, "notes-demo"),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-3),
            },
        ];

        _tasks = [];
        for (int i = 1; i <= 123; i++)
        {
            _tasks.Add(new TaskItemDto
            {
                TaskId = $"task-{i:D3}",
                ProjectId = i % 4 == 0 ? "proj-notes" : "proj-zcode",
                Title = i % 5 == 0 ? $"Track B · RPC 图层收尾 {i}" : $"任务 {i}：会话窗口分页与流式渲染",
                Phase = (i % 3) switch { 0 => "running", 1 => "done", _ => "todo" },
                LastOutcome = i % 3 == 0 ? null : "ok",
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-i * 7),
                Pinned = i <= 3,
                Archived = i > 115,
            });
        }

        if (_options.Rich)
        {
            _projects.Insert(0, new ProjectDto
            {
                Id = "proj-ui",
                Name = "zcode-ui (rich mock)",
                Roots = [new ProjectRootDto { RootPath = Path.Combine(home, "zcode-ui-demo"), Position = 0, IsPrimary = true }],
                PrimaryRoot = Path.Combine(home, "zcode-ui-demo"),
                UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-2),
            });

            _projects[1] = _projects[1] with { Name = "zcode-avalonia" };
            _projects[2] = _projects[2] with { Name = "notes / RFC" };

            // A small, believable project board: three running sessions, pinned items and a
            // handful of recently completed tasks.
            string[] richTitles =
            [
                "重塑标题栏与主题切换",
                "侧栏：项目 / 固定 / 时间线 / 未读",
                "Transcript 虚拟化回归",
                "右抽屉：Git 与文件树",
                "状态栏 tok/s · TTFT 插槽",
                "Rich Mock 演示数据",
                "Diff 摘要与代码块渲染",
            ];
            for (int i = 0; i < richTitles.Length && i < _tasks.Count; i++)
            {
                var task = _tasks[i];
                _tasks[i] = task with
                {
                    ProjectId = i < 5 ? "proj-ui" : "proj-zcode",
                    Title = richTitles[i],
                    Phase = i switch { 0 => "running", 1 => "running", 2 => "done", 3 => "running", _ => "todo" },
                    Pinned = i < 3,
                    UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-(i + 1) * 11),
                };
            }

            _gitChanges.AddRange(
            [
                new GitChangeDto
                {
                    Path = "/mock/workspace/src/ZCode.App/Views/MainWindow.axaml",
                    RepoRelativePath = "src/ZCode.App/Views/MainWindow.axaml",
                    Section = "staged",
                    Kind = "modified",
                    X = "M",
                    Y = " ",
                    Added = 18,
                    Removed = 260,
                    IsStaged = true,
                },
                new GitChangeDto
                {
                    Path = "/mock/workspace/src/ZCode.Controls/Themes/ThemeTokens.axaml",
                    RepoRelativePath = "src/ZCode.Controls/Themes/ThemeTokens.axaml",
                    Section = "unstaged",
                    Kind = "modified",
                    X = " ",
                    Y = "M",
                    Added = 64,
                    Removed = 0,
                },
                new GitChangeDto
                {
                    Path = "/mock/workspace/src/ZCode.ViewModels/Shell/WorkbenchLayoutViewModel.cs",
                    RepoRelativePath = "src/ZCode.ViewModels/Shell/WorkbenchLayoutViewModel.cs",
                    Section = "staged",
                    Kind = "added",
                    X = "A",
                    Y = " ",
                    Added = 312,
                    Removed = 0,
                    IsStaged = true,
                },
                new GitChangeDto
                {
                    Path = "/mock/workspace/docs/m7-ui-notes.md",
                    RepoRelativePath = "docs/m7-ui-notes.md",
                    Section = "untracked",
                    Kind = "added",
                    X = "?",
                    Y = "?",
                    Added = 42,
                    IsUntracked = true,
                },
            ]);

            // M7.0b rich telemetry: project icons and a multi-model rate history with tool errors.
            _projectIcons["proj-zcode"] = "🚀";
            _projectIcons["proj-ui"] = "💻";
            _projectIcons["proj-notes"] = "📝";
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _turnHistory["sess_mock_rich_1"] =
            [
                BuildMockMetrics("sess_mock_rich_1", "turn_mock_rich_3",
                    "deepseek-v4.1-flash", "completed",
                    "状态栏已接入实时 tok/s、TTFT 与预估费用。", now - 18_200, 18_200,
                    outputTokens: 1_240, tokPerSecOverride: 68.4, ttftOverride: 800, costOverride: 0.0037),
                BuildMockMetrics("sess_mock_rich_1", "turn_mock_rich_2",
                    "glm-5", "completed",
                    "统计中心按模型、会话、项目与每日趋势汇总。", now - 48_000, 15_400,
                    outputTokens: 860, tokPerSecOverride: 54.2, ttftOverride: 700, costOverride: 0.0026),
                BuildMockMetrics("sess_mock_rich_1", "turn_mock_rich_1",
                    "claude-sonnet-4", "completed",
                    "CSV 与 JSON 导出不含任何对话正文或凭据。", now - 92_000, 38_900,
                    outputTokens: 2_150, tokPerSecOverride: 73.9, ttftOverride: 1_200, costOverride: 0.0064),
            ];
        }

        EmitLog(TransportLogLevel.Info, $"mock host ready: {_projects.Count} projects, {_tasks.Count} tasks");
    }

    public string Name => "mock:offline";

    public bool IsClosed => Volatile.Read(ref _closed) != 0;

    public event Action<TransportLogEntry>? Log;

    public event Action<TransportClosedInfo>? Closed;

    public async ValueTask SendAsync(ReadOnlyMemory<byte> frame, CancellationToken ct)
    {
        if (IsClosed) throw new RpcException(RpcErrorCodes.InternalError, DomainErrorCodes.TransportClosed, "mock host is closed");

        RpcRequestEnvelope? request;
        try
        {
            request = ZCodeJson.Deserialize<RpcRequestEnvelope>(frame.Span);
        }
        catch (JsonException ex)
        {
            EnqueueError("-1", RpcErrorCodes.ParseError, "parse error: " + ex.Message, null);
            return;
        }

        if (request is null || string.IsNullOrEmpty(request.Method))
        {
            EnqueueError("-1", RpcErrorCodes.InvalidRequest, "invalid request", null);
            return;
        }

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            Handle(request);
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, "mock handler failed for " + request.Method, ex);
            EnqueueError(request.Id, RpcErrorCodes.InternalError, "mock handler failed: " + ex.Message, "mock.internal");
        }
        finally
        {
            _gate.Release();
        }
    }

    private void Handle(RpcRequestEnvelope request)
    {
        EmitLog(TransportLogLevel.Trace, $"mock <- {request.Method} id={request.Id}");

        switch (request.Method)
        {
            case DomainProtocol.Methods.Hello:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new HelloResult
                {
                    Protocol = DomainProtocol.Name,
                    Hostd = _options.HostdVersion,
                    Pid = Environment.ProcessId,
                    Agent = new AgentStateDto { State = "cold", Pid = null, Workspaces = 0 },
                    Limits = new HostLimits(),
                    Capabilities =
                    [
                        DomainProtocol.Capabilities.SessionFrames,
                        DomainProtocol.Capabilities.InteractionResolve,
                        DomainProtocol.Capabilities.MemoryMetrics,
                    ],
                }));
                EnqueueEvent(DomainProtocol.Events.AgentStatus, new AgentStatusParams
                {
                    State = "ready",
                    Pid = Environment.ProcessId,
                    RssMb = 148.0,
                    Workspaces = 1,
                });
                break;

            case DomainProtocol.Methods.Ping:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PingResult
                {
                    ServerTimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }));
                break;

            case DomainProtocol.Methods.Shutdown:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
                break;

            case DomainProtocol.Methods.AppInfo:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AppInfoResult
                {
                    Name = "zcode-host (mock)",
                    Version = _options.HostdVersion,
                    Platform = "mock",
                }));
                break;

            case DomainProtocol.Methods.ProjectList:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectListResult
                {
                    Projects = _projects.Select(WithIcon).ToArray(),
                    Revision = 1,
                }));
                break;

            case DomainProtocol.Methods.ProjectTree:
                HandleProjectTree(request);
                break;

            case DomainProtocol.Methods.TaskList:
                HandleTaskList(request);
                break;

            case DomainProtocol.Methods.SessionCreate:
                HandleSessionCreate(request);
                break;

            case DomainProtocol.Methods.SessionRowsRange:
                HandleSessionRowsRange(request);
                break;

            case DomainProtocol.Methods.SessionSend:
                HandleSessionSend(request);
                break;

            case DomainProtocol.Methods.SessionInterrupt:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionInterruptResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    Stopped = true,
                }));
                break;

            case DomainProtocol.Methods.SessionSet:
                HandleSessionSet(request);
                break;

            case DomainProtocol.Methods.SessionSubscribe:
                HandleSessionSubscribe(request);
                break;

            case DomainProtocol.Methods.AttachmentUpload:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AttachmentUploadResult
                {
                    Ref = "mock-att-1",
                    UploadId = "mock-upload-1",
                    FileName = "mock-attachment.png",
                    Mime = "image/png",
                    TotalBytes = 2048,
                    Chunks = 1,
                    Checksum = "sha256:mock",
                }));
                break;

            case DomainProtocol.Methods.AttachmentRead:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AttachmentReadResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    Ref = ReadString(request, "ref") ?? string.Empty,
                    DataBase64 = "AAEC",
                    MediaType = "image/png",
                    TotalBytes = 3,
                }));
                break;

            case DomainProtocol.Methods.AttachmentStat:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AttachmentStatResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    Ref = ReadString(request, "ref") ?? string.Empty,
                    MediaType = "image/png",
                    TotalBytes = 3,
                }));
                break;

            case DomainProtocol.Methods.SessionFileChanges:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionFileChangesResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    Files = 1,
                    Additions = 12,
                    Deletions = 3,
                    State = "active",
                    Items =
                    [
                        new SessionFileChangeItem
                        {
                            Path = "src/mock.rs",
                            Additions = 12,
                            Deletions = 3,
                            WriteCount = 1,
                            ToolNames = ["Edit"],
                        },
                    ],
                }));
                break;

            case DomainProtocol.Methods.SessionRewindPreview:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionRewindPreviewResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    CanApply = true,
                    SafeFiles =
                    [
                        new SessionRewindFile
                        {
                            Path = "src/mock.rs",
                            Action = "restore",
                            OperationCount = 1,
                            ToolNames = ["Edit"],
                        },
                    ],
                }));
                break;

            case DomainProtocol.Methods.SessionRewind:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionRewindResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    Applied = true,
                    CanApply = true,
                }));
                break;

            case DomainProtocol.Methods.SessionFork:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionForkResult
                {
                    ParentSessionId = ReadString(request, "sessionId") ?? string.Empty,
                    SessionId = "sess_mock_fork",
                }));
                break;

            case DomainProtocol.Methods.SessionResync:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionResyncResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    Mode = "resume",
                }));
                break;

            case DomainProtocol.Methods.UsageStats:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new UsageStatsResult
                {
                    Range = ReadString(request, "range") ?? "7d",
                    TimeZone = "UTC",
                    Summary = new UsageSummary
                    {
                        TotalTokens = 123_456,
                        InputTokens = 100_000,
                        OutputTokens = 23_456,
                        TotalSessions = 8,
                        TotalTurns = 42,
                        ToolCallCount = 17,
                        ActiveDays = 5,
                        CurrentStreakDays = 2,
                        FavoriteModel = new UsageFavoriteModel
                        {
                            ModelId = "mock-model",
                            TotalTokens = 100_000,
                            Share = 0.81,
                        },
                    },
                }));
                break;

            case DomainProtocol.Methods.SessionTurnMetrics:
                HandleTurnMetrics(request);
                break;

            case DomainProtocol.Methods.UsageDetail:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(BuildUsageDetail(request)));
                break;

            case DomainProtocol.Methods.UsageCodingPlanQuota:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new CodingPlanQuotaResult
                {
                    Status = "unauthenticated",
                }));
                break;

            case DomainProtocol.Methods.UsageExport:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new UsageExportResult
                {
                    Format = ReadString(request, "format") ?? "csv",
                    Path = Path.Combine(
                        Environment.GetEnvironmentVariable("ZCODE_HOME") ?? ".",
                        "exports",
                        "mock-usage.csv"),
                    Rows = 3,
                    Bytes = 512,
                }));
                break;

            case DomainProtocol.Methods.ProviderListModels:
                HandleProviderListModels(request);
                break;

            case DomainProtocol.Methods.ProviderResolveModelConfig:
                HandleProviderResolveModelConfig(request);
                break;

            case DomainProtocol.Methods.ProviderRefreshModelsCatalog:
                HandleProviderRefreshModelsCatalog(request);
                break;

            case DomainProtocol.Methods.ProjectSetIcon:
                HandleProjectSetIcon(request);
                break;

            case DomainProtocol.Methods.ProjectGetIcons:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectIconsResult
                {
                    Icons = _projectIcons
                        .OrderBy(entry => entry.Key, StringComparer.Ordinal)
                        .Select(entry => new ProjectIconDto
                        {
                            ProjectId = entry.Key,
                            Icon = entry.Value,
                        })
                        .ToArray(),
                }));
                break;

            case DomainProtocol.Methods.ProjectListDeleted:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectListResult
                {
                    Projects = [],
                    Revision = 1,
                }));
                break;

            case DomainProtocol.Methods.AutomationList:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationListResult
                {
                    Automations = _automations.ToArray(),
                }));
                break;

            case DomainProtocol.Methods.AutomationCreate:
                HandleAutomationCreate(request);
                break;

            case DomainProtocol.Methods.AutomationUpdate:
                HandleAutomationUpdate(request);
                break;

            case DomainProtocol.Methods.AutomationPause:
            case DomainProtocol.Methods.AutomationResume:
                HandleAutomationEnabled(request,
                    request.Method == DomainProtocol.Methods.AutomationResume);
                break;

            case DomainProtocol.Methods.AutomationDelete:
                HandleAutomationDelete(request);
                break;

            case DomainProtocol.Methods.AutomationRuns:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationRunsResult
                {
                    AutomationId = ReadString(request, "automationId") ?? string.Empty,
                    Runs = [],
                }));
                break;

            case DomainProtocol.Methods.AutomationRunNow:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationRunNowResult
                {
                    Status = "queued",
                    AutomationId = ReadString(request, "automationId") ?? string.Empty,
                    RunId = "run-mock",
                }));
                break;

            case DomainProtocol.Methods.OffPeakList:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakListResult
                {
                    Tasks = _offPeakTasks.ToArray(),
                    Support = MockOffPeakSupport(),
                }));
                break;

            case DomainProtocol.Methods.OffPeakSupport:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(MockOffPeakSupport()));
                break;

            case DomainProtocol.Methods.OffPeakUpdate:
                HandleOffPeakUpdate(request);
                break;

            case DomainProtocol.Methods.OffPeakPause:
            case DomainProtocol.Methods.OffPeakResume:
                HandleOffPeakState(request, request.Method == DomainProtocol.Methods.OffPeakResume);
                break;

            case DomainProtocol.Methods.OffPeakDelete:
                HandleOffPeakDelete(request);
                break;

            case DomainProtocol.Methods.NotificationFocus:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new NotificationFocusResult
                {
                    Ok = true,
                    SessionId = ReadString(request, "sessionId"),
                    Focused = ReadBool(request, "focused") ?? true,
                }));
                break;

            case DomainProtocol.Methods.InteractionResolve:
                HandleInteractionResolve(request);
                break;

            case DomainProtocol.Methods.InteractionCancel:
                HandleInteractionCancel(request);
                break;

            case DomainProtocol.Methods.ModelList:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ModelListResult
                {
                    Models =
                    [
                        new ModelDto
                        {
                            ProviderId = "zcode",
                            ModelId = "default",
                            DisplayName = "ZCode Default",
                            Selected = true,
                        },
                        new ModelDto
                        {
                            ProviderId = "anthropic",
                            ModelId = "claude-sonnet",
                            DisplayName = "Claude Sonnet",
                            Description = "Mock catalog entry",
                        },
                    ],
                }));
                break;

            case DomainProtocol.Methods.ModelSelect:
                HandleModelSelect(request);
                break;

            case DomainProtocol.Methods.Metrics:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new MetricsResult
                {
                    Hostd = new MetricsProcessDto
                    {
                        Pid = Environment.ProcessId,
                        RssMb = 96.5,
                        PrivateMb = 80.0,
                        Threads = 14,
                        UptimeMs = 42_000,
                    },
                    Agent = new AgentStateDto
                    {
                        State = "ready",
                        Pid = Environment.ProcessId,
                        RssMb = 150.0,
                        Workspaces = 1,
                    },
                }));
                break;

            case DomainProtocol.Methods.GitStatus:
            case DomainProtocol.Methods.GitChanges:
                HandleGitStatus(request);
                break;

            case DomainProtocol.Methods.GitDiff:
                HandleGitDiff(request);
                break;

            case DomainProtocol.Methods.GitStage:
                HandleGitStage(request, staged: true);
                break;

            case DomainProtocol.Methods.GitUnstage:
                HandleGitStage(request, staged: false);
                break;

            case DomainProtocol.Methods.GitDiscard:
                HandleGitDiscard(request);
                break;

            case DomainProtocol.Methods.GitCommit:
                HandleGitCommit(request);
                break;

            case DomainProtocol.Methods.GitBranches:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitBranchesResult
                {
                    HeadRefType = "branch",
                    CurrentBranchName = "main",
                    Branches =
                    [
                        new GitBranchDto { Name = "main", IsCurrent = true, UpstreamName = "origin/main" },
                        new GitBranchDto { Name = "feat/avalonia-hostd" },
                    ],
                }));
                break;

            case DomainProtocol.Methods.GitGenerateCommitMessage:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitCommitMessageResult
                {
                    Message = "feat(mock): 生成提交信息",
                    ProviderId = "zcode",
                    Model = "default",
                }));
                break;

            case DomainProtocol.Methods.WorktreeList:
                lock (_stateGate)
                {
                    EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new WorktreeListResult
                    {
                        SourceRoot = _projects[0].PrimaryRoot,
                        Worktrees = _worktrees.ToArray(),
                    }));
                }

                break;

            case DomainProtocol.Methods.WorktreeCreate:
                HandleWorktreeCreate(request);
                break;

            case DomainProtocol.Methods.WorktreeRemove:
                HandleWorktreeRemove(request);
                break;

            case DomainProtocol.Methods.PtyOpen:
                HandlePtyOpen(request);
                break;

            case DomainProtocol.Methods.PtyWrite:
                HandlePtyWrite(request);
                break;

            case DomainProtocol.Methods.PtyResize:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
                break;

            case DomainProtocol.Methods.PtyClose:
                HandlePtyClose(request);
                break;

            case DomainProtocol.Methods.AuthCancel:
            case DomainProtocol.Methods.AuthLogout:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
                break;

            case DomainProtocol.Methods.AuthCallback:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AuthCallbackResult
                {
                    Attributed = true,
                    State = ReadString(request, "state") ?? string.Empty,
                    FlowState = "pending",
                }));
                break;

            case DomainProtocol.Methods.AuthStatus:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AuthStatusResult
                {
                    SignedIn = true,
                    Account = "mock-user",
                    Provider = "mock",
                    ExpiresAt = DateTimeOffset.UtcNow.AddHours(8),
                    ActiveProvider = "mock",
                    Providers =
                    [
                        new AuthProviderDto { Id = "mock", DisplayName = "Mock 账号", Enabled = true },
                        new AuthProviderDto { Id = "bigmodel", DisplayName = "BigModel", Enabled = true },
                    ],
                }));
                break;

            case DomainProtocol.Methods.AuthStart:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AuthStartResult
                {
                    FlowId = "flow-mock-1",
                    VerificationUrl = "https://example.invalid/zcode/device",
                    ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(10),
                }));
                break;

            case DomainProtocol.Methods.AuthPoll:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AuthPollResult
                {
                    State = "done",
                    Account = "mock-user",
                }));
                break;

            case DomainProtocol.Methods.SettingGet:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SettingResult
                {
                    Revision = 7,
                    Settings = JsonLiteral("{\"desktopNotifications\":true,\"theme\":\"system\"}"),
                }));
                break;

            case DomainProtocol.Methods.SettingUpdate:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SettingResult
                {
                    Revision = 8,
                    Settings = JsonLiteral("{\"desktopNotifications\":true,\"theme\":\"system\"}"),
                }));
                break;

            case DomainProtocol.Methods.SettingGetUserInstructions:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new UserInstructionsResult
                {
                    Content = "# Mock 用户指令\n\n请用中文回答，并保持变更最小。\n",
                    Path = "/mock/workspace/AGENTS.md",
                    Exists = true,
                }));
                break;

            case DomainProtocol.Methods.SettingSaveUserInstructions:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new UserInstructionsResult
                {
                    Content = ReadString(request, "content") ?? string.Empty,
                    Path = "/mock/workspace/AGENTS.md",
                    Exists = true,
                }));
                break;

            case DomainProtocol.Methods.ProviderList:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProviderListResult
                {
                    Revision = 3,
                    DefaultProviderId = "zcode-local",
                    Providers =
                    [
                        new ProviderDto
                        {
                            ProviderId = "zcode-local",
                            ProviderName = "ZCode Local (mock)",
                            Enabled = true,
                            BaseUrl = "http://127.0.0.1:0/v1",
                            ApiType = "openai-chat-completions",
                            HasApiKey = true,
                            Models =
                            [
                                new ProviderModelDto
                                {
                                    ModelId = "claude-sonnet",
                                    DisplayName = "Claude Sonnet",
                                    Enabled = true,
                                    ContextWindow = 200_000,
                                },
                            ],
                        },
                    ],
                }));
                break;

            case DomainProtocol.Methods.SessionContextComposition:
                HandleRichContextComposition(request);
                break;

            case DomainProtocol.Methods.SessionCompact:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionCompactResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    State = "accepted",
                    InputId = "input_mock_compact",
                    OperationId = "op_mock_compact",
                    Response = "已开始压缩上下文（Mock）。",
                }));
                break;

            case DomainProtocol.Methods.SessionPlans:
                HandleRichPlans(request);
                break;

            case DomainProtocol.Methods.SessionBackgroundBashOutput:
                HandleRichBackground(request);
                break;

            case DomainProtocol.Methods.SessionCancelBackgroundTask:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionCancelBackgroundTaskResult
                {
                    SessionId = ReadString(request, "sessionId") ?? string.Empty,
                    TaskId = ReadString(request, "taskId") ?? string.Empty,
                    Cancelled = true,
                    Status = "cancelled",
                    Path = "mock",
                }));
                break;

            case DomainProtocol.Methods.FsList:
                HandleRichFsList(request);
                break;

            case DomainProtocol.Methods.FsRead:
                HandleRichFsRead(request);
                break;

            case DomainProtocol.Methods.FsSearch:
                HandleRichFsSearch(request);
                break;

            case DomainProtocol.Methods.FsWatch:
                EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsWatchResult
                {
                    WatchId = "watch-mock-1",
                    Path = ReadString(request, "path") ?? _projects[0].PrimaryRoot,
                    Recursive = true,
                    WorkspaceRoot = _projects[0].PrimaryRoot,
                }));
                break;

            case DomainProtocol.Methods.TaskGroupList:
                if (_options.Rich)
                {
                    EnqueueResult(request.Id, ZCodeJson.SerializeToElement(MockTaskGroups()));
                    break;
                }

                goto default;

            default:
                EnqueueError(request.Id, RpcErrorCodes.MethodNotFound,
                    $"method '{request.Method}' is not implemented by the Mock host", DomainErrorCodes.MethodNotFound);
                break;
        }
    }

    private static List<string> ReadStringArray(RpcRequestEnvelope request, string name)
    {
        var values = new List<string>();
        if (request.Params is { } parameters &&
            parameters.TryGetProperty(name, out var array) &&
            array.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in array.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    var value = item.GetString();
                    if (!string.IsNullOrEmpty(value)) values.Add(value);
                }
            }
        }

        return values;
    }

    private static bool? ReadBool(RpcRequestEnvelope request, string name)
    {
        if (request.Params is { } parameters &&
            parameters.TryGetProperty(name, out var value) &&
            (value.ValueKind == JsonValueKind.True || value.ValueKind == JsonValueKind.False))
        {
            return value.GetBoolean();
        }

        return null;
    }

    private static string? ReadString(RpcRequestEnvelope request, string name)

    {
        if (request.Params is { } parameters &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static int? ReadInt(RpcRequestEnvelope request, string name)
    {
        if (request.Params is { } parameters &&
            parameters.TryGetProperty(name, out var value) &&
            value.ValueKind == JsonValueKind.Number &&
            value.TryGetInt32(out var parsed))
        {
            return parsed;
        }

        return null;
    }

    private long _frameSeq;

    private static string HostEpoch => $"mock-{Environment.ProcessId}-1";

    private static string LogEpoch => $"mock-log-{Environment.ProcessId}-1";

    private void EnqueueResult(string id, JsonElement result) =>
        _frames.Writer.TryWrite(BuildResponse(id, result, null));

    private void EnqueueError(string id, int code, string message, string? domainCode)
    {
        var json = BuildResponse(id, null, new RpcError
        {
            Code = code,
            Message = message,
            Data = domainCode is null ? null : new RpcErrorData { Code = domainCode },
        });
        _frames.Writer.TryWrite(json);
    }

    private static byte[] BuildResponse(string id, JsonElement? result, RpcError? error)
    {
        var buffer = new MemoryStream(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("jsonrpc", "2.0");
            writer.WriteString("id", id);
            if (error is not null)
            {
                writer.WritePropertyName("error");
                writer.WriteStartObject();
                writer.WriteNumber("code", error.Code);
                writer.WriteString("message", error.Message);
                if (error.Data is not null)
                {
                    writer.WritePropertyName("data");
                    writer.WriteStartObject();
                    if (error.Data.Code is { } dc) writer.WriteString("code", dc);
                    writer.WriteBoolean("retryable", error.Data.Retryable);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }
            else if (result is { } value)
            {
                writer.WritePropertyName("result");
                value.WriteTo(writer);
            }

            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    private void EnqueueEvent(string method, JsonElement parameters)
    {
        var envelope = new RpcNotificationEnvelope { Method = method, Params = parameters };
        _frames.Writer.TryWrite(ZCodeJson.SerializeToUtf8Bytes(envelope));
    }

    private void EnqueueEvent<T>(string method, T parameters)
        where T : notnull =>
        EnqueueEvent(method, ZCodeJson.SerializeToElement(parameters));

    private static System.Text.Json.JsonElement Epoch(long milliseconds)
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            milliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return document.RootElement.Clone();
    }

    private static System.Text.Json.JsonElement JsonLiteral(string json)
    {
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.Clone();
    }

    private void EmitLog(TransportLogLevel level, string message)
    {
        try
        {
            Log?.Invoke(new TransportLogEntry(level, message));
        }
        catch
        {
        }

        _log.Log(level switch
        {
            TransportLogLevel.Trace => RpcLogLevel.Trace,
            TransportLogLevel.Info => RpcLogLevel.Debug,
            TransportLogLevel.Warning => RpcLogLevel.Warning,
            TransportLogLevel.Error => RpcLogLevel.Error,
            _ => RpcLogLevel.Debug,
        }, "mock: " + message);
    }

    public async IAsyncEnumerable<ReadOnlyMemory<byte>> ReadFramesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        await foreach (var frame in _frames.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            yield return frame;
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return ValueTask.CompletedTask;

        if (Interlocked.Exchange(ref _closed, 1) == 0)
        {
            _frames.Writer.TryComplete();
            try
            {
                Closed?.Invoke(new TransportClosedInfo("mock disposed"));
            }
            catch
            {
            }
        }

        _gate.Dispose();
        return ValueTask.CompletedTask;
    }
}
