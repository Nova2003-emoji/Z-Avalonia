using ZCode.Services;
using ZCode.Services.ClientPlugins;
using ZCode.Services.WebRemote;

namespace ZCode.ViewModels.Shell;

/// <summary>
/// Required host/domain services needed to run the shell.
/// </summary>
public sealed record CoreHostServices(
    IHostConnection Host,
    IProjectService Projects,
    ITaskService Tasks,
    ISessionService Sessions,
    IInteractionService Interactions,
    IAuthModelService AuthModels);

/// <summary>
/// Optional workspace, sidebar, and session-tool services wired into <see cref="MainViewModel"/>.
/// </summary>
public sealed record WorkspaceFeatureServices(
    IGitService? Git = null,
    IWorktreeService? Worktrees = null,
    IPtyService? Pty = null,
    IFsService? Fs = null,
    IProjectDataService? ProjectData = null,
    IAttachmentService? Attachments = null,
    IAutomationOffPeakService? AutomationOffPeak = null,
    ITaskNotificationFeed? Notifications = null,
    ICommandsMentionsService? CommandsMentions = null,
    ISessionContextService? SessionContext = null,
    IWorkspaceTrustService? Trust = null,
    IWorkflowsService? Workflows = null,
    ISessionGoalService? Goals = null,
    ITelemetryService? Telemetry = null)
{
    public static WorkspaceFeatureServices Empty { get; } = new();
}

/// <summary>
/// Optional settings and management services wired into <see cref="ZCode.ViewModels.Settings.SettingsViewModel"/>.
/// </summary>
public sealed record SettingsFeatureServices(
    ISettingsProviderService? SettingsProvider = null,
    IMcpService? Mcp = null,
    ISkillsService? Skills = null,
    ISubagentsService? Subagents = null,
    IUsageService? Usage = null,
    IRemoteService? Remote = null,
    IPluginsService? Plugins = null,
    IOfficialMarketplaceCatalogClient? OfficialMarketplaceCatalog = null,
    IMemoryService? Memory = null,
    IDiagnosticsService? Diagnostics = null,
    ISystemEditorsService? SystemEditors = null,
    IWorkspacePreferencesService? WorkspacePreferences = null,
    ITelemetryService? Telemetry = null,
    ClientPluginRegistry? ClientPlugins = null,
    IDecisionModelClient? DecisionModelClient = null,
    IAutomationOffPeakService? AutomationOffPeak = null,
    LocalWebRemoteService? LocalWebRemote = null,
    Func<DateTimeOffset>? UtcNow = null)
{
    public static SettingsFeatureServices Empty { get; } = new();
}
