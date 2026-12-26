using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services.Mock;

/// <summary>
/// In-process stand-in for <c>zcode-hostd</c>: answers Domain RPC v1 requests over NDJSON and
/// emits scripted events (agent status, streamed frames, a permission prompt).
/// <para>
/// This is the "UI without Rust" path: <c>ZCODE_MOCK=1</c> launches the real Avalonia shell with
/// no hostd binary present, and the same transport drives the transport-level tests.
/// </para>
/// </summary>
public sealed class MockHostTransport : IHostTransport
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
    private readonly object _stateGate = new();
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
                    Name = "zcode-hostd (mock)",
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

    private void HandleProjectTree(RpcRequestEnvelope request)
    {
        string projectId = "proj-zcode";
        if (request.Params is { } parameters && parameters.TryGetProperty("projectId", out var id) &&
            id.ValueKind == JsonValueKind.String)
        {
            projectId = id.GetString() ?? projectId;
        }

        var project = _projects.FirstOrDefault(p => p.Id == projectId) ?? _projects[0];
        var root = project.PrimaryRoot;

        var children = _options.Rich
            ? new List<ProjectNodeDto>
            {
                new()
                {
                    Name = "src", Path = Path.Combine(root, "src"), Kind = "folder",
                    Children =
                    [
                        new ProjectNodeDto
                        {
                            Name = "ZCode.App", Path = Path.Combine(root, "src/ZCode.App"), Kind = "folder",
                            Children =
                            [
                                new ProjectNodeDto { Name = "Views", Path = Path.Combine(root, "src/ZCode.App/Views"), Kind = "folder" },
                                new ProjectNodeDto { Name = "Program.cs", Path = Path.Combine(root, "src/ZCode.App/Program.cs"), Kind = "file" },
                            ],
                        },
                        new ProjectNodeDto
                        {
                            Name = "ZCode.Controls", Path = Path.Combine(root, "src/ZCode.Controls"), Kind = "folder",
                            Children =
                            [
                                new ProjectNodeDto { Name = "Themes", Path = Path.Combine(root, "src/ZCode.Controls/Themes"), Kind = "folder" },
                                new ProjectNodeDto { Name = "ArcTranscriptRenderer.cs", Path = Path.Combine(root, "src/ZCode.Controls/ArcTranscriptRenderer.cs"), Kind = "file" },
                            ],
                        },
                    ],
                },
                new ProjectNodeDto
                {
                    Name = "docs", Path = Path.Combine(root, "docs"), Kind = "folder",
                    Children =
                    [
                        new ProjectNodeDto { Name = "m7-ui-notes.md", Path = Path.Combine(root, "docs/m7-ui-notes.md"), Kind = "file" },
                    ],
                },
                new ProjectNodeDto { Name = "README.md", Path = Path.Combine(root, "README.md"), Kind = "file" },
                new ProjectNodeDto { Name = "ZCode.sln", Path = Path.Combine(root, "ZCode.sln"), Kind = "file" },
            }
            : new List<ProjectNodeDto>
            {
                new() { Name = "src", Path = Path.Combine(root, "src"), Kind = "folder" },
                new() { Name = "docs", Path = Path.Combine(root, "docs"), Kind = "folder" },
                new() { Name = "README.md", Path = Path.Combine(root, "README.md"), Kind = "file" },
            };

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectTreeResult
        {
            ProjectId = project.Id,
            Roots =
            [
                new ProjectNodeDto
                {
                    Name = project.Name,
                    Path = root,
                    Kind = "folder",
                    Children = children.ToArray(),
                },
            ],
        }));
    }

    private void HandleTaskList(RpcRequestEnvelope request)
    {
        int offset = 0;
        int limit = 50;
        string? projectId = null;

        if (request.Params is { } parameters)
        {
            if (parameters.TryGetProperty("cursor", out var cursor) && cursor.ValueKind == JsonValueKind.String)
            {
                int.TryParse(cursor.GetString(), out offset);
            }

            if (parameters.TryGetProperty("limit", out var limitElement) && limitElement.TryGetInt32(out var parsedLimit))
            {
                limit = Math.Clamp(parsedLimit, 1, 200);
            }

            if (parameters.TryGetProperty("projectId", out var projectElement) && projectElement.ValueKind == JsonValueKind.String)
            {
                projectId = projectElement.GetString();
            }
        }

        var filtered = string.IsNullOrEmpty(projectId)
            ? _tasks
            : _tasks.Where(t => t.ProjectId == projectId).ToList();

        var page = filtered.Skip(offset).Take(limit).ToArray();
        var next = offset + page.Length < filtered.Count ? (offset + page.Length).ToString() : null;

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new TaskListResult
        {
            Items = page,
            NextCursor = next,
            Revision = 7,
        }));
    }

    private ProjectDto WithIcon(ProjectDto project) =>
        _projectIcons.TryGetValue(project.Id, out var icon)
            ? project with { Icon = icon }
            : project;

    private void HandleTurnMetrics(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId");
        var turnId = ReadString(request, "turnId");
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        IEnumerable<TurnMetricsDto> history = _turnHistory
            .Where(entry => string.IsNullOrEmpty(sessionId) || entry.Key == sessionId)
            .SelectMany(entry => entry.Value);
        if (_options.Rich && !string.IsNullOrEmpty(sessionId) &&
            !_turnHistory.ContainsKey(sessionId))
        {
            // The rich transcript embeds turn ids turn_mock_rich_1..3 regardless of the session id
            // assigned by session.create; synthesize matching history so every assistant answer
            // shows its ZCodeBox rate footer in screenshots and demos.
            history = history.Concat(
            [
                BuildMockMetrics(sessionId, "turn_mock_rich_3", "deepseek-v4.1-flash",
                    "completed", "状态栏已接入实时 tok/s、TTFT 与预估费用。", now - 18_200, 18_200,
                    outputTokens: 1_240, tokPerSecOverride: 68.4, ttftOverride: 800, costOverride: 0.0037),
                BuildMockMetrics(sessionId, "turn_mock_rich_2", "glm-5", "completed",
                    "统计中心按模型、会话、项目与每日趋势汇总。", now - 48_000, 15_400,
                    outputTokens: 860, tokPerSecOverride: 54.2, ttftOverride: 700, costOverride: 0.0026),
                BuildMockMetrics(sessionId, "turn_mock_rich_1", "claude-sonnet-4", "completed",
                    "CSV 与 JSON 导出不含任何对话正文或凭据。", now - 92_000, 38_900,
                    outputTokens: 2_150, tokPerSecOverride: 73.9, ttftOverride: 1_200, costOverride: 0.0064),
            ]);
        }

        var turns = history
            .Where(turn => string.IsNullOrEmpty(turnId) || turn.TurnId == turnId)
            .OrderByDescending(turn => turn.StartedAt)
            .Take(50)
            .ToArray();
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionTurnMetricsResult
        {
            SessionId = sessionId,
            Active = null,
            Latest = turns.FirstOrDefault(),
            Turns = turns,
        }));
    }

    private void HandleProviderListModels(RpcRequestEnvelope request)
    {
        var providerId = ReadString(request, "providerId");
        var models = _options.Rich
            ? new[] { "mock-model", "deepseek-v4.1-flash", "glm-5", "claude-sonnet-4", "gpt-4.1", "qwen3" }
            : new[] { "mock-model", "mock-model-mini" };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProviderListModelsResult
        {
            ProviderId = providerId,
            BaseUrl = ReadString(request, "baseUrl") ?? "https://mock.invalid/v1",
            Models = models,
        }));
    }

    private void HandleProjectSetIcon(RpcRequestEnvelope request)
    {
        var projectId = ReadString(request, "projectId") ?? string.Empty;
        var icon = ReadString(request, "icon");
        if (projectId.Length == 0)
        {
            EnqueueError(request.Id, RpcErrorCodes.InvalidParams, "projectId is required", null);
            return;
        }
        if (!string.IsNullOrEmpty(icon) &&
            (icon.Length > 8 || icon.Any(ch => char.IsControl(ch) || ch is '<' or '>' or '&' or '/' or '\\')))
        {
            EnqueueError(request.Id, RpcErrorCodes.InvalidParams, "project.icon-invalid", null);
            return;
        }

        lock (_stateGate)
        {
            if (string.IsNullOrEmpty(icon)) _projectIcons.Remove(projectId);
            else _projectIcons[projectId] = icon;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ProjectSetIconResult
        {
            ProjectId = projectId,
            Icon = icon,
        }));
    }

    /// <summary>Deterministic local usage detail: rich mode exercises every M7.1 dimension.</summary>
    private UsageDetailResult BuildUsageDetail(RpcRequestEnvelope request)
    {
        var scope = ReadString(request, "scope") ?? "all";
        var window = ReadString(request, "window") ?? "7d";
        var currency = ReadString(request, "currency") ?? "USD";
        if (!_options.Rich)
        {
            return new UsageDetailResult
            {
                Scope = scope,
                Window = window,
                Currency = currency,
                GeneratedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                FromMs = 0,
                ToMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            };
        }

        return new UsageDetailResult
        {
            Scope = scope,
            Window = window,
            Currency = currency,
            GeneratedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            FromMs = 0,
            ToMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            Overview = new UsageOverviewDto
            {
                TotalTokens = 1_284_000,
                InputTokens = 1_040_000,
                OutputTokens = 244_000,
                CacheReadTokens = 812_000,
                CacheWriteTokens = 12_000,
                CacheHitRate = 0.78,
                Requests = 96,
                Turns = 18,
                AvgTtftMs = 820,
                AvgTokPerSec = 68.4,
                AvgDurationMs = 18_200,
                P50TokPerSec = 66.2,
                P95TokPerSec = 92.7,
                P50DurationMs = 15_400,
                P95DurationMs = 38_900,
                ToolCalls = 74,
                ToolErrors = 3,
                CostUsd = 0.4123,
                CostCny = 2.9892,
            },
            Models =
            [
                new UsageModelDetailDto { ProviderId = "mock", Model = "deepseek-v4.1-flash", Requests = 48, Tokens = 812_000, InputTokens = 640_000, OutputTokens = 172_000, CacheHitRate = 0.81, AvgTokPerSec = 72.5, CostUsd = 0.2145, CostCny = 1.5551 },
                new UsageModelDetailDto { ProviderId = "mock", Model = "glm-5", Requests = 26, Tokens = 302_000, InputTokens = 250_000, OutputTokens = 52_000, CacheHitRate = 0.69, AvgTokPerSec = 58.1, CostUsd = 0.1186, CostCny = 0.8599 },
                new UsageModelDetailDto { ProviderId = "mock", Model = "claude-sonnet-4", Requests = 22, Tokens = 170_000, InputTokens = 150_000, OutputTokens = 20_000, CacheHitRate = 0.74, AvgTokPerSec = 64.8, CostUsd = 0.0792, CostCny = 0.5742 },
            ],
            Sessions =
            [
                new UsageSessionDetailDto { SessionId = "sess_mock_rich_1", Title = "M7 主题与布局", ProjectId = "proj-zcode", Directory = "/mock/zcode", Requests = 34, Tokens = 502_000, AvgTokPerSec = 70.2, CostUsd = 0.1618, CostCny = 1.1731 },
                new UsageSessionDetailDto { SessionId = "sess_mock_rich_2", Title = "统计中心数据源", ProjectId = "proj-zcode", Directory = "/mock/zcode", Requests = 22, Tokens = 318_000, AvgTokPerSec = 66.1, CostUsd = 0.1004, CostCny = 0.7279 },
            ],
            Projects =
            [
                new UsageProjectDetailDto { ProjectId = "proj-zcode", Sessions = 2, Requests = 56, Tokens = 820_000, CostUsd = 0.2622, CostCny = 1.9010 },
                new UsageProjectDetailDto { ProjectId = "proj-notes", Sessions = 1, Requests = 40, Tokens = 464_000, CostUsd = 0.1501, CostCny = 1.0882 },
            ],
            Daily =
            [
                new UsageDailyPointDto { Date = "2026-12-22", Tokens = 410_000, Requests = 30, CostUsd = 0.1315 },
                new UsageDailyPointDto { Date = "2026-12-23", Tokens = 502_000, Requests = 38, CostUsd = 0.1618 },
                new UsageDailyPointDto { Date = "2026-12-24", Tokens = 372_000, Requests = 28, CostUsd = 0.1190 },
            ],
            Tools =
            [
                new UsageToolDetailDto { ToolName = "Bash", Category = "Bash", Calls = 32, Errors = 1, ErrorRate = 0.031, AvgDurationMs = 1_240 },
                new UsageToolDetailDto { ToolName = "Edit", Category = "Edit", Calls = 18, Errors = 2, ErrorRate = 0.111, AvgDurationMs = 420 },
                new UsageToolDetailDto { ToolName = "Read", Category = "Read", Calls = 15, Errors = 0, ErrorRate = 0, AvgDurationMs = 90 },
                new UsageToolDetailDto { ToolName = "WebSearch", Category = "Search", Calls = 9, Errors = 0, ErrorRate = 0, AvgDurationMs = 680 },
            ],
        };
    }

    private void HandleSessionCreate(RpcRequestEnvelope request)
    {
        string? projectId = null;
        string? title = null;
        string? workspace = null;
        string? draftSessionId = null;

        if (request.Params is { } parameters)
        {
            if (parameters.TryGetProperty("projectId", out var projectElement) && projectElement.ValueKind == JsonValueKind.String)
            {
                projectId = projectElement.GetString();
            }

            if (parameters.TryGetProperty("draftSessionId", out var draftElement) &&
                draftElement.ValueKind == JsonValueKind.String)
            {
                draftSessionId = draftElement.GetString();
            }

            if (parameters.TryGetProperty("title", out var titleElement) && titleElement.ValueKind == JsonValueKind.String)
            {
                title = titleElement.GetString();
            }

            if (parameters.TryGetProperty("workspacePath", out var workspaceElement) &&
                workspaceElement.ValueKind == JsonValueKind.String)
            {
                workspace = workspaceElement.GetString();
            }
        }

        projectId ??= _projects[0].Id;
        var project = _projects.FirstOrDefault(p => p.Id == projectId) ?? _projects[0];
        workspace ??= project.PrimaryRoot;

        var index = Interlocked.Increment(ref _sessionCounter);
        var sessionId = string.IsNullOrWhiteSpace(draftSessionId)
            ? $"sess_mock_{index}"
            : draftSessionId;
        var session = new MockSession(sessionId, project.Id, workspace, "zcode/default", "default",
            title ?? $"会话 {index} · {DateTimeOffset.Now:HH:mm}");

        lock (_stateGate)
        {
            _sessions[sessionId] = session;
            _transcripts[sessionId] = _options.Rich
                ? BuildRichTranscript()
                : BuildSeedTranscript(_options.SeedMessages);
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionCreateResult
        {
            SessionId = sessionId,
            WorkspacePath = workspace,
            Model = session.Model,
            Mode = session.Mode,
            Title = session.Title,
        }));

        EnqueueEvent(DomainProtocol.Events.SessionIndex, new SessionIndexParams
        {
            Revision = index,
            Upserted =
            [
                new SessionIndexEntryDto
                {
                    SessionId = sessionId,
                    ProjectId = project.Id,
                    Title = session.Title,
                    UpdatedAt = DateTimeOffset.UtcNow,
                },
            ],
        });
        EnqueueEvent(DomainProtocol.Events.TaskIndex, new TaskIndexParams
        {
            Revision = index,
            ChangedTaskIds = [sessionId],
        });
    }

    private void HandleSessionRowsRange(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var limit = Math.Clamp(ReadInt(request, "limit") ?? 200, 1, 300);
        var beforeRowId = ReadInt(request, "beforeRowId");

        List<TranscriptPartDto> all;
        lock (_stateGate)
        {
            if (!_transcripts.TryGetValue(sessionId, out var transcript))
            {
                EnqueueError(request.Id, RpcErrorCodes.SessionNotFound,
                    $"session '{sessionId}' not found", DomainErrorCodes.SessionNotFound);
                return;
            }

            all = [.. transcript];
        }

        int total = all.Count;
        int end = Math.Clamp(beforeRowId ?? total, 0, total);
        int start = Math.Max(0, end - limit);
        var page = all.Skip(start).Take(end - start).ToArray();

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionRowsRangeResult
        {
            SessionId = sessionId,
            Items = page,
            RowsRange = new RowsRangeDto(start, page.Length),
            TotalRows = total,
            HasMoreBefore = start > 0,
            AtLogEpoch = LogEpoch,
        }));
    }

    private void HandleSessionSend(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var text = ReadString(request, "text") ?? string.Empty;

        MockSession? session;
        lock (_stateGate) _sessions.TryGetValue(sessionId, out session);
        if (session is null)
        {
            EnqueueError(request.Id, RpcErrorCodes.SessionNotFound, $"session '{sessionId}' not found",
                DomainErrorCodes.SessionNotFound);
            return;
        }

        var turnId = "turn_" + Guid.NewGuid().ToString("N")[..8];
        var assistantPartId = "msg_" + Guid.NewGuid().ToString("N")[..12];
        var userPartId = "msg_" + Guid.NewGuid().ToString("N")[..12];
        long userRow;
        lock (_stateGate)
        {
            var transcript = _transcripts[sessionId];
            transcript.Add(new TranscriptPartDto
            {
                PartId = userPartId,
                Role = "user",
                Text = text,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                Status = "complete",
            });
            userRow = transcript.Count - 1;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSendResult
        {
            SessionId = sessionId,
            TurnId = turnId,
            Accepted = true,
            UserPartId = userPartId,
        }));

        _ = Task.Run(() => StreamReplyAsync(sessionId, userRow, userPartId, assistantPartId,
            turnId, session.Model, text), CancellationToken.None);
    }

    private static long EstimateTokens(string text)
    {
        long ascii = 0;
        long other = 0;
        foreach (var ch in text)
        {
            if (ch < 128) ascii++;
            else other++;
        }

        return (long)Math.Round(ascii / 4.0) + other;
    }

    private TurnMetricsDto BuildMockMetrics(string sessionId, string turnId, string model,
        string status, string text, long startedAt, long durationMs,
        long? outputTokens = null, double? tokPerSecOverride = null, long? ttftOverride = null,
        double? costOverride = null)
    {
        var output = outputTokens ?? EstimateTokens(text);
        var ttft = ttftOverride ?? (_options.Realtime ? Math.Max(120, _options.LatencyMs * 2) : 180L);
        var tokPerSec = tokPerSecOverride ?? (durationMs > 0 ? output * 1000.0 / durationMs : 0.0);
        var costUsd = costOverride ?? Math.Round(output * 1.1 / 1_000_000.0, 6);
        var toolStats = _options.Rich
            ? new Dictionary<string, ToolStatDto>
            {
                ["Bash"] = new() { Calls = 2, Errors = 0 },
                ["Edit"] = new() { Calls = 1, Errors = 1 },
                ["Read"] = new() { Calls = 1, Errors = 0 },
                ["Search"] = new() { Calls = 0, Errors = 0 },
                ["Agent"] = new() { Calls = 0, Errors = 0 },
                ["Other"] = new() { Calls = 0, Errors = 0 },
            }
            : new Dictionary<string, ToolStatDto>();
        return new TurnMetricsDto
        {
            SessionId = sessionId,
            TurnId = turnId,
            Status = status,
            ModelId = string.IsNullOrEmpty(model) ? "mock-model" : model,
            StartedAt = startedAt,
            UpdatedAt = startedAt + durationMs,
            DurationMs = durationMs,
            TtftMs = ttft,
            ThinkingMs = _options.Rich ? 900 : 0,
            ToolMs = _options.Rich ? 1_240 : 0,
            OutputChars = text.Length,
            OutputTokens = output,
            TokPerSec = Math.Round(tokPerSec, 1),
            PeakTokPerSec = Math.Round(tokPerSec * 1.25, 1),
            AvgTokPerSec = Math.Round(tokPerSec, 1),
            ToolCalls = _options.Rich ? 4 : 0,
            ToolErrors = _options.Rich ? 1 : 0,
            ToolStats = toolStats,
            InputTokens = _options.Rich ? output * 3 : 0,
            CacheReadTokens = _options.Rich ? output : 0,
            CostUsd = costUsd,
            CostCny = Math.Round(costUsd * 7.25, 6),
            Currency = "USD",
            RateSummary =
                $"{(string.IsNullOrEmpty(model) ? "mock-model" : model)} · {tokPerSec:0.0} tok/s · " +
                $"TTFT {ttft / 1000.0:0.0}s · {output:N0} tok · {durationMs / 1000.0:0.0}s · ~${costUsd:0.000}",
        };
    }

    private async Task StreamReplyAsync(string sessionId, long userRow, string userPartId,
        string partId, string turnId, string model, string userText)
    {
        try
        {
            var startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var reply = BuildReply(userText);
            EnqueueEvent(DomainProtocol.Events.SessionTurnMetrics,
                BuildMockMetrics(sessionId, turnId, model, "running", string.Empty, startedAt, 0));

            var chunks = SplitIntoChunks(reply, Math.Max(1, _options.StreamChunks));
            long assistantRow = userRow + 2;

            EnqueueEvent(DomainProtocol.Events.AgentStatus, new AgentStatusParams
            {
                State = "ready",
                Pid = Environment.ProcessId,
                RssMb = 152.0 + Random.Shared.Next(0, 8),
                Workspaces = 1,
            });

            // Same op vocabulary the real agent emits (row.appended / row.delta / row.upserted /
            // state.updated), so the client delta adapter is exercised by the mock too.
            EnqueueDelta(sessionId,
                new SessionDeltaDto { Op = "row.appended", Row = Row(userRow + 1, "turnHeader", turnState: "running") },
                new SessionDeltaDto { Op = "row.appended", Row = Row(userRow, "userInput", text: userText, entityId: userPartId) },
                new SessionDeltaDto { Op = "state.updated", Patch = Running("running", "stoppable") },
                new SessionDeltaDto
                {
                    Op = "row.appended",
                    Row = Row(assistantRow, "assistantText", text: string.Empty, entityId: partId, state: "streaming"),
                });

            var builder = new StringBuilder(reply.Length);
            for (int i = 0; i < chunks.Count; i++)
            {
                if (_options.Realtime && _options.LatencyMs > 0)
                {
                    await Task.Delay(_options.LatencyMs).ConfigureAwait(false);
                }

                builder.Append(chunks[i]);
                EnqueueDelta(sessionId, new SessionDeltaDto
                {
                    Op = "row.delta",
                    RowId = assistantRow,
                    Path = "text",
                    Append = chunks[i],
                });
            }

            EnqueueDelta(sessionId,
                new SessionDeltaDto
                {
                    Op = "row.upserted",
                    Row = Row(assistantRow, "assistantText", text: builder.ToString(), entityId: partId, state: "complete"),
                },
                new SessionDeltaDto { Op = "row.upserted", Row = Row(userRow + 1, "turnHeader", turnState: "completedSuccess") },
                new SessionDeltaDto { Op = "state.updated", Patch = Running("ready", "idle") });

            lock (_stateGate)
            {
                if (_transcripts.TryGetValue(sessionId, out var transcript))
                {
                    transcript.Add(new TranscriptPartDto
                    {
                        PartId = partId,
                        Role = "assistant",
                        Text = builder.ToString(),
                        CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Status = "complete",
                    });
                }
            }

            var finishedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var duration = Math.Max(1, finishedAt - startedAt);
            var final = BuildMockMetrics(sessionId, turnId, model, "completed",
                builder.ToString(), startedAt, duration);
            lock (_stateGate)
            {
                if (!_turnHistory.TryGetValue(sessionId, out var history))
                {
                    history = [];
                    _turnHistory[sessionId] = history;
                }

                history.Insert(0, final);
                if (history.Count > 20) history.RemoveRange(20, history.Count - 20);
            }

            EnqueueEvent(DomainProtocol.Events.SessionTurnMetrics, final);

            if (_options.PromptPermissionOnFirstSend && Interlocked.CompareExchange(ref _prompted, 1, 0) == 0)
            {
                PromptPermission(sessionId);
            }
        }
        catch (Exception ex)
        {
            _log.Log(RpcLogLevel.Error, "mock stream failed", ex);
        }
    }

    private static SessionRowDto Row(long rowId, string kind, string? text = null, string? entityId = null,
        string? state = null, string? turnState = null, string? toolName = null, string? status = null,
        string? toolCallId = null)
    {
        return new SessionRowDto
        {
            RowId = rowId,
            Kind = kind,
            Text = text,
            EntityId = entityId,
            State = state,
            Status = status ?? turnState,
            ToolName = toolName,
            ToolCallId = toolCallId,
            TurnId = "turn_mock",
            CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
    }

    private static SessionStatePatchDto Running(string phase, string stopState) =>
        new() { Control = new SessionControlDto { Phase = phase, StopState = stopState } };

    private void PromptPermission(string sessionId)
    {
        var requestId = "perm_" + Interlocked.Increment(ref _interactionCounter);
        lock (_stateGate) _pendingInteractions.Add(requestId);

        EnqueueEvent(DomainProtocol.Events.InteractionRequested, new InteractionRequestedParams
        {
            InteractionId = requestId,
            RequestId = requestId,
            Kind = "permission",
            SessionId = sessionId,
            ToolName = "shell",
            RiskLevel = "medium",
            Question = "Mock 模式：允许在当前工作区执行 `git status` 吗？",
            Options =
            [
                new InteractionOptionDto { OptionId = "allow_once", Name = "允许一次", Kind = "allow_once" },
                new InteractionOptionDto { OptionId = "allow_session", Name = "本会话允许", Kind = "allow_session" },
                new InteractionOptionDto { OptionId = "deny", Name = "拒绝", Kind = "deny" },
            ],
            ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(5),
        });
    }

    private void HandleInteractionResolve(RpcRequestEnvelope request)
    {
        var interactionId = ReadString(request, "interactionId") ?? string.Empty;
        string? optionId = null;
        if (request.Params is { } parameters &&
            parameters.TryGetProperty("answer", out var answer) &&
            answer.ValueKind == JsonValueKind.Object &&
            answer.TryGetProperty("optionId", out var option) &&
            option.ValueKind == JsonValueKind.String)
        {
            optionId = option.GetString();
        }

        bool known;
        lock (_stateGate) known = _pendingInteractions.Remove(interactionId);
        if (!known)
        {
            EnqueueError(request.Id, RpcErrorCodes.InteractionExpired,
                $"interaction '{interactionId}' is not pending", DomainErrorCodes.InteractionExpired);
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
        EnqueueEvent(DomainProtocol.Events.InteractionResolved, new InteractionResolvedParams
        {
            InteractionId = interactionId,
            RequestId = interactionId,
            Decision = optionId,
            OptionId = optionId,
            By = "ui-1",
        });
    }

    private void HandleInteractionCancel(RpcRequestEnvelope request)
    {
        var interactionId = ReadString(request, "interactionId") ?? string.Empty;
        lock (_stateGate) _pendingInteractions.Remove(interactionId);
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
        EnqueueEvent(DomainProtocol.Events.InteractionResolved, new InteractionResolvedParams
        {
            InteractionId = interactionId,
            RequestId = interactionId,
            Decision = "cancel",
            By = "ui-1",
        });
    }

    private void HandleSessionSet(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var title = ReadString(request, "title");

        if (title is not null)
        {
            lock (_stateGate)
            {
                if (_sessions.TryGetValue(sessionId, out var session))
                {
                    _sessions[sessionId] = session with { Title = title };
                }

                for (int i = 0; i < _tasks.Count; i++)
                {
                    if (string.Equals(_tasks[i].TaskId, sessionId, StringComparison.Ordinal))
                    {
                        _tasks[i] = _tasks[i] with { Title = title };
                    }
                }
            }

            EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSetResult
            {
                SessionId = sessionId,
                Title = title,
            }));
            EnqueueEvent(DomainProtocol.Events.SessionTitle, new SessionTitleParams
            {
                SessionId = sessionId,
                Title = title,
            });
            EnqueueEvent(DomainProtocol.Events.TaskIndex, new TaskIndexParams
            {
                Revision = Interlocked.Increment(ref _sessionCounter),
                ChangedTaskIds = [sessionId],
            });
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSetResult { SessionId = sessionId }));
    }

    private void HandleSessionSubscribe(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId")
            ?? (ReadString(request, "topic") is { } topic && topic.StartsWith("conversation/", StringComparison.Ordinal)
                ? topic["conversation/".Length..]
                : string.Empty);

        MockSession? session;
        List<TranscriptPartDto> page;
        lock (_stateGate)
        {
            _sessions.TryGetValue(sessionId, out session);
            _transcripts.TryGetValue(sessionId, out var transcript);
            page = transcript is null ? [] : [.. transcript];
        }

        var window = page.Skip(Math.Max(0, page.Count - 200)).ToArray();
        var firstRow = page.Count > window.Length ? page.Count - window.Length : 0;

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionSubscribeResult
        {
            SubscriptionId = "sub_mock_1",
            Mode = "snapshot",
            LogEpoch = LogEpoch,
            Seq = 0,
            Topic = "conversation/" + sessionId,
        }));

        // Snapshot first, exactly like the real agent: first open and post-recycle resubscribe
        // both land on this path.
        EnqueueEvent(DomainProtocol.Events.SessionFrame, new SessionFrameParams
        {
            Epoch = HostEpoch,
            Seq = Interlocked.Increment(ref _frameSeq),
            Topic = "conversation/" + sessionId,
            SubscriptionId = "sub_mock_1",
            FromSeq = _frameSeq,
            ToSeq = _frameSeq,
            Payload = new SessionFramePayloadDto
            {
                Kind = "snapshot",
                Snapshot = new SessionSnapshotDto
                {
                    SessionId = sessionId,
                    LogEpoch = LogEpoch,
                    Seq = _frameSeq,
                    Revision = 1,
                    Rows = new SessionRowWindowDto
                    {
                        FirstRowId = firstRow,
                        TotalCount = page.Count,
                        Window = window.Select((part, index) => new SessionRowDto
                        {
                            RowId = firstRow + index,
                            Kind = part.Role switch
                            {
                                "user" => "userInput",
                                "tool" => "toolCall",
                                "system" => "systemNote",
                                _ => "assistantText",
                            },
                            EntityId = part.PartId,
                            Text = part.Text,
                            InputText = part.Role == "tool" ? part.Text : null,
                            State = "complete",
                            CreatedAt = part.CreatedAt,
                            ToolName = part.ToolName,
                            TurnId = part.TurnId,
                        }).ToArray(),
                    },
                    Meta = new SessionMetaDto { Title = session?.Title },
                    Config = new SessionConfigDto
                    {
                        Provider = session?.Model.Split('/')[0],
                        Model = session?.Model.Split('/').LastOrDefault(),
                        Mode = session?.Mode,
                    },
                    Control = new SessionControlDto { Phase = "ready", StopState = "idle" },
                },
            },
        });

        _log.Log(RpcLogLevel.Debug, $"mock subscribe topic=conversation/{sessionId} rows={page.Count}");
    }

    private void HandleRichContextComposition(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionContextCompositionResult
        {
            SessionId = sessionId,
            Composition = new ContextCompositionDto
            {
                SessionId = sessionId,
                Revision = 12,
                Phase = "request",
                MeasuredAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                TokenMethod = "estimated",
                EstimatedTokens = 48_213,
                ProviderInputTokens = 46_020,
                ProviderContextTokens = 47_100,
                FreeTokens = 151_787,
                Model = new ContextCompositionModelDto
                {
                    ProviderId = "zcode",
                    ModelId = "claude-sonnet",
                    ContextWindow = 200_000,
                },
                Categories =
                [
                    new ContextCompositionCategoryDto
                    {
                        Id = "system_prompt", Tokens = 5_200, Chars = 20_800,
                        Items = [new ContextCompositionItemDto { Name = "ZCode system", Tokens = 5_200 }],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "meta_user_context", Tokens = 1_200, Chars = 4_800,
                        Items = [new ContextCompositionItemDto { Name = "AGENTS.md", Tokens = 1_200 }],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "skills", Tokens = 3_400, Chars = 13_600,
                        Items =
                        [
                            new ContextCompositionItemDto { Name = "ui-review", Tokens = 1_800 },
                            new ContextCompositionItemDto { Name = "rpc-trace", Tokens = 1_600 },
                        ],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "tool_prompt", Tokens = 7_800, Chars = 31_200,
                        Items = [new ContextCompositionItemDto { Name = "tool definitions", Tokens = 7_800 }],
                    },
                    new ContextCompositionCategoryDto
                    {
                        Id = "messages", Tokens = 30_613, Chars = 122_452,
                        Items = [new ContextCompositionItemDto { Name = "conversation", Tokens = 30_613 }],
                    },
                ],
            },
        }));
    }

    private void HandleRichPlans(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionPlansResult
        {
            SessionId = sessionId,
            AtSeq = 48,
            AtLogEpoch = LogEpoch,
            Plan = new PlanStateDto
            {
                UpdatedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
                Items =
                [
                    new PlanItemDto { Id = "p1", Content = "开启 compiled bindings 并补齐 x:DataType", Status = "completed" },
                    new PlanItemDto { Id = "p2", Content = "Neutral + Sky 双主题 Token", Status = "completed" },
                    new PlanItemDto { Id = "p3", Content = "WorkbenchLayout 原子持久化", Status = "inProgress" },
                    new PlanItemDto { Id = "p4", Content = "7 个 Shell UserControl 拆分", Status = "inProgress" },
                    new PlanItemDto { Id = "p5", Content = "富 Mock 数据 + 无头截图", Status = "pending" },
                ],
            },
            Plans =
            [
                new PlanProposalDto
                {
                    RowId = 42,
                    EntityId = "plan_mock_1",
                    ToolCallId = "tool_plan_1",
                    ToolName = "ExitPlanMode",
                    State = "complete",
                    Status = "success",
                    CreatedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-30).ToUnixTimeMilliseconds()),
                    InputText = "先完成 M7.0 脚手架，再进入 M7.1 视觉精雕。",
                },
            ],
        }));
    }

    private void HandleRichBackground(RpcRequestEnvelope request)
    {
        var sessionId = ReadString(request, "sessionId") ?? string.Empty;
        var workId = ReadString(request, "workId");
        if (string.IsNullOrEmpty(workId))
        {
            EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionBackgroundBashOutputResult
            {
                SessionId = sessionId,
                Works = RichBackgroundWorks(),
            }));
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new SessionBackgroundBashOutputResult
        {
            SessionId = sessionId,
            Kind = "output",
            WorkId = workId,
            Status = "running",
            Truncated = false,
            OutputPath = "/mock/workspace/.zcode/background/" + workId + ".log",
            Output = """
                     [12:04:01] cargo build --release
                     [12:04:03] Compiling zcode-agent v0.1.0
                     [12:04:11] Finished `release` profile [optimized] target(s)
                     [12:04:11] running 156 tests
                     [12:04:12] test result: ok. 156 passed; 0 failed
                     """,
            Work = RichBackgroundWorks()[0],
        }));
    }

    private static BackgroundWorkDto[] RichBackgroundWorks() =>
    [
        new BackgroundWorkDto
        {
            WorkId = "bg-build-1",
            Kind = "bash",
            Title = "cargo build --release",
            Status = "running",
            Cancellable = true,
            StartedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds()),
            EndedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        },
        new BackgroundWorkDto
        {
            WorkId = "bg-test-2",
            Kind = "bash",
            Title = "dotnet test ZCode.sln",
            Status = "resultPending",
            Cancellable = true,
            ResultSummary = "156 passed",
            StartedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds()),
            EndedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        },
        new BackgroundWorkDto
        {
            WorkId = "bg-agent-3",
            Kind = "subagent",
            Title = "review: shell split",
            Status = "running",
            Cancellable = true,
            StartedAt = Epoch(DateTimeOffset.UtcNow.AddMinutes(-3).ToUnixTimeMilliseconds()),
            EndedAt = Epoch(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()),
        },
    ];

    private void HandleRichFsList(RpcRequestEnvelope request)
    {
        var root = _projects[0].PrimaryRoot;
        var relative = ReadString(request, "path") ?? string.Empty;
        var current = string.IsNullOrEmpty(relative) ? root : Path.Combine(root, relative);
        var prefix = string.IsNullOrEmpty(relative) ? string.Empty : relative.Replace('\\', '/') + "/";

        FsEntryDto Entry(string name, string kind, long size = 0) => new()
        {
            Name = name,
            Path = Path.Combine(current, name),
            RelativePath = prefix + name,
            Kind = kind,
            Size = size,
            MtimeMs = DateTimeOffset.UtcNow.AddMinutes(-15).ToUnixTimeMilliseconds(),
        };

        var top = string.IsNullOrEmpty(relative);
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsListResult
        {
            Path = current,
            RelativePath = relative,
            Entries = top
                ?
                [
                    Entry("src", "directory"),
                    Entry("docs", "directory"),
                    Entry("assets", "directory"),
                    Entry("README.md", "file", 4_812),
                    Entry("ZCode.sln", "file", 2_120),
                    Entry("Directory.Build.props", "file", 1_940),
                ]
                :
                [
                    Entry("ZCode.App", "directory"),
                    Entry("ZCode.Controls", "directory"),
                    Entry("ZCode.ViewModels", "directory"),
                    Entry("ThemeTokens.axaml", "file", 6_240),
                ],
        }));
    }

    private void HandleRichFsRead(RpcRequestEnvelope request)
    {
        var path = ReadString(request, "path") ?? "README.md";
        var content = path.EndsWith("ThemeTokens.axaml", StringComparison.OrdinalIgnoreCase)
            ? """
              <ResourceDictionary.ThemeDictionaries>
                <ResourceDictionary x:Key="Light">
                  <SolidColorBrush x:Key="BgCanvas" Color="#FFFAFAFA" />
                  <SolidColorBrush x:Key="AccentPrimary" Color="#FF0EA5E9" />
                </ResourceDictionary>
                <ResourceDictionary x:Key="Dark">
                  <SolidColorBrush x:Key="BgCanvas" Color="#FF171717" />
                  <SolidColorBrush x:Key="AccentPrimary" Color="#FF38BDF8" />
                </ResourceDictionary>
              </ResourceDictionary.ThemeDictionaries>
              """
            : path.EndsWith("README.md", StringComparison.OrdinalIgnoreCase)
                ? """
                  # ZCode Avalonia

                  M7.0 UI scaffolding: Neutral + Sky themes, persisted workbench layout and the
                  seven-region shell split.
                  """
                : """
                  namespace ZCode.App.Views.Shell;

                  public partial class TitleBarView : UserControl
                  {
                      public TitleBarView() => InitializeComponent();
                  }
                  """;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsReadResult
        {
            Path = path,
            RelativePath = path,
            Content = content,
            Offset = 0,
            BytesRead = content.Length,
            TotalBytes = content.Length,
            Truncated = false,
            IsBinary = false,
            MtimeMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        }));
    }

    private void HandleRichFsSearch(RpcRequestEnvelope request)
    {
        var query = ReadString(request, "query") ?? string.Empty;
        var root = _projects[0].PrimaryRoot;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new FsSearchResult
        {
            Query = query,
            Mode = "content",
            Items =
            [
                new FsSearchItemDto
                {
                    Path = Path.Combine(root, "src/ZCode.Controls/Themes/ThemeTokens.axaml"),
                    RelativePath = "src/ZCode.Controls/Themes/ThemeTokens.axaml",
                    Line = 12,
                    Preview = "BgCanvas = #FAFAFA / #171717",
                },
                new FsSearchItemDto
                {
                    Path = Path.Combine(root, "src/ZCode.ViewModels/Shell/WorkbenchLayoutViewModel.cs"),
                    RelativePath = "src/ZCode.ViewModels/Shell/WorkbenchLayoutViewModel.cs",
                    Line = 34,
                    Preview = "DefaultSidebarWidth = 264",
                },
            ],
        }));
    }

    private TaskGroupStructureDto MockTaskGroups() => new()
    {
        Groups =
        [
            new TaskGroupDto
            {
                Id = "g-ui", Title = "M7.0 UI 脚手架", Color = "violet",
                CreatedAt = 1, UpdatedAt = 2,
            },
            new TaskGroupDto
            {
                Id = "g-rpc", Title = "RPC 收尾", Color = "sky",
                CreatedAt = 1, UpdatedAt = 2,
            },
        ],
        Members =
        [
            new TaskGroupMemberDto
            {
                GroupId = "g-ui", WorkspaceKey = _projects[0].PrimaryRoot,
                TaskId = "task-001", SortOrder = 1,
            },
            new TaskGroupMemberDto
            {
                GroupId = "g-ui", WorkspaceKey = _projects[0].PrimaryRoot,
                TaskId = "task-002", SortOrder = 2,
            },
            new TaskGroupMemberDto
            {
                GroupId = "g-rpc", WorkspaceKey = _projects[0].PrimaryRoot,
                TaskId = "task-003", SortOrder = 1,
            },
        ],
        Order =
        [
            new TaskGroupOrderDto { Type = "group", Key = "g-ui", SortOrder = 1 },
            new TaskGroupOrderDto { Type = "group", Key = "g-rpc", SortOrder = 2 },
        ],
    };

    private void HandleGitStatus(RpcRequestEnvelope request)
    {
        GitChangeDto[] changes;
        lock (_stateGate) changes = _gitChanges.ToArray();

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitStatusResult
        {
            Status = new GitStatusDto
            {
                WorkspacePath = _projects[0].PrimaryRoot,
                RepoRoot = _projects[0].PrimaryRoot,
                BranchName = "main",
                TrackingBranchName = "origin/main",
                HeadRefType = "branch",
                Ahead = 1,
                Behind = 0,
                IsDirty = changes.Length > 0,
                IsGitAvailable = true,
                IsRepository = true,
            },
            Changes = changes,
            Revision = _gitRevision,
        }));
    }

    private void HandleGitDiff(RpcRequestEnvelope request)
    {
        var path = ReadString(request, "path") ?? "README.md";
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitDiffResult
        {
            Path = path,
            Availability = "patch",
            Patch = $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1,2 @@\n line\n+mock diff\n",
        }));
    }

    private void HandleGitStage(RpcRequestEnvelope request, bool staged)
    {
        var paths = ReadStringArray(request, "paths");
        lock (_stateGate)
        {
            for (int i = 0; i < _gitChanges.Count; i++)
            {
                var change = _gitChanges[i];
                if (paths.Count > 0 && !paths.Contains(change.Path) && !paths.Contains(change.RepoRelativePath))
                {
                    continue;
                }

                _gitChanges[i] = change with
                {
                    Section = staged ? "staged" : "unstaged",
                    IsStaged = staged,
                    IsUntracked = staged ? false : change.IsUntracked,
                };
            }

            _gitRevision++;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
    }

    private void HandleGitDiscard(RpcRequestEnvelope request)
    {
        var paths = ReadStringArray(request, "paths");
        lock (_stateGate)
        {
            _gitChanges.RemoveAll(change =>
                paths.Count == 0 || paths.Contains(change.Path) || paths.Contains(change.RepoRelativePath));
            _gitRevision++;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AckResult()));
    }

    private void HandleGitCommit(RpcRequestEnvelope request)
    {
        var message = ReadString(request, "message") ?? "chore(mock): commit";
        lock (_stateGate)
        {
            _gitChanges.RemoveAll(change => string.Equals(change.Section, "staged", StringComparison.Ordinal));
            _gitRevision++;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new GitCommitResult
        {
            CommitHash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N")[..8],
            Message = message,
            Status = new GitStatusDto
            {
                WorkspacePath = _projects[0].PrimaryRoot,
                RepoRoot = _projects[0].PrimaryRoot,
                BranchName = "main",
                IsGitAvailable = true,
                IsRepository = true,
            },
        }));
    }

    private void HandleWorktreeCreate(RpcRequestEnvelope request)
    {
        var source = ReadString(request, "sourcePath")
            ?? ReadString(request, "workspacePath")
            ?? _projects[0].PrimaryRoot;
        var bucket = Guid.NewGuid().ToString("N")[..8];
        var path = Path.Combine(Path.GetTempPath(), "zcode-mock-worktrees", bucket, "repo");
        var entry = new WorktreeEntryDto
        {
            Path = path,
            Bucket = bucket,
            SourceRoot = source,
            Head = "deadbeef",
            State = "ok",
            Dirty = false,
            OnlyIgnored = false,
        };

        lock (_stateGate) _worktrees.Add(entry);

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new WorktreeCreateResult
        {
            Ok = true,
            Worktree = entry,
            Cwd = path,
        }));
    }

    private void HandleWorktreeRemove(RpcRequestEnvelope request)
    {
        var path = ReadString(request, "path") ?? string.Empty;
        bool removed;
        lock (_stateGate) removed = _worktrees.RemoveAll(entry => entry.Path == path) > 0;

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new WorktreeRemoveResult
        {
            Ok = removed,
            Error = removed ? null : new WorktreeErrorDto { Code = "not-managed" },
        }));
    }

    private void HandlePtyOpen(RpcRequestEnvelope request)
    {
        var ptyId = "pty-" + Interlocked.Increment(ref _ptyCounter);
        string cwd;
        lock (_stateGate)
        {
            _ptySessions.Add(ptyId);
            cwd = ReadString(request, "cwd") ?? _projects[0].PrimaryRoot;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PtyOpenResult
        {
            PtyId = ptyId,
            Shell = "mock-shell",
            Cols = ReadInt(request, "cols") ?? 120,
            Rows = ReadInt(request, "rows") ?? 32,
            Cwd = cwd,
        }));

        EnqueuePtyData(ptyId, "mock-pty ready\r\n");
    }

    private void HandlePtyWrite(RpcRequestEnvelope request)
    {
        var ptyId = ReadString(request, "ptyId") ?? string.Empty;
        var data = ReadString(request, "data") ?? string.Empty;
        bool known;
        lock (_stateGate) known = _ptySessions.Contains(ptyId);
        if (!known)
        {
            EnqueueError(request.Id, RpcErrorCodes.InternalError, $"pty '{ptyId}' not found", DomainErrorCodes.PtyNotFound);
            return;
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PtyWriteResult
        {
            Ok = true,
            Bytes = data.Length,
        }));

        // Echo + a fake prompt so terminal rendering can be asserted offline.
        EnqueuePtyData(ptyId, data);
        if (data.EndsWith('\n') || data.EndsWith('\r'))
        {
            EnqueuePtyData(ptyId, "mock-output\r\nmock-pty> ");
        }
    }

    private void HandlePtyClose(RpcRequestEnvelope request)
    {
        var ptyId = ReadString(request, "ptyId") ?? string.Empty;
        bool removed;
        lock (_stateGate) removed = _ptySessions.Remove(ptyId);

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new PtyCloseResult
        {
            Ok = true,
            Closed = removed,
        }));

        if (removed)
        {
            EnqueueEvent(DomainProtocol.Events.PtyExit, new PtyExitParams { PtyId = ptyId, Code = 0 });
        }
    }

    private void EnqueuePtyData(string ptyId, string data)
    {
        EnqueueEvent(DomainProtocol.Events.PtyData, new PtyDataParams
        {
            PtyId = ptyId,
            ChunkSeq = Interlocked.Increment(ref _ptyChunkSeq),
            Data = data,
        });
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

    /// <summary>Test hook: emit a <c>evt.task.index</c> change set.</summary>
    public void EmitTaskIndex(params string[] changedTaskIds) =>
        EnqueueEvent(DomainProtocol.Events.TaskIndex, new TaskIndexParams
        {
            Revision = _gitRevision,
            ChangedTaskIds = changedTaskIds,
        });

    /// <summary>Test hook: emit a <c>evt.session.index</c> with upserted entries.</summary>
    public void EmitSessionIndex(params SessionIndexEntryDto[] entries) =>
        EnqueueEvent(DomainProtocol.Events.SessionIndex, new SessionIndexParams
        {
            Revision = _sessionCounter,
            Upserted = entries,
        });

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

    private void HandleModelSelect(RpcRequestEnvelope request)
    {
        string providerId = "zcode";
        string modelId = "default";

        if (request.Params is { } parameters)
        {
            if (parameters.TryGetProperty("providerId", out var p) && p.ValueKind == JsonValueKind.String)
            {
                providerId = p.GetString() ?? providerId;
            }

            if (parameters.TryGetProperty("modelId", out var m) && m.ValueKind == JsonValueKind.String)
            {
                modelId = m.GetString() ?? modelId;
            }
        }

        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new ModelSelectResult
        {
            ProviderId = providerId,
            ModelId = modelId,
        }));
    }

    private void EnqueueDelta(string sessionId, params SessionDeltaDto[] deltas)
    {
        EnqueueEvent(DomainProtocol.Events.SessionFrame, new SessionFrameParams
        {
            Epoch = HostEpoch,
            Seq = Interlocked.Increment(ref _frameSeq),
            Topic = "conversation/" + sessionId,
            SubscriptionId = "sub_mock_1",
            FromSeq = _frameSeq,
            ToSeq = _frameSeq,
            Payload = new SessionFramePayloadDto
            {
                Kind = "deltas",
                WireVersion = 3,
                Deltas = deltas,
            },
        });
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

    private static List<string> SplitIntoChunks(string text, int target)
    {
        var chunks = new List<string>(target);
        int size = Math.Max(1, (int)Math.Ceiling(text.Length / (double)target));
        for (int i = 0; i < text.Length; i += size)
        {
            chunks.Add(text.Substring(i, Math.Min(size, text.Length - i)));
        }

        return chunks;
    }

    private static string BuildReply(string userText)
    {
        var snippet = userText.Length > 48 ? userText[..48] + "…" : userText;
        return $"""
                ## Mock 回复

                已收到：「{snippet}」

                这是 **离线 Mock 传输** 生成的流式片段，用来验证：

                - NDJSON 帧合并（约 {DateTimeOffset.UtcNow:HH:mm:ss} 起）
                - Markdown 渲染与划词复制
                - `rowsRange` 分页窗口（常驻 ≤300 条）

                ```csharp
                var receipt = await session.SendAsync(sessionId, "你好");
                Console.WriteLine(receipt.Accepted);
                ```

                | 指标 | 值 |
                |---|---|
                | transport | mock:offline |
                | frames | deltas → part.end |

                """;
    }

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

    private static List<TranscriptPartDto> BuildRichTranscript()
    {
        var baseTime = DateTimeOffset.UtcNow.AddMinutes(-42);
        var parts = new List<TranscriptPartDto>();
        var index = 0;

        void Add(string role, string text, string? toolName = null, string? turnId = null)
        {
            parts.Add(new TranscriptPartDto
            {
                PartId = $"rich_{index:D3}",
                Role = role,
                Text = text,
                CreatedAt = baseTime.AddMinutes(index * 2).ToUnixTimeMilliseconds(),
                ToolName = toolName,
                Status = "complete",
                TurnId = turnId,
            });
            index++;
        }

        Add("user", "把 MainWindow 拆成 7 个区域，并把主题换成 ZCode v4.0.0 的 Neutral + Sky。");

        Add("assistant", """
                         > 🧠 Thinking · 7s
                         > 先读现有的 `MainWindow.axaml`，找出所有 Click 事件胶水和硬编码色值；把纯 VM
                         > 逻辑回流成 RelayCommand，再按区域拆成 UserControl，最后接入主题 Token。

                         ## 计划

                         1. **脚手架**：开启 compiled bindings，补齐 `x:DataType`。
                         2. **Token**：`ThemeTokens.axaml` 提供 Light/Dark 两套 Neutral + Sky。
                         3. **持久化**：`WorkbenchLayoutViewModel` 原子写入 `avalonia-layout.json`。
                         4. **拆分**：标题栏 / 侧栏 / Transcript / Composer / 抽屉 / 终端 / 状态栏。
                         5. **闭环**：Mock 富数据 + 无头截图。
                         """, turnId: "turn_mock_rich_1");

        Add("tool", """
                     src/ZCode.App/Views/MainWindow.axaml.cs
                     src/ZCode.App/Views/MainWindow.axaml
                     src/ZCode.Controls/Themes/ThemeTokens.axaml
                     — 3 files, 1,284 lines read
                     """, "Read");

        Add("assistant", """
                         ## 1. 编译绑定与图标路径

                         ```csharp
                         <AvaloniaUseCompiledBindingsByDefault>true</AvaloniaUseCompiledBindingsByDefault>
                         <ApplicationIcon Condition="Exists('Assets/icon.ico')">Assets/icon.ico</ApplicationIcon>
                         <AvaloniaResource Include="Assets\**" />
                         ```

                         `Assets/icon.ico` 已经存在，之前的 `Assets/zcode.ico` 是失效路径。
                         """);

        Add("user", "顺手把 Mock 做成能演示多项目、多轮对话和 Diff 的富数据。");

        Add("assistant", """
                         > 🧠 Thinking · 4s
                         > 通过 `ZCODE_MOCK_RICH=1` 触发，默认路径保持完全不变，现有单测不会受影响。

                         ```diff
                         - Background="#FFF7F7F8"
                         + Background="{DynamicResource BgCanvas}"
                         - Foreground="#FF0068B4"
                         + Foreground="{DynamicResource AccentPrimary}"
                         ```

                         侧栏现在有项目分组、固定任务与未读模式；右抽屉支持 Git / 文件 / 计划 / 后台 / 工作流。
                         """, turnId: "turn_mock_rich_2");

        Add("tool", """
                     $ node tools/ui-snapshot.mjs
                     [snapshot] main-light-1280x800.png  214 KB
                     [snapshot] main-dark-1280x800.png   208 KB
                     [snapshot] main-dark-drawer-1600x960.png  331 KB
                     [snapshot] settings-dark-1280x800.png 176 KB
                     ok: 4/4 PNG > 10 KB
                     """, "Shell");

        Add("user", """
                     把 Composer 底栏、上下文圆环和回答末尾速率行一起收口，并确保 1280×800 下代码块不被静默裁切。
                     顺便检查：
                     1. Thinking 胶囊默认折叠；
                     2. 连续只读工具聚合成一行；
                     3. 用户消息超过 120px 可一键折叠；
                     4. 压缩节点显示前后水位与耗时。
                     """);

        Add("tool", """
                     src/ZCode.App/Views/Shell/ComposerView.axaml
                     src/ZCode.App/Views/Shell/TranscriptView.axaml
                     src/ZCode.Controls/ArcTranscriptRenderer.cs
                     — 3 files, 412 lines read
                     """, "Read");

        Add("tool", """
                     composer|ring|rate -> 12 matches in 4 files
                     """, "Grep");

        Add("system", "上下文压缩完成：128.4k → 41.7k tok · 3.2s");

        Add("assistant", """
                         > 🧠 Thinking · 3.8s
                         > 代码块在 1280×800 会被右侧裁切，改成卡片内软换行后再验证一次。

                         ## 2. 语言与主题

                         ```rust
                         pub struct WorkbenchLayout {
                             pub theme: ThemeMode,
                             pub sidebar_width: f64,
                             pub drawer: DrawerTab,
                         }

                         fn default_layout() -> WorkbenchLayout {
                             Self { theme: ThemeMode::System, sidebar_width: 264.0, drawer: DrawerTab::Git }
                         }
                         ```

                         圆环、速率行与折叠卡片都已在 1280×800 验证，没有重叠。
                         """, turnId: "turn_mock_rich_3");

        return parts;
    }

    private static List<TranscriptPartDto> BuildSeedTranscript(int rows)
    {
        var list = new List<TranscriptPartDto>(rows);
        var baseTime = DateTimeOffset.UtcNow.AddHours(-6);
        for (int i = 0; i < rows; i++)
        {
            bool user = i % 2 == 0;
            var text = user
                ? $"第 {i / 2 + 1} 轮：请检查 `module-{i:D4}` 的边界条件，并给出最小修复。"
                : i % 10 == 8
                    ? $"""
                       ### 第 {i / 2 + 1} 轮结论

                       `module-{i:D4}` 的问题在窗口边界，建议：

                       ```rust
                       let end = start.saturating_add(count.min(MAX_ROWS));
                       ```

                       - 常驻上限 **300** 条
                       - 向上翻页按需拉取
                       """
                    : $"""
                       第 {i / 2 + 1} 轮分析：`module-{i:D4}` 在空输入下返回空窗口，
                       翻页时应带上 `rowsRange` 与 `hasMoreBefore`，避免一次性拉全量。

                       > 这是第 {i} 行种子数据，用于校验分页与虚拟化。
                       """;

            list.Add(new TranscriptPartDto
            {
                PartId = $"seed_{i:D5}",
                Role = user ? "user" : "assistant",
                Text = text,
                CreatedAt = baseTime.AddMinutes(i).ToUnixTimeMilliseconds(),
                Status = "complete",
            });
        }

        return list;
    }

    private static OffPeakSupportDto MockOffPeakSupport() => new()
    {
        Supported = false,
        Reason = "coding-plan-remote-unsupported",
        TicketService = false,
        LocalCapabilities = ["list", "update", "pause", "resume", "delete"],
    };

    private void HandleAutomationCreate(RpcRequestEnvelope request)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var automation = new AutomationDto
        {
            AutomationId = "automation-mock-" + (++_automationCounter),
            Title = ReadString(request, "title") ?? "Mock automation",
            Prompt = ReadString(request, "prompt") ?? string.Empty,
            CronExpr = ReadString(request, "cronExpr") ?? string.Empty,
            WorkspacePath = ReadString(request, "workspacePath") ?? "/mock/workspace",
            Recurring = true,
            Enabled = true,
            LifecycleStatus = "active",
            NextRunAt = now + 3_600_000,
            DispatchStatus = "idle",
            CreatedAt = now,
            UpdatedAt = now,
        };
        _automations.Insert(0, automation);
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationResult
        {
            Automation = automation,
        }));
    }

    private void HandleAutomationUpdate(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "automationId") ?? string.Empty;
        var index = _automations.FindIndex(item => item.AutomationId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32140, "automation.not-found: " + id, "automation.not-found");
            return;
        }

        var current = _automations[index];
        _automations[index] = current with
        {
            Title = ReadString(request, "title") ?? current.Title,
            Prompt = ReadString(request, "prompt") ?? current.Prompt,
            CronExpr = ReadString(request, "cronExpr") ?? current.CronExpr,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationResult
        {
            Automation = _automations[index],
        }));
    }

    private void HandleAutomationEnabled(RpcRequestEnvelope request, bool enabled)
    {
        var id = ReadString(request, "automationId") ?? string.Empty;
        var index = _automations.FindIndex(item => item.AutomationId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32140, "automation.not-found: " + id, "automation.not-found");
            return;
        }

        _automations[index] = _automations[index] with
        {
            Enabled = enabled,
            LifecycleStatus = enabled ? "active" : "paused",
        };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationResult
        {
            Automation = _automations[index],
        }));
    }

    private void HandleAutomationDelete(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "automationId") ?? string.Empty;
        var deleted = _automations.RemoveAll(item => item.AutomationId == id) > 0;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new AutomationDeleteResult
        {
            AutomationId = id,
            Deleted = deleted,
        }));
    }

    private void HandleOffPeakUpdate(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "offPeakTaskId") ?? string.Empty;
        var index = _offPeakTasks.FindIndex(item => item.OffPeakTaskId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32150, "offpeak.not-found: " + id, "offpeak.not-found");
            return;
        }

        if (_offPeakTasks[index].Status is not ("queued" or "paused"))
        {
            EnqueueError(request.Id, -32150,
                "offpeak.not-editable: " + _offPeakTasks[index].Status, "offpeak.not-editable");
            return;
        }

        _offPeakTasks[index] = _offPeakTasks[index] with
        {
            Title = ReadString(request, "title") ?? _offPeakTasks[index].Title,
            UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
        };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakTaskResult
        {
            Task = _offPeakTasks[index],
        }));
    }

    private void HandleOffPeakState(RpcRequestEnvelope request, bool resume)
    {
        var id = ReadString(request, "offPeakTaskId") ?? string.Empty;
        var index = _offPeakTasks.FindIndex(item => item.OffPeakTaskId == id);
        if (index < 0)
        {
            EnqueueError(request.Id, -32150, "offpeak.not-found: " + id, "offpeak.not-found");
            return;
        }

        var expected = resume ? "paused" : "queued";
        if (_offPeakTasks[index].Status != expected)
        {
            EnqueueError(request.Id, -32150,
                "offpeak.invalid-state: " + _offPeakTasks[index].Status, "offpeak.invalid-state");
            return;
        }

        _offPeakTasks[index] = _offPeakTasks[index] with { Status = resume ? "queued" : "paused" };
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakTaskResult
        {
            Task = _offPeakTasks[index],
        }));
    }

    private void HandleOffPeakDelete(RpcRequestEnvelope request)
    {
        var id = ReadString(request, "offPeakTaskId") ?? string.Empty;
        var deleted = _offPeakTasks.RemoveAll(item => item.OffPeakTaskId == id) > 0;
        EnqueueResult(request.Id, ZCodeJson.SerializeToElement(new OffPeakDeleteResult
        {
            OffPeakTaskId = id,
            Deleted = deleted,
        }));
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
