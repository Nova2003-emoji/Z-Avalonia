using ZCode.Domain.Rpc;
using ZCode.Host.Host;
using ZCode.Rpc;
using ZCode.Services;
using ZCode.Services.Preview;
using ZCode.Services.WebRemote;
#if ZCODE_DEV_HARNESS
using ZCode.Services.Mock;
using ZCode.Services.Replay;
#endif

namespace ZCode.App.Composition;

/// <summary>
/// Single-process composition root: transport → RpcClient → HostConnection → services.
/// Host selection is explicit and platform-neutral:
/// <list type="bullet">
/// <item><c>ZCODE_MOCK=1</c> — force the offline Mock host (UI/dev/demo);</item>
/// <item><c>ZCODE_REPLAY=&lt;file.ndjson&gt;</c> — replay a recorded protocol fixture (tests/demos);</item>
/// <item>otherwise default to pure in-process <c>ZCode.Host</c> (<see cref="InProcessHostTransport"/>).</item>
/// </list>
/// The mock/replay transports are developer scaffolding: they compile only with
/// <c>ZCODE_DEV_HARNESS</c>, so a production NativeAOT image resolves straight to the in-process
/// host and full trimming drops <c>MockHostTransport*</c>, <c>MockHostOptions</c> and
/// <c>ReplayHostTransport</c> entirely.
/// </summary>
public sealed class AppComposition : IAsyncDisposable
{
    private AppComposition(
        IHostTransport transport,
        RpcClient rpc,
        HostConnection host,
        RpcProjectService projects,
        RpcTaskService tasks,
        RpcSessionService sessions,
        RpcInteractionService interactions,
        RpcAuthModelService authModels,
        RpcGitService git,
        RpcWorktreeService worktrees,
        RpcPtyService pty,
        RpcFsService fs,
        RpcSettingsProviderService settingsProvider,
        RpcMcpService mcp,
        RpcSkillsService skills,
        RpcSubagentsService subagents,
        RpcProjectDataService projectData,
        RpcAttachmentService attachments,
        RpcUsageService usage,
        RpcTelemetryService telemetry,
        RpcAutomationOffPeakService automationOffPeak,
        RpcTaskNotificationFeed notifications,
        RpcRemoteService remote,
        RpcCommandsMentionsService commandsMentions,
        RpcSessionContextService sessionContext,
        RpcPluginsService plugins,
        HttpOfficialMarketplaceCatalogClient officialMarketplaceCatalog,
        RpcWorkspaceTrustService trust,
        RpcWorkflowsService workflows,
        RpcMemoryService memory,
        RpcSessionGoalService goals,
        RpcDiagnosticsService diagnostics,
        RpcSystemEditorsService systemEditors,
        RpcWorkspacePreferencesService workspacePreferences,
        LocalWebRemoteService localWebRemote,
        LocalPreviewStaticServer htmlPreviewServer,
        bool isMock)
    {
        Transport = transport;
        Rpc = rpc;
        Host = host;
        Projects = projects;
        Tasks = tasks;
        Sessions = sessions;
        Interactions = interactions;
        AuthModels = authModels;
        Git = git;
        Worktrees = worktrees;
        Pty = pty;
        Fs = fs;
        SettingsProvider = settingsProvider;
        Mcp = mcp;
        Skills = skills;
        Subagents = subagents;
        ProjectData = projectData;
        Attachments = attachments;
        Usage = usage;
        Telemetry = telemetry;
        AutomationOffPeak = automationOffPeak;
        Notifications = notifications;
        Remote = remote;
        CommandsMentions = commandsMentions;
        SessionContext = sessionContext;
        Plugins = plugins;
        OfficialMarketplaceCatalog = officialMarketplaceCatalog;
        Trust = trust;
        Workflows = workflows;
        Memory = memory;
        Goals = goals;
        Diagnostics = diagnostics;
        SystemEditors = systemEditors;
        WorkspacePreferences = workspacePreferences;
        LocalWebRemote = localWebRemote;
        HtmlPreviewServer = htmlPreviewServer;
        IsMock = isMock;
    }

    public IHostTransport Transport { get; }
    public RpcClient Rpc { get; }
    public HostConnection Host { get; }
    public RpcProjectService Projects { get; }
    public RpcTaskService Tasks { get; }
    public RpcSessionService Sessions { get; }
    public RpcInteractionService Interactions { get; }
    public RpcAuthModelService AuthModels { get; }
    public RpcGitService Git { get; }
    public RpcWorktreeService Worktrees { get; }
    public RpcPtyService Pty { get; }
    public RpcFsService Fs { get; }
    public RpcSettingsProviderService SettingsProvider { get; }
    public RpcMcpService Mcp { get; }
    public RpcSkillsService Skills { get; }
    public RpcSubagentsService Subagents { get; }
    public RpcProjectDataService ProjectData { get; }
    public RpcAttachmentService Attachments { get; }
    public RpcUsageService Usage { get; }
    public RpcTelemetryService Telemetry { get; }
    public RpcAutomationOffPeakService AutomationOffPeak { get; }
    public RpcTaskNotificationFeed Notifications { get; }
    public RpcRemoteService Remote { get; }
    public RpcCommandsMentionsService CommandsMentions { get; }
    public RpcSessionContextService SessionContext { get; }
    public RpcPluginsService Plugins { get; }
    public HttpOfficialMarketplaceCatalogClient OfficialMarketplaceCatalog { get; }
    public RpcWorkspaceTrustService Trust { get; }
    public RpcWorkflowsService Workflows { get; }
    public RpcMemoryService Memory { get; }
    public RpcSessionGoalService Goals { get; }
    public RpcDiagnosticsService Diagnostics { get; }
    public RpcSystemEditorsService SystemEditors { get; }
    public RpcWorkspacePreferencesService WorkspacePreferences { get; }
    public LocalWebRemoteService LocalWebRemote { get; }
    public LocalPreviewStaticServer HtmlPreviewServer { get; }
    public bool IsMock { get; }

    public static AppComposition Create(IRpcLogger logger)
    {
        ArgumentNullException.ThrowIfNull(logger);

        IHostTransport transport;
        bool isMock;

#if ZCODE_DEV_HARNESS
        var mode = Environment.GetEnvironmentVariable("ZCODE_MOCK");
        var replayPath = Environment.GetEnvironmentVariable("ZCODE_REPLAY");

        if (string.Equals(mode, "1", StringComparison.Ordinal) || string.Equals(mode, "true", StringComparison.OrdinalIgnoreCase))
        {
            logger.Log(RpcLogLevel.Info, "ZCODE_MOCK=1 → offline Mock host");
            transport = new MockHostTransport(MockHostOptions.FromEnvironment(), logger);
            isMock = true;
        }
        else if (!string.IsNullOrWhiteSpace(replayPath))
        {
            logger.Log(RpcLogLevel.Info, $"replaying NDJSON fixture {replayPath}");
            transport = ReplayHostTransport.FromFile(replayPath, new ReplayOptions { ReplayImmediately = true });
            isMock = true;
        }
        else
        {
            transport = InProcessHostFactory.CreateTransport(logger);
            isMock = false;
        }
#else
        // Production image: the mock/replay harness transports are not compiled in.
        transport = InProcessHostFactory.CreateTransport(logger);
        isMock = false;
#endif

        var rpc = new RpcClient(transport, logger);
        var host = new HostConnection(rpc, isMock, clientVersion: DomainProtocol.ProductVersion, logger: logger);

        return new AppComposition(
            transport,
            rpc,
            host,
            new RpcProjectService(rpc),
            new RpcTaskService(rpc),
            new RpcSessionService(rpc, logger),
            new RpcInteractionService(rpc, logger),
            new RpcAuthModelService(rpc),
            new RpcGitService(rpc),
            new RpcWorktreeService(rpc),
            new RpcPtyService(rpc, logger),
            new RpcFsService(rpc),
            new RpcSettingsProviderService(rpc),
            new RpcMcpService(rpc),
            new RpcSkillsService(rpc),
            new RpcSubagentsService(rpc),
            new RpcProjectDataService(rpc),
            new RpcAttachmentService(rpc),
            new RpcUsageService(rpc),
            new RpcTelemetryService(rpc, logger),
            new RpcAutomationOffPeakService(rpc),
            new RpcTaskNotificationFeed(rpc),
            new RpcRemoteService(rpc),
            new RpcCommandsMentionsService(rpc),
            new RpcSessionContextService(rpc),
            new RpcPluginsService(rpc),
            new HttpOfficialMarketplaceCatalogClient(),
            new RpcWorkspaceTrustService(rpc),
            new RpcWorkflowsService(rpc),
            new RpcMemoryService(rpc),
            new RpcSessionGoalService(rpc),
            new RpcDiagnosticsService(rpc),
            new RpcSystemEditorsService(rpc),
            new RpcWorkspacePreferencesService(rpc),
            new LocalWebRemoteService(logger: logger),
            new LocalPreviewStaticServer(logger),
            isMock);
    }

    public async ValueTask DisposeAsync()
    {
        Sessions.Dispose();
        Interactions.Dispose();
        Tasks.Dispose();
        Pty.Dispose();
        Fs.Dispose();
        Notifications.Dispose();
        Remote.Dispose();
        SessionContext.Dispose();
        Telemetry.Dispose();
        OfficialMarketplaceCatalog.Dispose();
        await LocalWebRemote.DisposeAsync().ConfigureAwait(false);
        await HtmlPreviewServer.DisposeAsync().ConfigureAwait(false);
        await Host.DisposeAsync().ConfigureAwait(false);
    }
}
