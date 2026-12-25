namespace ZCode.Domain.Rpc;

/// <summary>JSON-RPC standard codes plus ZCode domain codes (contract §4.8).</summary>
public static class RpcErrorCodes
{
    public const int ParseError = -32700;
    public const int InvalidRequest = -32600;
    public const int MethodNotFound = -32601;
    public const int InvalidParams = -32602;
    public const int InternalError = -32603;

    // Domain range -32000..-32099.
    public const int Unsupported = -32001;
    public const int AgentNotReady = -32010;
    public const int AgentExited = -32011;
    public const int SessionNotFound = -32030;
    public const int ProjectNotFound = -32031;
    public const int InteractionExpired = -32032;
    public const int PermissionDenied = -32040;
    public const int AuthRequired = -32041;
    public const int FrameTooLarge = -32060;
    public const int FlowOverrun = -32061;
}

/// <summary>Stable <c>error.data.code</c> values, safe to branch on in the UI.</summary>
public static class DomainErrorCodes
{
    public const string AgentStarting = "agent.starting";
    public const string AgentNotReady = "agent.not_ready";
    public const string AgentExited = "agent.exited";
    public const string AgentBusy = "agent.busy";

    public const string SessionNotFound = "session.not_found";
    public const string SessionArchived = "session.archived";
    public const string ProjectNotFound = "project.not_found";

    public const string InteractionExpired = "interaction.expired";
    public const string InteractionCancelled = "interaction.cancelled";
    public const string InteractionConflict = "interaction.conflict";

    public const string AuthRequired = "auth.required";
    public const string AuthFlowMissing = "auth.flow_missing";

    public const string FrameTooLarge = "frame.too_large";
    public const string MethodNotFound = "method.not_found";
    public const string ProtocolMismatch = "protocol.mismatch";
    public const string TransportClosed = "transport.closed";
    public const string Timeout = "client.timeout";
    public const string Cancelled = "client.cancelled";

    // git.* (-32040) / worktree.* (-32050) / pty.* (-32060) on the Rust side.
    public const string GitNotRepository = "git.not-repository";
    public const string GitFailed = "git.failed";
    public const string WorktreeInUse = "worktree-in-use";
    public const string WorktreeDirty = "worktree-dirty";
    public const string WorktreeNotManaged = "not-managed";
    public const string WorktreeGitFailed = "git-failed";
    public const string PtyNotFound = "pty.not-found";
    public const string PtyFailed = "pty.failed";

    // automation.* (-32140) / offpeak.* (-32150).
    public const string AutomationNotFound = "automation.not-found";
    public const string AutomationLimit = "automation.limit";
    public const string AutomationInvalidSchedule = "automation.invalid-schedule";
    public const string AutomationInvalidDelay = "automation.invalid-delay";
    public const string AutomationAgentUnavailable = "automation.agent-unavailable";
    public const string OffPeakNotFound = "offpeak.not-found";
    public const string OffPeakNotEditable = "offpeak.not-editable";
    public const string OffPeakInvalidState = "offpeak.invalid-state";
    public const string OffPeakInvalidModelSelection = "offpeak.invalid-model-selection";
}
