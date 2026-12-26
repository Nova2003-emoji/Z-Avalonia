using ZCode.Host.Agent;
using ZCode.Host.Handlers;
using ZCode.Host.Security;
using ZCode.Host.Storage;
using ZCode.Host.SystemIo;
using ZCode.Rpc;

namespace ZCode.Host.Host;

/// <summary>
/// Full in-process host runtime holding Phase 1–5 stores, agent supervisor, V4 protocol translator,
/// automation scheduler, Git/Worktree/FS/Watcher/PTY/Remote engines, and registered Domain RPC v1 handlers.
/// </summary>
public sealed class InProcessHostRuntime : IAsyncDisposable
{
    private readonly AutomationHandlers _automationHandlers;

    public InProcessHostRuntime(
        ZCodePaths paths,
        HostEventBus eventBus,
        InProcessHostDispatcher dispatcher,
        HostDatabase database,
        ProjectIconStore projectIcons,
        TaskGroupStore taskGroups,
        SettingsStore settings,
        WorkspaceResolver workspace,
        NotificationHandlers notifications,
        CredentialStore credentials,
        OAuthClient oauth,
        ProviderConfigStore providers,
        AgentSupervisor agentSupervisor,
        V4ProtocolTranslator protocolTranslator,
        UsageDetailStore usage,
        McpConfigStore mcp,
        MemoryStore memory,
        SkillsStore skills,
        SubagentsStore subagents,
        AutomationStore automations,
        OffPeakStore offPeak,
        AutomationHandlers automationHandlers,
        GitEngine git,
        WorktreeEngine worktree,
        FileSystemEngine fileSystem,
        FileWatcherService fileWatcher,
        PtyManager pty,
        RemoteSshService remote)
    {
        Paths = paths;
        EventBus = eventBus;
        Dispatcher = dispatcher;
        Database = database;
        ProjectIcons = projectIcons;
        TaskGroups = taskGroups;
        Settings = settings;
        Workspace = workspace;
        Notifications = notifications;
        Credentials = credentials;
        OAuth = oauth;
        Providers = providers;
        AgentSupervisor = agentSupervisor;
        ProtocolTranslator = protocolTranslator;
        Usage = usage;
        Mcp = mcp;
        Memory = memory;
        Skills = skills;
        Subagents = subagents;
        Automations = automations;
        OffPeak = offPeak;
        _automationHandlers = automationHandlers;
        Git = git;
        Worktree = worktree;
        FileSystem = fileSystem;
        FileWatcher = fileWatcher;
        Pty = pty;
        Remote = remote;
    }

    public ZCodePaths Paths { get; }
    public HostEventBus EventBus { get; }
    public InProcessHostDispatcher Dispatcher { get; }
    public HostDatabase Database { get; }
    public ProjectIconStore ProjectIcons { get; }
    public TaskGroupStore TaskGroups { get; }
    public SettingsStore Settings { get; }
    public WorkspaceResolver Workspace { get; }
    public NotificationHandlers Notifications { get; }
    public CredentialStore Credentials { get; }
    public OAuthClient OAuth { get; }
    public ProviderConfigStore Providers { get; }
    public AgentSupervisor AgentSupervisor { get; }
    public V4ProtocolTranslator ProtocolTranslator { get; }
    public UsageDetailStore Usage { get; }
    public McpConfigStore Mcp { get; }
    public MemoryStore Memory { get; }
    public SkillsStore Skills { get; }
    public SubagentsStore Subagents { get; }
    public AutomationStore Automations { get; }
    public OffPeakStore OffPeak { get; }
    public GitEngine Git { get; }
    public WorktreeEngine Worktree { get; }
    public FileSystemEngine FileSystem { get; }
    public FileWatcherService FileWatcher { get; }
    public PtyManager Pty { get; }
    public RemoteSshService Remote { get; }

    public async ValueTask DisposeAsync()
    {
        await FileWatcher.DisposeAsync().ConfigureAwait(false);
        await Pty.DisposeAsync().ConfigureAwait(false);
        await Remote.DisposeAsync().ConfigureAwait(false);
        await _automationHandlers.DisposeAsync().ConfigureAwait(false);
        await AgentSupervisor.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Builds an in-process or hybrid <see cref="IHostTransport"/> with Phase 1–4 handlers
/// wired according to <c>ZCODE_INPROC_DOMAINS</c>.
/// </summary>
public static class InProcessHostFactory
{
    public static InProcessHostRuntime CreateRuntime(
        ZCodePaths? paths = null,
        InProcessDomainFilter? filter = null,
        string? launchWorkspace = null,
        string? epoch = null,
        HttpClient? httpClient = null,
        IAgentFactory? agentFactory = null,
        AgentSupervisorOptions? supervisorOptions = null,
        bool enableAutomationScheduler = false)
    {
        var resolvedPaths = paths ?? new ZCodePaths();
        var eventBus = new HostEventBus(epoch);
        var dispatcher = new InProcessHostDispatcher(eventBus, filter ?? InProcessDomainFilter.All);

        var db = new HostDatabase(resolvedPaths);
        var icons = new ProjectIconStore(resolvedPaths);
        var taskGroups = new TaskGroupStore(db);
        var settings = new SettingsStore(resolvedPaths);
        var workspace = new WorkspaceResolver(db, launchWorkspace);
        var credentials = CredentialStore.Resolve(resolvedPaths);
        var oauth = new OAuthClient(credentials, httpClient);
        var providers = new ProviderConfigStore(resolvedPaths, credentials, httpClient);

        var notificationHandlers = new NotificationHandlers(eventBus);
        var effectiveAgentFactory = agentFactory ?? new ProcessAgentFactory(resolvedPaths, credentials);
        var supervisor = new AgentSupervisor(effectiveAgentFactory, eventBus, supervisorOptions);
        var translator = new V4ProtocolTranslator(supervisor, eventBus, notificationHandlers);
        supervisor.OnAgentStartedAsync = translator.OnAgentStartedAsync;
        dispatcher.AgentStatusProvider = supervisor.GetStatus;

        // Phase 1 & 2
        new ProjectHandlers(db, icons, taskGroups, workspace, eventBus, resolvedPaths, supervisor).RegisterAll(dispatcher);
        new SettingHandlers(settings).RegisterAll(dispatcher);
        notificationHandlers.RegisterAll(dispatcher);
        new SystemHandlers().RegisterAll(dispatcher);
        new DiagnosticsHandlers(resolvedPaths, settings, eventBus).RegisterAll(dispatcher);
        new ProviderHandlers(providers, supervisor, workspace).RegisterAll(dispatcher);
        new AuthHandlers(oauth).RegisterAll(dispatcher);

        // Phase 3
        var modelHandlers = new ModelHandlers(supervisor, translator, providers, workspace);
        modelHandlers.RegisterAll(dispatcher);
        new SessionHandlers(supervisor, translator, modelHandlers, db, workspace, eventBus).RegisterAll(dispatcher);
        new WorkspaceHandlers(supervisor, workspace).RegisterAll(dispatcher);
        new TrustHandlers(supervisor, translator, workspace).RegisterAll(dispatcher);
        new ComposerAttachmentGoalHandlers(supervisor, translator, workspace).RegisterAll(dispatcher);

        // Phase 4
        var usageStore = new UsageDetailStore(resolvedPaths);
        var mcpStore = new McpConfigStore(resolvedPaths);
        var memoryStore = new MemoryStore(resolvedPaths);
        var skillsStore = new SkillsStore(resolvedPaths);
        var subagentsStore = new SubagentsStore(resolvedPaths);
        var automationStore = new AutomationStore(db);
        var offPeakStore = new OffPeakStore(db);

        new UsageHandlers(usageStore, supervisor, workspace).RegisterAll(dispatcher);
        new McpHandlers(mcpStore, db, workspace).RegisterAll(dispatcher);
        new MemoryHandlers(memoryStore, workspace).RegisterAll(dispatcher);
        new SkillsHandlers(skillsStore, workspace).RegisterAll(dispatcher);
        new SubagentsHandlers(subagentsStore, workspace).RegisterAll(dispatcher);
        new PluginsHandlers(supervisor, workspace).RegisterAll(dispatcher);
        new WorkflowsHandlers(supervisor, workspace).RegisterAll(dispatcher);
        var automationHandlers = new AutomationHandlers(
            automationStore, supervisor, modelHandlers, workspace, eventBus, notificationHandlers, enableAutomationScheduler);
        automationHandlers.RegisterAll(dispatcher);
        new OffPeakHandlers(offPeakStore, eventBus).RegisterAll(dispatcher);

        // Phase 5
        var gitEngine = new GitEngine();
        var worktreeEngine = new WorktreeEngine(resolvedPaths, gitEngine);
        var fsEngine = new FileSystemEngine();
        var fileWatcher = new FileWatcherService(eventBus);
        var ptyManager = new PtyManager(eventBus);
        var remoteSsh = new RemoteSshService(resolvedPaths, eventBus);

        new GitHandlers(gitEngine, supervisor, modelHandlers, workspace).RegisterAll(dispatcher);
        new WorktreeHandlers(worktreeEngine, workspace, ptyManager.HasTerminalUnderPath).RegisterAll(dispatcher);
        new FsHandlers(fsEngine, fileWatcher, workspace).RegisterAll(dispatcher);
        new PtyHandlers(ptyManager, workspace).RegisterAll(dispatcher);
        new RemoteHandlers(remoteSsh).RegisterAll(dispatcher);

        return new InProcessHostRuntime(
            resolvedPaths, eventBus, dispatcher, db, icons, taskGroups, settings, workspace,
            notificationHandlers, credentials, oauth, providers, supervisor, translator,
            usageStore, mcpStore, memoryStore, skillsStore, subagentsStore, automationStore, offPeakStore,
            automationHandlers, gitEngine, worktreeEngine, fsEngine, fileWatcher, ptyManager, remoteSsh);
    }

    /// <summary>
    /// Creates a pure in-process <see cref="IHostTransport"/> backed by <see cref="InProcessHostRuntime"/>,
    /// with no external <c>zcode-hostd</c> process.
    /// </summary>
    public static IHostTransport CreateTransport(
        IRpcLogger logger,
        bool enableAutomationScheduler = true,
        Action<InProcessHostDispatcher, HostEventBus>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(logger);
        var runtime = CreateRuntime(filter: InProcessDomainFilter.All, enableAutomationScheduler: enableAutomationScheduler);
        configure?.Invoke(runtime.Dispatcher, runtime.EventBus);
        logger.Log(RpcLogLevel.Info, "in-process pure .NET host initialized (ZCode.Host)");
        return new InProcessHostTransport(runtime.Dispatcher, runtime.EventBus, ownedRuntime: runtime);
    }

    /// <summary>
    /// Wraps <paramref name="fallback"/> in a <see cref="HybridHostTransport"/> when
    /// <c>ZCODE_INPROC_DOMAINS</c> enables one or more domains; returns <paramref name="fallback"/>
    /// unchanged when disabled.
    /// </summary>
    public static IHostTransport WrapIfEnabled(
        IHostTransport fallback,
        IRpcLogger logger,
        Action<InProcessHostDispatcher, HostEventBus>? configure = null)
    {
        var filter = InProcessDomainFilter.FromEnvironment();
        if (filter.IsEmpty)
            return fallback;

        var runtime = CreateRuntime(filter: filter, enableAutomationScheduler: true);
        configure?.Invoke(runtime.Dispatcher, runtime.EventBus);
        logger.Log(
            RpcLogLevel.Info,
            $"ZCODE_INPROC_DOMAINS enabled ({(filter.IsAll ? "all" : Environment.GetEnvironmentVariable("ZCODE_INPROC_DOMAINS"))}) → HybridHostTransport");
        return new HybridHostTransport(runtime.Dispatcher, runtime.EventBus, fallback, logger);
    }
}
