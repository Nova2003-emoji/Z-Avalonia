using System.Reflection;

namespace ZCode.Domain.Rpc;

/// <summary>
/// Domain RPC v1 wire constants (see docs/RPC-ALIGNMENT.md).
/// Kept in Domain so both the client and host reference one source.
/// </summary>
public static class DomainProtocol
{
    /// <summary>Value sent in <c>host.hello.params.protocol</c>.</summary>
    public const string Name = "zcode.domain/1";

    /// <summary>Product version derived from build metadata (separate from wire protocol).</summary>
    public static string ProductVersion { get; } = ResolveProductVersion();

    private static string ResolveProductVersion()
    {
        var asm = typeof(DomainProtocol).Assembly;
        var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            var plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "0.1.3";
    }

    /// <summary>Wire version of the event envelope (<c>params.v</c>).</summary>
    public const int EventVersion = 1;

    /// <summary>1 MiB, same as the official <c>maxFrameBytes</c>.</summary>
    public const int MaxFrameBytes = 1024 * 1024;

    public const int DefaultPtyChunkBytes = 16 * 1024;
    public const int DefaultEventBuffer = 4096;

    /// <summary>
    /// Canonical Domain RPC v1 method names. Single source of truth: `crates/zcode-rpc/src/lib.rs`
    /// (<c>zcode_rpc::methods</c>); this table mirrors it 1:1 and the protocol tests assert that
    /// the client never sends a name the Rust side does not know.
    /// </summary>
    public static class Methods
    {
        // host.* — was rpc.* in the Phase 2 draft.
        public const string Hello = "host.hello";
        public const string Ping = "host.ping";
        public const string Shutdown = "host.shutdown";
        public const string Metrics = "host.metrics";

        public const string AppInfo = "app.info";

        public const string ProjectList = "project.list";
        public const string ProjectCreate = "project.create";
        public const string ProjectUpdate = "project.update";
        public const string ProjectTree = "project.tree";
        public const string ProjectDelete = "project.delete";
        public const string ProjectMeasure = "project.measure";
        public const string ProjectListDeleted = "project.listDeleted";
        public const string ProjectRestore = "project.restore";
        public const string ProjectPurgeData = "project.purgeData";

        public const string TaskList = "task.list";
        public const string TaskArchive = "task.archive";
        public const string TaskDelete = "task.delete";
        public const string TaskGroupList = "task.group.list";
        public const string TaskGroupSave = "task.group.save";
        public const string TaskGroupMove = "task.group.move";
        public const string TaskGroupUngroup = "task.group.ungroup";
        public const string TaskGroupReorder = "task.group.reorder";
        public const string TaskGroupDelete = "task.group.delete";
        public const string TaskGroupAdmit = "task.group.admit";

        public const string SessionCreate = "session.create";
        public const string SessionList = "session.list";
        public const string SessionSend = "session.send";
        public const string SessionInterrupt = "session.interrupt";
        public const string SessionSet = "session.set";
        public const string SessionSubscribe = "session.subscribe";
        public const string SessionUnsubscribe = "session.unsubscribe";
        public const string SessionRowsRange = "session.rowsRange";
        public const string SessionClose = "session.close";
        public const string SessionResync = "session.resync";

        public const string InteractionResolve = "interaction.resolve";
        public const string InteractionCancel = "interaction.cancel";

        public const string ModelList = "model.list";
        public const string ModelView = "model.view";
        public const string ModelSelect = "model.select";

        public const string AuthStatus = "auth.status";
        public const string AuthStart = "auth.start";
        public const string AuthPoll = "auth.poll";
        public const string AuthCancel = "auth.cancel";
        public const string AuthLogout = "auth.logout";
        public const string AuthCallback = "auth.callback";

        public const string GitStatus = "git.status";
        public const string GitChanges = "git.changes";
        public const string GitDiff = "git.diff";
        public const string GitStage = "git.stage";
        public const string GitUnstage = "git.unstage";
        public const string GitDiscard = "git.discard";
        public const string GitCommit = "git.commit";
        public const string GitBranches = "git.branches";
        public const string GitGenerateCommitMessage = "git.generateCommitMessage";

        public const string WorktreeList = "worktree.list";
        public const string WorktreeCreate = "worktree.create";
        public const string WorktreeRemove = "worktree.remove";

        public const string PtyOpen = "pty.open";
        public const string PtyWrite = "pty.write";
        public const string PtyResize = "pty.resize";
        public const string PtyClose = "pty.close";

        public const string FsList = "fs.list";
        public const string FsRead = "fs.read";
        public const string FsWrite = "fs.write";
        public const string FsSearch = "fs.search";
        public const string FsWatch = "fs.watch";
        public const string FsUnwatch = "fs.unwatch";

        public const string SettingGet = "setting.get";
        public const string SettingUpdate = "setting.update";
        public const string SettingGetUserInstructions = "setting.getUserInstructions";
        public const string SettingSaveUserInstructions = "setting.saveUserInstructions";

        public const string ProviderList = "provider.list";
        public const string ProviderSave = "provider.save";
        public const string ProviderDelete = "provider.delete";
        public const string ProviderSetEnabled = "provider.setEnabled";
        public const string ProviderTestConnectivity = "provider.testConnectivity";

        public const string McpList = "mcp.list";
        public const string McpSave = "mcp.save";
        public const string McpDelete = "mcp.delete";
        public const string McpSetEnabled = "mcp.setEnabled";

        public const string SkillsList = "skills.list";
        public const string SkillsRead = "skills.read";
        public const string SkillsSave = "skills.save";
        public const string SkillsDelete = "skills.delete";
        public const string SkillsSetEnabled = "skills.setEnabled";

        public const string SubagentsList = "subagents.list";
        public const string SubagentsSave = "subagents.save";
        public const string SubagentsDelete = "subagents.delete";
        public const string SubagentsSetEnabled = "subagents.setEnabled";
        public const string SubagentsSetBuiltInModelOverride = "subagents.setBuiltInModelOverride";

        public const string AttachmentUpload = "attachment.upload";
        public const string AttachmentRead = "attachment.read";
        public const string AttachmentStat = "attachment.stat";

        public const string SessionFileChanges = "session.fileChanges";
        public const string SessionRewindPreview = "session.rewindPreview";
        public const string SessionRewind = "session.rewind";
        public const string SessionFork = "session.fork";

        public const string UsageStats = "usage.stats";

        /// <summary>Official Coding Plan quota (BigModel / Z.AI) for the signed-in OAuth user.</summary>
        public const string UsageCodingPlanQuota = "usage.codingPlanQuota";
        // M7.0b: local telemetry, usage detail/export, provider model discovery, project icons.
        public const string SessionTurnMetrics = "session.turnMetrics";
        public const string UsageDetail = "usage.detail";
        public const string UsageExport = "usage.export";
        public const string ProviderListModels = "provider.listModels";
        public const string ProviderResolveModelConfig = "provider.resolveModelConfig";
        public const string ProviderRefreshModelsCatalog = "provider.refreshModelsCatalog";
        public const string ProjectSetIcon = "project.setIcon";
        public const string ProjectGetIcons = "project.getIcons";

        // M6.1: automation / off-peak management + notification focus.
        public const string AutomationList = "automation.list";
        public const string AutomationCreate = "automation.create";
        public const string AutomationUpdate = "automation.update";
        public const string AutomationDelete = "automation.delete";
        public const string AutomationPause = "automation.pause";
        public const string AutomationResume = "automation.resume";
        public const string AutomationRestart = "automation.restart";
        public const string AutomationRunNow = "automation.runNow";
        public const string AutomationRuns = "automation.runs";
        public const string AutomationDeleteRun = "automation.deleteRun";

        public const string OffPeakList = "offpeak.list";
        public const string OffPeakUpdate = "offpeak.update";
        public const string OffPeakPause = "offpeak.pause";
        public const string OffPeakResume = "offpeak.resume";
        public const string OffPeakDelete = "offpeak.delete";
        public const string OffPeakSupport = "offpeak.support";

        public const string NotificationFocus = "notification.focus";

        // M6.2 remote SSH workspaces.
        public const string RemoteListHosts = "remote.listHosts";
        public const string RemoteSaveHost = "remote.saveHost";
        public const string RemoteRemoveHost = "remote.removeHost";
        public const string RemoteConnect = "remote.connect";
        public const string RemoteDisconnect = "remote.disconnect";
        public const string RemoteStatus = "remote.status";
        public const string RemoteReadDirectory = "remote.readDirectory";
        public const string RemoteAddProject = "remote.addProject";
        public const string RemoteRemoveProject = "remote.removeProject";
        public const string RemoteSetAutoReconnect = "remote.setAutoReconnect";

        // M6.4 dynamic workflows + workspace policy.
        public const string WorkflowsList = "workflows.list";
        public const string WorkflowsGet = "workflows.get";
        public const string WorkflowsSave = "workflows.save";
        public const string WorkflowsDelete = "workflows.delete";
        public const string WorkflowsMove = "workflows.move";
        public const string WorkflowsUpdateMeta = "workflows.updateMeta";
        public const string WorkflowsRuns = "workflows.runs";
        public const string WorkflowsForRun = "workflows.forRun";

        public const string SessionWorkflowRuns = "session.workflowRuns";
        public const string SessionWorkflowRunEvents = "session.workflowRunEvents";
        public const string SessionWorkflowRunArtifacts = "session.workflowRunArtifacts";
        public const string SessionWorkflowRunArtifactRead = "session.workflowRunArtifactRead";
        public const string SessionWorkflowRunNodeResult = "session.workflowRunNodeResult";

        public const string WorkspaceUpdateDynamicWorkflowPolicy = "workspace.updateDynamicWorkflowPolicy";
        public const string WorkspaceUpdatePreferences = "workspace.updatePreferences";

        // M6.4 local memory, goal and input prediction.
        public const string MemoryList = "memory.list";
        public const string MemoryRead = "memory.read";
        public const string MemorySave = "memory.save";
        public const string MemoryDelete = "memory.delete";
        public const string MemoryClear = "memory.clear";

        public const string SessionGoal = "session.goal";
        public const string SessionInputPrediction = "session.inputPrediction";

        // M6.4 system integration and diagnostics.
        public const string SystemEditors = "system.editors";
        public const string SystemOpenInEditor = "system.openInEditor";
        public const string SystemOpenInFileManager = "system.openInFileManager";

        public const string DiagnosticsCrashes = "diagnostics.crashes";
        public const string DiagnosticsExportLogs = "diagnostics.exportLogs";

        // M6.3 composer / context / plans / background bash.
        public const string CommandsQuery = "commands.query";
        public const string MentionsQuery = "mentions.query";
        public const string SessionContextComposition = "session.contextComposition";
        public const string SessionCompact = "session.compact";
        public const string SessionPlans = "session.plans";
        public const string SessionBackgroundBashOutput = "session.backgroundBashOutput";
        public const string SessionCancelBackgroundTask = "session.cancelBackgroundTask";

        // M6.3 L1 plugin management (CLI-level; no WebView surfaces).
        public const string PluginsList = "plugins.list";
        public const string PluginsOverview = "plugins.overview";
        public const string PluginsDescribe = "plugins.describe";
        public const string PluginsInstall = "plugins.install";
        public const string PluginsUninstall = "plugins.uninstall";
        public const string PluginsUpdate = "plugins.update";
        public const string PluginsSetEnabled = "plugins.setEnabled";
        public const string PluginsConfigure = "plugins.configure";
        public const string PluginsResetConfig = "plugins.resetConfig";
        public const string PluginsValidate = "plugins.validate";
        public const string PluginsRestoreBuiltin = "plugins.restoreBuiltin";
        public const string PluginsCancelOperation = "plugins.cancelOperation";
        public const string PluginsReferenceCatalog = "plugins.referenceCatalog";
        public const string PluginsMarketplaceAdd = "plugins.marketplace.add";
        public const string PluginsMarketplaceRemove = "plugins.marketplace.remove";
        public const string PluginsMarketplaceUpdate = "plugins.marketplace.update";
        public const string PluginsWorkspaceTrust = "plugins.workspaceTrust";

        // M6.3 workspace trust review.
        public const string WorkspaceHooksTrustGrant = "workspace.hooksTrustGrant";
        public const string WorkspaceMcpTrust = "workspace.mcpTrust";
    }

    public static class Events
    {
        public const string Prefix = "evt.";
        public const string All = "evt.*";

        public const string AgentStatus = "evt.agent.status";
        public const string SessionFrame = "evt.session.frame";
        public const string SessionIndex = "evt.session.index";
        public const string SessionTitle = "evt.session.title";
        public const string InteractionRequested = "evt.interaction.requested";
        public const string InteractionResolved = "evt.interaction.resolved";
        public const string TaskIndex = "evt.task.index";
        public const string PtyData = "evt.pty.data";
        public const string PtyExit = "evt.pty.exit";
        public const string FsChanged = "evt.fs.changed";
        public const string HostShutdown = "evt.host.shutdown";

        // M6.1
        public const string AutomationUpdated = "evt.automation.updated";
        public const string OffPeakUpdated = "evt.offpeak.updated";
        public const string NotificationTask = "evt.notification.task";

        // M6.2
        public const string RemoteStatus = "evt.remote.status";
        public const string RemoteClosed = "evt.remote.closed";

        // M6.3
        public const string SessionContextComposition = "evt.session.contextComposition";

        // M7.0b live turn telemetry (~500 ms throttle + one final snapshot).
        public const string SessionTurnMetrics = "evt.session.turnMetrics";

        // Stream recovery: the agent is retrying the model stream (attempt/maxRetries).
        public const string SessionStreamRecovery = "evt.session.streamRecovery";
    }

    public static class Capabilities
    {
        public const string SessionFrames = "session.frames.v3";
        public const string PtyBinary = "pty.binary.v1";
        public const string GitWorktree = "git.worktree";
        public const string MemoryMetrics = "memory.metrics";
        public const string InteractionResolve = "interaction.resolve.v1";
        public const string PtyOpen = "pty.open";
        public const string GitStatus = "git.status";
    }
}
