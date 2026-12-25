using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Tests.Support;
using ZCode.ViewModels.Session;
using ZCode.ViewModels.Settings;
using Xunit;

namespace ZCode.Tests;

/// <summary>
/// M6.3 coverage: composer `/` and `@` completion, context/compact, plans, background works,
/// plugin management and the workspace trust review — all against service doubles so the view
/// models stay testable without hostd.
/// </summary>
public sealed class M63ComposerContextTests
{
    // ── composer completion ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("/", ComposerCompletionKind.Slash, "")]
    [InlineData("/com", ComposerCompletionKind.Slash, "com")]
    [InlineData("第一行\n/comp", ComposerCompletionKind.Slash, "comp")]
    [InlineData("see @READ", ComposerCompletionKind.Mention, "READ")]
    public void Completion_parses_the_trailing_token(string text, ComposerCompletionKind kind,
        string query)
    {
        Assert.True(ComposerCompletion.TryParse(text, out var request));
        Assert.Equal(kind, request.Kind);
        Assert.Equal(query, request.Query);
    }

    [Theory]
    [InlineData("a/b")]           // a path is not a command
    [InlineData("hello ")]
    [InlineData("mail me@example")] // no whitespace before @
    [InlineData("")]
    public void Completion_ignores_non_tokens(string text) =>
        Assert.False(ComposerCompletion.TryParse(text, out _));

    [Fact]
    public void Typing_a_sigil_requests_candidates_and_accept_replaces_the_token()
    {
        var composer = new ComposerViewModel();
        var requests = new List<ComposerCompletionRequest>();
        composer.CompletionRequested += requests.Add;

        composer.Text = "请查看 @REA";
        Assert.Single(requests);
        Assert.Equal(ComposerCompletionKind.Mention, requests[0].Kind);
        Assert.Equal("REA", requests[0].Query);

        composer.SetCandidates(ComposerCompletionKind.Mention,
        [
            new ComposerCandidateViewModel("file", "README.md", "readme", "@README.md"),
            new ComposerCandidateViewModel("skill", "read-skill", "skill", "@read-skill"),
        ]);
        Assert.True(composer.HasCandidates);
        Assert.Equal("README.md", composer.SelectedCandidate?.Label);

        composer.MoveCandidateSelection(-1);
        Assert.Equal("read-skill", composer.SelectedCandidate?.Label);
        composer.MoveCandidateSelection(1);
        Assert.Equal("README.md", composer.SelectedCandidate?.Label);

        Assert.True(composer.TryAcceptSelectedCandidate());
        Assert.Equal("请查看 @README.md ", composer.Text);
        Assert.False(composer.HasCandidates);
    }

    [Fact]
    public void Composition_start_closes_the_inline_list()
    {
        var composer = new ComposerViewModel();
        composer.SetCandidates(ComposerCompletionKind.Slash,
            [new ComposerCandidateViewModel("command", "/compact", null, "/compact ")]);
        Assert.True(composer.HasCandidates);

        composer.IsComposing = true;
        Assert.False(composer.HasCandidates);
    }

    // ── wire shapes ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Commands_query_serializes_status_keys_and_catalog_filters()
    {
        var frames = new List<string>();
        await using var transport = new TestTransport
        {
            Responder = frame =>
            {
                frames.Add(frame);
                return frame.Contains("\"commands\"")
                    ? TestTransport.Respond(frame,
                        """{"source":"agent","results":[{"key":{"sessionId":null,"commandId":"c1"},"result":"unknown"}],"clock":null,"commands":[],"cached":false}""")
                    : TestTransport.Respond(frame,
                        """{"source":"snapshot","results":[],"commands":[{"name":"compact","description":"d","inputHint":"/compact","source":"builtin"}],"clock":null,"cached":true}""");
            },
        };
        await using var client = new RpcClient(transport);
        var service = new RpcCommandsMentionsService(client);

        var status = await service.QueryCommandStatusAsync(
            [new CommandKeyDto { SessionId = null, CommandId = "c1" }]);
        Assert.Equal("agent", status.Source);
        Assert.Equal("unknown", status.Results[0].Result.GetString());
        Assert.Contains("\"commands.query\"", frames[0]);
        Assert.Contains("\"commandId\":\"c1\"", frames[0]);

        var catalog = await service.QueryCommandsAsync("sess_1", "com", limit: 5);
        Assert.True(catalog.Cached);
        Assert.Equal("compact", catalog.Commands[0].Name);
        Assert.Contains("\"sessionId\":\"sess_1\"", frames[1]);
        Assert.Contains("\"query\":\"com\"", frames[1]);
    }

    [Fact]
    public async Task Mentions_query_serializes_the_aggregate_request()
    {
        string? sent = null;
        await using var transport = new TestTransport
        {
            Responder = frame =>
            {
                sent = frame;
                return TestTransport.Respond(frame,
                    """{"items":[{"kind":"file","id":"src/a.rs","label":"src/a.rs","description":"a","insertText":"@src/a.rs","source":"workspace"}],"sources":{"files":1,"skills":0,"plugins":0,"pluginItems":0},"warnings":[]}""");
            },
        };
        await using var client = new RpcClient(transport);
        var service = new RpcCommandsMentionsService(client);

        var result = await service.QueryMentionsAsync("sess_1", "a", limit: 10,
            workspacePath: "/ws");
        Assert.Equal("file", result.Items[0].Kind);
        Assert.Equal("@src/a.rs", result.Items[0].InsertText);
        Assert.NotNull(sent);
        Assert.Contains("\"mentions.query\"", sent);
        Assert.Contains("\"query\":\"a\"", sent);
        Assert.Contains("\"limit\":10", sent);
    }

    // ── context / compact ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Context_panel_shows_usage_and_compacts()
    {
        var context = new FakeContextService
        {
            Composition = new SessionContextCompositionResult
            {
                SessionId = "s1",
                Composition = new ContextCompositionDto
                {
                    SessionId = "s1",
                    Revision = 3,
                    Phase = "request",
                    EstimatedTokens = 1200,
                    ProviderContextTokens = 12500,
                    FreeTokens = 187500,
                    Model = new ContextCompositionModelDto
                    {
                        ProviderId = "p",
                        ModelId = "m",
                        ContextWindow = 200000,
                    },
                    Categories =
                    [
                        new ContextCompositionCategoryDto { Id = "messages", Tokens = 12000, Chars = 4000 },
                        new ContextCompositionCategoryDto { Id = "skills", Tokens = 500, Chars = 2000 },
                    ],
                },
            },
        };
        using var panel = new ContextPanelViewModel(context, () => "s1");
        await panel.RefreshAsync();

        Assert.True(panel.IsAvailable);
        Assert.Equal(12500, panel.UsedTokens);
        Assert.Equal(200000, panel.ContextWindow);
        Assert.Equal("上下文 12.5k / 200k", panel.UsageLabel);
        Assert.Equal(2, panel.Categories.Count);
        Assert.Equal("messages", panel.Categories[0].Id); // sorted by tokens

        context.CompactResult = new SessionCompactResult
        {
            SessionId = "s1",
            State = "already_running",
            AlreadyRunning = true,
        };
        panel.CompactInstructions = "保留架构结论";
        await panel.CompactAsync();
        Assert.Contains("已在进行中", panel.StatusText);
        Assert.Equal("保留架构结论", context.LastCompactInstructions);
    }

    [Fact]
    public async Task Context_panel_reports_a_missing_composition_honestly()
    {
        var context = new FakeContextService
        {
            Composition = new SessionContextCompositionResult { SessionId = "s1" },
        };
        using var panel = new ContextPanelViewModel(context, () => "s1");
        await panel.RefreshAsync();
        Assert.False(panel.IsAvailable);
        Assert.Contains("尚未测量", panel.StatusText);
        Assert.Equal("上下文 —", panel.UsageLabel);
    }

    // ── plans ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plans_panel_lists_todo_items_and_proposals()
    {
        var context = new FakeContextService
        {
            Plans = new SessionPlansResult
            {
                SessionId = "s1",
                AtSeq = 42,
                AtLogEpoch = "e1",
                Plan = new PlanStateDto
                {
                    Items =
                    [
                        new PlanItemDto { Id = "1", Content = "读协议", Status = "completed" },
                        new PlanItemDto { Id = "2", Content = "写 hostd", Status = "inProgress" },
                        new PlanItemDto { Id = "3", Content = "跑 E2E", Status = "pending" },
                    ],
                },
                Plans =
                [
                    new PlanProposalDto { RowId = 7, EntityId = "tc_1", ToolName = "ExitPlanMode" },
                ],
            },
        };
        var plans = new PlansPanelViewModel(context, () => "s1");
        await plans.RefreshAsync();

        Assert.True(plans.HasPlan);
        Assert.Equal(3, plans.Items.Count);
        Assert.Equal(1, plans.CompletedCount);
        Assert.Equal("已完成", plans.Items[0].StatusLabel);
        Assert.Equal("▶", plans.Items[1].Marker);
        Assert.Single(plans.Proposals);
        Assert.Equal("计划 1/3", plans.SummaryLabel);
    }

    // ── background works ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Background_panel_lists_reads_and_cancels_a_bash_work()
    {
        var context = new FakeContextService
        {
            Works = new SessionBackgroundBashOutputResult
            {
                SessionId = "s1",
                Works =
                [
                    new BackgroundWorkDto
                    {
                        WorkId = "work_1",
                        Kind = "bash",
                        Title = "cargo test",
                        Status = "running",
                        Cancellable = true,
                    },
                ],
            },
            Output = new SessionBackgroundBashOutputResult
            {
                SessionId = "s1",
                Kind = "output",
                WorkId = "work_1",
                Status = "running",
                Output = "running 514 tests",
                Truncated = true,
                OutputPath = "/tmp/work_1.log",
            },
            Cancel = new SessionCancelBackgroundTaskResult
            {
                SessionId = "s1",
                TaskId = "work_1",
                Cancelled = true,
                Status = "cancelled",
                Path = "session/cancelBackgroundTask",
            },
        };
        var tasks = new BackgroundTasksViewModel(context, () => "s1");
        await tasks.RefreshAsync();
        Assert.Single(tasks.Works);
        Assert.True(tasks.HasWorks);
        Assert.True(tasks.CanCancel);

        await tasks.LoadOutputAsync();
        Assert.Equal("running 514 tests", tasks.Output);
        Assert.Contains("已截断", tasks.OutputLabel);

        await tasks.CancelSelectedAsync();
        Assert.Equal("work_1", context.LastCancelledTaskId);
        Assert.Contains("已停止", tasks.StatusText);
    }

    // ── plugins ───────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Plugins_page_lists_installs_toggles_and_trusts()
    {
        var plugins = new FakePluginsService
        {
            List = new PluginsListResult
            {
                Plugins =
                [
                    new PluginInfoDto
                    {
                        Id = "pdf@official",
                        Name = "pdf",
                        Enabled = true,
                        Marketplace = "official",
                        Version = "1.0.0",
                        RootPath = ".zcode/plugins/pdf",
                        WorkspaceTrust = new PluginWorkspaceTrustDto
                        {
                            State = "pending",
                            PluginRoot = "plugins/pdf",
                            DeclarationDigest = new string('a', 64),
                        },
                    },
                ],
            },
            Overview = new PluginsOverviewResult
            {
                Marketplaces =
                [
                    new PluginMarketplaceDto { Id = "official", Name = "Official", PluginCount = 3 },
                ],
                AvailablePlugins =
                [
                    new PluginStoreEntryDto { Name = "pdf", Marketplace = "official", DisplayName = "PDF" },
                ],
                Capability = new PluginsCapabilityDto { Supported = true },
            },
        };
        var vm = new PluginsViewModel(plugins);
        await vm.LoadAsync();

        Assert.Single(vm.Plugins);
        Assert.Single(vm.Available);
        Assert.Equal("pdf", vm.InstallPluginName); // selecting a store row fills the form
        Assert.Contains("插件 UI 页面", vm.CapabilityText);

        await vm.ToggleAsync();
        Assert.Equal("pdf@official", plugins.LastEnabledPluginId);
        Assert.False(plugins.LastEnabled);

        await vm.TrustAsync();
        Assert.Equal("plugins/pdf", plugins.LastTrustRoot);
        Assert.True(plugins.LastTrusted);
    }

    [Fact]
    public async Task Plugins_install_requires_a_marketplace()
    {
        var plugins = new FakePluginsService();
        var vm = new PluginsViewModel(plugins);
        vm.InstallPluginName = "pdf";
        await vm.InstallAsync();
        Assert.Contains("安装需要插件名与市场", vm.StatusText);
        Assert.Null(plugins.LastInstall);
    }

    // ── trust review ──────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Trust_window_lists_and_approves_a_hook_review()
    {
        var trust = new FakeTrustService
        {
            Hooks = new WorkspaceHooksTrustResult
            {
                Admission = new WorkspaceHookAdmissionDto
                {
                    PendingCount = 1,
                    BundleDigest = new string('b', 64),
                },
                Review = new WorkspaceHookReviewDto
                {
                    ReviewFlowId = "flow_1",
                    Generation = 2,
                    InteractionId = "hook_1",
                    SessionId = "s1",
                    WorkspaceLabel = "demo",
                    BundleDigest = new string('b', 64),
                    Items =
                    [
                        new WorkspaceHookReviewItemDto
                        {
                            ReviewItemId = "workspace-hook-0-SessionStart-0-0",
                            Event = "SessionStart",
                            DisplayCommand = "echo hook",
                            TrustState = "pending_trust",
                        },
                    ],
                },
            },
            Mcp = new WorkspaceMcpTrustResult
            {
                Servers =
                [
                    new WorkspaceMcpTrustServerDto
                    {
                        Name = "files",
                        Status = "untrusted",
                        Transport = "stdio",
                        Trusted = false,
                        DeclarationDigest = new string('c', 64),
                    },
                ],
            },
        };
        var vm = new TrustViewModel(trust, () => "s1");
        await vm.LoadAsync();

        Assert.True(vm.HasHookReview);
        Assert.True(vm.HookItems[0].IsSelected);
        Assert.True(vm.CanApproveHooks);
        Assert.Equal(new string('b', 64), vm.BundleDigest);
        Assert.Single(vm.McpServers);

        await vm.ApproveHooksAsync();
        Assert.Equal("s1", trust.LastApprovedSessionId);
        Assert.Equal("workspace-hook-0-SessionStart-0-0", trust.LastApprovedItems![0]);
        Assert.Contains("已信任", vm.StatusText);

        await vm.SetMcpTrustAsync(vm.McpServers[0], trusted: true);
        Assert.Equal("files", trust.LastMcpServer);
        Assert.True(trust.LastMcpTrusted);
    }

    [Fact]
    public void Trust_digest_grant_requires_two_full_digests()
    {
        var vm = new TrustViewModel(new FakeTrustService(), () => "s1");
        Assert.False(vm.CanGrantDigest);
        vm.BundleDigest = new string('d', 64);
        Assert.False(vm.CanGrantDigest);
        vm.HookDeclarationDigest = new string('e', 63);
        Assert.False(vm.CanGrantDigest);
        vm.HookDeclarationDigest = new string('e', 64);
        Assert.True(vm.CanGrantDigest);
    }

    [Fact]
    public async Task Workspace_trust_services_send_the_documented_wire_shapes()
    {
        var frames = new List<string>();
        await using var transport = new TestTransport
        {
            Responder = frame =>
            {
                frames.Add(frame);
                return frame.Contains("\"action\":\"list\"")
                    ? TestTransport.Respond(frame,
                        """{"path":null,"accepted":null,"reasonCode":null,"admission":{"pendingCount":0,"bundleDigest":null},"review":null,"mcpAdmission":null}""")
                    : TestTransport.Respond(frame,
                        """{"accepted":true,"reasonCode":null,"servers":[],"warnings":[]}""");
            },
        };
        await using var client = new RpcClient(transport);
        var service = new RpcWorkspaceTrustService(client);

        await service.ListMcpAsync();
        Assert.Contains("\"workspace.mcpTrust\"", frames[0]);
        Assert.Contains("\"action\":\"list\"", frames[0]);

        await service.SetMcpTrustAsync("files", new string('a', 64), trusted: true);
        Assert.Contains("\"workspace.mcpTrust\"", frames[1]);
        Assert.Contains("\"serverName\":\"files\"", frames[1]);
        Assert.Contains("\"trusted\":true", frames[1]);

        await service.ApproveHooksAsync("s1", ["hook-1"]);
        Assert.Contains("\"workspace.hooksTrustGrant\"", frames[2]);
        Assert.Contains("\"action\":\"approve\"", frames[2]);
        Assert.Contains("\"reviewItemIds\":[\"hook-1\"]", frames[2]);
    }

    // ── doubles ───────────────────────────────────────────────────────────────────────────

    private sealed class FakeContextService : ISessionContextService
    {
        public SessionContextCompositionResult Composition { get; set; } =
            new() { SessionId = "s1" };

        public SessionCompactResult CompactResult { get; set; } = new() { SessionId = "s1" };

        public SessionPlansResult Plans { get; set; } = new() { SessionId = "s1" };

        public SessionBackgroundBashOutputResult Works { get; set; } = new() { SessionId = "s1" };

        public SessionBackgroundBashOutputResult Output { get; set; } = new() { SessionId = "s1" };

        public SessionCancelBackgroundTaskResult Cancel { get; set; } = new() { SessionId = "s1" };

        public string? LastCompactInstructions { get; private set; }

        public string? LastCancelledTaskId { get; private set; }

#pragma warning disable CS0067 // the panel does not raise this in unit tests
        public event Action<SessionContextCompositionEvent>? ContextCompositionChanged;
#pragma warning restore CS0067

        public Task<SessionContextCompositionResult> GetContextCompositionAsync(string sessionId,
            CancellationToken ct = default)
        {
            return Task.FromResult(Composition with { SessionId = sessionId });
        }

        public Task<SessionCompactResult> CompactAsync(string sessionId, string? instructions = null,
            CancellationToken ct = default)
        {
            LastCompactInstructions = instructions;
            return Task.FromResult(CompactResult);
        }

        public Task<SessionPlansResult> GetPlansAsync(string sessionId, CancellationToken ct = default) =>
            Task.FromResult(Plans);

        public Task<SessionBackgroundBashOutputResult> ListBackgroundWorksAsync(string sessionId,
            CancellationToken ct = default) => Task.FromResult(Works);

        public Task<SessionBackgroundBashOutputResult> GetBackgroundBashOutputAsync(string sessionId,
            string workId, CancellationToken ct = default) => Task.FromResult(Output);

        public Task<SessionCancelBackgroundTaskResult> CancelBackgroundTaskAsync(string sessionId,
            string taskId, CancellationToken ct = default)
        {
            LastCancelledTaskId = taskId;
            return Task.FromResult(Cancel with { TaskId = taskId });
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakePluginsService : IPluginsService
    {
        public PluginsListResult List { get; set; } = new();

        public PluginsOverviewResult Overview { get; set; } = new();

        public string? LastEnabledPluginId { get; private set; }

        public bool LastEnabled { get; private set; }

        public string? LastTrustRoot { get; private set; }

        public bool LastTrusted { get; private set; }

        public (string Name, string Marketplace)? LastInstall { get; private set; }

        public Task<PluginsListResult> ListAsync(string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(List);

        public Task<PluginsOverviewResult> GetOverviewAsync(string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(Overview);

        public Task<PluginsDescribeResult> DescribeAsync(string pluginName, string marketplace,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsDescribeResult());

        public Task<PluginsInstallResult> InstallAsync(string pluginName, string marketplace,
            string? scope = null, string? workspacePath = null, CancellationToken ct = default)
        {
            LastInstall = (pluginName, marketplace);
            return Task.FromResult(new PluginsInstallResult());
        }

        public Task<PluginsUninstallResult> UninstallAsync(string pluginId, bool removeCache = false,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsUninstallResult());

        public Task<JsonElement> UpdateAsync(string? pluginId, string? marketplace = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(default(JsonElement));

        public Task<PluginsSetEnabledResult> SetEnabledAsync(string pluginId, bool enabled,
            string? workspacePath = null, CancellationToken ct = default)
        {
            LastEnabledPluginId = pluginId;
            LastEnabled = enabled;
            return Task.FromResult(new PluginsSetEnabledResult { Enabled = enabled });
        }

        public Task<PluginsConfigureResult> ConfigureAsync(string pluginId, JsonElement options,
            string? scope = null, string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsConfigureResult { PluginId = pluginId });

        public Task<PluginsConfigureResult> ResetConfigAsync(string pluginId, string? scope = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsConfigureResult { PluginId = pluginId });

        public Task<PluginsValidateResult> ValidateAsync(string? pluginName = null,
            string? marketplace = null, string? source = null, string? workspacePath = null,
            CancellationToken ct = default) => Task.FromResult(new PluginsValidateResult { Ok = true });

        public Task<PluginOperationResult> RestoreBuiltinAsync(string pluginId,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginOperationResult { PluginId = pluginId });

        public Task<PluginsCancelOperationResult> CancelOperationAsync(string operationId,
            CancellationToken ct = default) =>
            Task.FromResult(new PluginsCancelOperationResult { OperationId = operationId });

        public Task<PluginsReferenceCatalogResult> GetReferenceCatalogAsync(string? sessionId = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsReferenceCatalogResult());

        public Task<PluginsMarketplaceMutationResult> AddMarketplaceAsync(string source,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsMarketplaceMutationResult());

        public Task<PluginsMarketplaceMutationResult> RemoveMarketplaceAsync(string marketplace,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsMarketplaceMutationResult());

        public Task<PluginsMarketplaceMutationResult> UpdateMarketplaceAsync(string? marketplace = null,
            string? workspacePath = null, CancellationToken ct = default) =>
            Task.FromResult(new PluginsMarketplaceMutationResult());

        public Task<JsonElement> SetWorkspaceTrustAsync(string pluginRoot, string declarationDigest,
            bool trusted, string? workspacePath = null, CancellationToken ct = default)
        {
            LastTrustRoot = pluginRoot;
            LastTrusted = trusted;
            return Task.FromResult(default(JsonElement));
        }
    }

    private sealed class FakeTrustService : IWorkspaceTrustService
    {
        public WorkspaceHooksTrustResult Hooks { get; set; } = new();

        public WorkspaceMcpTrustResult Mcp { get; set; } = new();

        public string? LastApprovedSessionId { get; private set; }

        public string[]? LastApprovedItems { get; private set; }

        public string? LastMcpServer { get; private set; }

        public bool LastMcpTrusted { get; private set; }

        public Task<WorkspaceHooksTrustResult> ListHooksAsync(string? sessionId = null,
            CancellationToken ct = default) => Task.FromResult(Hooks);

        public Task<WorkspaceHooksTrustResult> ApproveHooksAsync(string sessionId,
            IReadOnlyList<string> reviewItemIds, CancellationToken ct = default)
        {
            LastApprovedSessionId = sessionId;
            LastApprovedItems = reviewItemIds.ToArray();
            return Task.FromResult(new WorkspaceHooksTrustResult
            {
                Path = "review-command",
                Accepted = true,
            });
        }

        public Task<WorkspaceHooksTrustResult> GrantHookDigestsAsync(string bundleDigest,
            string hookDeclarationDigest, CancellationToken ct = default) =>
            Task.FromResult(new WorkspaceHooksTrustResult
            {
                Path = "digest-grant",
                Accepted = true,
            });

        public Task<WorkspaceMcpTrustResult> ListMcpAsync(CancellationToken ct = default) =>
            Task.FromResult(Mcp);

        public Task<WorkspaceMcpTrustResult> SetMcpTrustAsync(string serverName,
            string declarationDigest, bool trusted, CancellationToken ct = default)
        {
            LastMcpServer = serverName;
            LastMcpTrusted = trusted;
            return Task.FromResult(new WorkspaceMcpTrustResult { Accepted = true });
        }
    }
}
