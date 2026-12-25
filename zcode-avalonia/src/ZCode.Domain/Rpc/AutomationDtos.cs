using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M6.1: automations, off-peak tasks and desktop task notifications. Shapes mirror
// `zcode_core::automation` / `zcode_core::offpeak` rows as projected by `zcode-hostd`
// (crates/zcode-hostd/src/methods/automation.rs and offpeak.rs).

/// <summary>One cron automation from the desktop task index.</summary>
public sealed record AutomationDto
{
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("cronExpr")] public string CronExpr { get; init; } = string.Empty;
    [JsonPropertyName("prompt")] public string Prompt { get; init; } = string.Empty;
    [JsonPropertyName("workspaceKey")] public string WorkspaceKey { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; init; } = string.Empty;
    [JsonPropertyName("workspaceIdentity")] public string? WorkspaceIdentity { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("targetTaskId")] public string? TargetTaskId { get; init; }

    /// <summary>"build" | "edit" | "plan" | "guarded" | "yolo".</summary>
    [JsonPropertyName("mode")] public string? Mode { get; init; }

    [JsonPropertyName("modelSelection")] public ModelSelectionDto? ModelSelection { get; init; }
    [JsonPropertyName("scheduleRule")] public JsonElement? ScheduleRule { get; init; }
    [JsonPropertyName("additionalDirectories")] public JsonElement? AdditionalDirectories { get; init; }

    [JsonPropertyName("recurring")] public bool Recurring { get; init; } = true;
    [JsonPropertyName("maxRuns")] public long? MaxRuns { get; init; }
    [JsonPropertyName("endAt")] public long? EndAt { get; init; }
    [JsonPropertyName("runCount")] public long RunCount { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }

    /// <summary>"active" | "paused" | "completed".</summary>
    [JsonPropertyName("lifecycleStatus")] public string LifecycleStatus { get; init; } = "active";

    [JsonPropertyName("nextRunAt")] public long? NextRunAt { get; init; }
    [JsonPropertyName("lastRunAt")] public long? LastRunAt { get; init; }

    /// <summary>"idle" | "claimed" | "failed" | "interrupted".</summary>
    [JsonPropertyName("dispatchStatus")] public string DispatchStatus { get; init; } = "idle";

    [JsonPropertyName("lastError")] public string? LastError { get; init; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
}

public sealed record AutomationListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record AutomationListResult
{
    [JsonPropertyName("automations")] public AutomationDto[] Automations { get; init; } = [];
}

/// <summary>Create/update body. Null fields are omitted (create keeps hostd defaults).</summary>
public sealed record AutomationSaveParams
{
    [JsonPropertyName("automationId")] public string? AutomationId { get; init; }
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("prompt")] public string Prompt { get; init; } = string.Empty;
    [JsonPropertyName("cronExpr")] public string? CronExpr { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("modelSelection")] public ModelSelectionDto? ModelSelection { get; init; }
    [JsonPropertyName("recurring")] public bool? Recurring { get; init; }
    [JsonPropertyName("relativeDelayMinutes")] public long? RelativeDelayMinutes { get; init; }
    [JsonPropertyName("maxRuns")] public long? MaxRuns { get; init; }
    [JsonPropertyName("endAt")] public long? EndAt { get; init; }
}

/// <summary>The agent's model selection (`model.select` shape) for a run or an off-peak edit.</summary>
public sealed record ModelSelectionDto
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("options")] public JsonElement? Options { get; init; }
}

public sealed record AutomationResult
{
    [JsonPropertyName("automation")] public AutomationDto Automation { get; init; } = new();
}

public sealed record AutomationIdParams
{
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
}

public sealed record AutomationDeleteParams
{
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record AutomationDeleteResult
{
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
    [JsonPropertyName("deleted")] public bool Deleted { get; init; }
}

public sealed record AutomationRunNowResult
{
    /// <summary>"queued" | "duplicate".</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = string.Empty;

    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
    [JsonPropertyName("runId")] public string? RunId { get; init; }
}

public sealed record AutomationRunDto
{
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
    [JsonPropertyName("workspaceKey")] public string WorkspaceKey { get; init; } = string.Empty;
    [JsonPropertyName("scheduledAt")] public long? ScheduledAt { get; init; }

    /// <summary>"schedule" | "manual".</summary>
    [JsonPropertyName("trigger")] public string Trigger { get; init; } = "schedule";

    [JsonPropertyName("modelSelection")] public ModelSelectionDto? ModelSelection { get; init; }
    [JsonPropertyName("dispatchStatus")] public string DispatchStatus { get; init; } = "claimed";
    [JsonPropertyName("outcome")] public string? Outcome { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("error")] public string? Error { get; init; }
    [JsonPropertyName("attempts")] public long Attempts { get; init; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
}

public sealed record AutomationRunsParams
{
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
}

public sealed record AutomationRunsResult
{
    [JsonPropertyName("automationId")] public string AutomationId { get; init; } = string.Empty;
    [JsonPropertyName("runs")] public AutomationRunDto[] Runs { get; init; } = [];
}

public sealed record AutomationDeleteRunParams
{
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
}

public sealed record AutomationDeleteRunResult
{
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("deleted")] public bool Deleted { get; init; }
}

/// <summary>A local off-peak task row.</summary>
public sealed record OffPeakTaskDto
{
    [JsonPropertyName("offPeakTaskId")] public string OffPeakTaskId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("prompt")] public string Prompt { get; init; } = string.Empty;
    [JsonPropertyName("permissionMode")] public string PermissionMode { get; init; } = "default";
    [JsonPropertyName("workspaceKey")] public string WorkspaceKey { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; init; } = string.Empty;

    /// <summary>"queued" | "paused" | "running" | "completed" | "failed" | "cancelled".</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = string.Empty;

    [JsonPropertyName("queuedAt")] public long QueuedAt { get; init; }
    [JsonPropertyName("schedulable")] public bool Schedulable { get; init; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("sessionTitle")] public string? SessionTitle { get; init; }
    [JsonPropertyName("targetTaskId")] public string? TargetTaskId { get; init; }
    [JsonPropertyName("modelSelection")] public ModelSelectionDto? ModelSelection { get; init; }
    [JsonPropertyName("failureReason")] public string? FailureReason { get; init; }
    [JsonPropertyName("startedAt")] public long? StartedAt { get; init; }
    [JsonPropertyName("endedAt")] public long? EndedAt { get; init; }
    [JsonPropertyName("queuePosition")] public long? QueuePosition { get; init; }
}

/// <summary>Honest capability report: no fake ticket issuance or quota.</summary>
public sealed record OffPeakSupportDto
{
    [JsonPropertyName("supported")] public bool Supported { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("ticketService")] public bool TicketService { get; init; }
    [JsonPropertyName("localCapabilities")] public string[] LocalCapabilities { get; init; } = [];
}

public sealed record OffPeakListResult
{
    [JsonPropertyName("tasks")] public OffPeakTaskDto[] Tasks { get; init; } = [];
    [JsonPropertyName("support")] public OffPeakSupportDto Support { get; init; } = new();
}

public sealed record OffPeakUpdateParams
{
    [JsonPropertyName("offPeakTaskId")] public string OffPeakTaskId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("prompt")] public string? Prompt { get; init; }
    [JsonPropertyName("permissionMode")] public string? PermissionMode { get; init; }
    [JsonPropertyName("modelSelection")] public ModelSelectionDto? ModelSelection { get; init; }
}

public sealed record OffPeakTaskParams
{
    [JsonPropertyName("offPeakTaskId")] public string OffPeakTaskId { get; init; } = string.Empty;
}

public sealed record OffPeakTaskResult
{
    [JsonPropertyName("task")] public OffPeakTaskDto? Task { get; init; }
}

public sealed record OffPeakDeleteResult
{
    [JsonPropertyName("offPeakTaskId")] public string OffPeakTaskId { get; init; } = string.Empty;
    [JsonPropertyName("deleted")] public bool Deleted { get; init; }
}

/// <summary>`notification.focus`: which session the UI shows and whether its window is active.</summary>
public sealed record NotificationFocusParams
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("focused")] public bool Focused { get; init; } = true;
}

public sealed record NotificationFocusResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("focused")] public bool Focused { get; init; } = true;
}

/// <summary>`evt.notification.task` payload.</summary>
public sealed record TaskNotificationDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;

    /// <summary>"turn_completed" | "permission_required" | "ask_user" | "automation_completed".</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;

    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("body")] public string Body { get; init; } = string.Empty;
    [JsonPropertyName("taskId")] public string? TaskId { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}
