using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M6.3 context surfaces: `session.contextComposition`, `session.compact`, `session.plans`,
// `session.backgroundBashOutput`, `session.cancelBackgroundTask` and the
// `evt.session.contextComposition` payload. Shapes mirror crates/zcode-hostd/src/methods/session.rs
// (which forwards the agent's v4 schemas without inventing fields).

public sealed record SessionContextCompositionParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record ContextCompositionModelDto
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
    [JsonPropertyName("contextWindow")] public long? ContextWindow { get; init; }
}

public sealed record ContextCompositionItemDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("tokens")] public long Tokens { get; init; }
}

public sealed record ContextCompositionCategoryDto
{
    /// <summary>`system_prompt` | `meta_user_context` | `skills` | `tool_prompt` | … | `messages`.</summary>
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("tokens")] public long Tokens { get; init; }
    [JsonPropertyName("chars")] public long Chars { get; init; }
    [JsonPropertyName("items")] public ContextCompositionItemDto[]? Items { get; init; }
}

public sealed record ContextCompositionDto
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("revision")] public long Revision { get; init; }

    /// <summary>`request` (measured on a real model request) or `draft-preview`.</summary>
    [JsonPropertyName("phase")] public string Phase { get; init; } = "request";
    [JsonPropertyName("measuredAt")] public long MeasuredAt { get; init; }
    [JsonPropertyName("model")] public ContextCompositionModelDto? Model { get; init; }
    [JsonPropertyName("tokenMethod")] public string TokenMethod { get; init; } = "estimated";
    [JsonPropertyName("estimatedTokens")] public long EstimatedTokens { get; init; }
    [JsonPropertyName("providerInputTokens")] public long? ProviderInputTokens { get; init; }
    [JsonPropertyName("providerContextTokens")] public long? ProviderContextTokens { get; init; }
    [JsonPropertyName("freeTokens")] public long? FreeTokens { get; init; }
    [JsonPropertyName("categories")]
    public ContextCompositionCategoryDto[] Categories
    {
        get => _categories;
        init => _categories = value ?? [];
    }

    private readonly ContextCompositionCategoryDto[] _categories = [];
}

public sealed record SessionContextCompositionResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;

    /// <summary>Null until the agent measured one for this session.</summary>
    [JsonPropertyName("composition")] public ContextCompositionDto? Composition { get; init; }
}

public sealed record SessionCompactParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("instructions")] public string? Instructions { get; init; }
    [JsonPropertyName("expectedRevision")] public long? ExpectedRevision { get; init; }
}

public sealed record SessionCompactResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;

    /// <summary>`accepted` or `already_running`.</summary>
    [JsonPropertyName("state")] public string State { get; init; } = "accepted";
    [JsonPropertyName("alreadyRunning")] public bool AlreadyRunning { get; init; }
    [JsonPropertyName("inputId")] public string? InputId { get; init; }
    [JsonPropertyName("operationId")] public string? OperationId { get; init; }
    [JsonPropertyName("response")] public string? Response { get; init; }
}

public sealed record SessionPlansParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

/// <summary>One terminal ExitPlanMode tool call (a plan proposal).</summary>
public sealed record PlanProposalDto
{
    [JsonPropertyName("rowId")] public long RowId { get; init; }
    [JsonPropertyName("entityId")] public string? EntityId { get; init; }
    [JsonPropertyName("toolCallId")] public string? ToolCallId { get; init; }
    [JsonPropertyName("toolName")] public string? ToolName { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("inputText")] public string? InputText { get; init; }
    [JsonPropertyName("createdAt")] public System.Text.Json.JsonElement CreatedAt { get; init; }
}

/// <summary>One Todo item from the session's live plan state.</summary>
public sealed record PlanItemDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;

    /// <summary>`pending` | `inProgress` | `completed`.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "pending";
}

public sealed record PlanStateDto
{
    [JsonPropertyName("items")] public PlanItemDto[] Items { get; init; } = [];
    [JsonPropertyName("updatedAt")] public System.Text.Json.JsonElement UpdatedAt { get; init; }
}

public sealed record SessionPlansResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("plans")] public PlanProposalDto[] Plans { get; init; } = [];
    [JsonPropertyName("atSeq")] public long AtSeq { get; init; }
    [JsonPropertyName("atLogEpoch")] public string? AtLogEpoch { get; init; }

    /// <summary>Live Todo state (also the panel's primary content). Null when the session has none.</summary>
    [JsonPropertyName("plan")] public PlanStateDto? Plan { get; init; }
}

public sealed record SessionBackgroundBashOutputParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("workId")] public string? WorkId { get; init; }
}

/// <summary>One `snapshot.backgroundWorks` entry.</summary>
public sealed record BackgroundWorkDto
{
    [JsonPropertyName("workId")] public string WorkId { get; init; } = string.Empty;

    /// <summary>`bash` | `subagent` | `workflow`.</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "bash";
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;

    /// <summary>`running` | `resultPending` | `failed` | `cancelled`.</summary>
    [JsonPropertyName("status")] public string Status { get; init; } = "running";
    [JsonPropertyName("cancellable")] public bool? Cancellable { get; init; }
    [JsonPropertyName("blocked")] public bool? Blocked { get; init; }
    [JsonPropertyName("parked")] public bool? Parked { get; init; }
    [JsonPropertyName("childSessionId")] public string? ChildSessionId { get; init; }
    [JsonPropertyName("resultSummary")] public string? ResultSummary { get; init; }
    [JsonPropertyName("startedAt")] public System.Text.Json.JsonElement StartedAt { get; init; }
    [JsonPropertyName("endedAt")] public System.Text.Json.JsonElement EndedAt { get; init; }

    public bool IsRunning => string.Equals(Status, "running", StringComparison.Ordinal);
}

public sealed record SessionBackgroundBashOutputResult
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }

    /// <summary>`output` | `unavailable` | `unsupported` | `read_failed`; null for the work list.</summary>
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("workId")] public string? WorkId { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("output")] public string? Output { get; init; }
    [JsonPropertyName("truncated")] public bool? Truncated { get; init; }
    [JsonPropertyName("outputPath")] public string? OutputPath { get; init; }
    [JsonPropertyName("code")] public string? Code { get; init; }

    /// <summary>The matching `backgroundWorks` entry (list form: the whole list).</summary>
    [JsonPropertyName("work")] public BackgroundWorkDto? Work { get; init; }
    [JsonPropertyName("works")] public BackgroundWorkDto[] Works { get; init; } = [];

    public bool HasOutput => string.Equals(Kind, "output", StringComparison.Ordinal);
}

public sealed record SessionCancelBackgroundTaskParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = string.Empty;
}

public sealed record SessionCancelBackgroundTaskResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = string.Empty;
    [JsonPropertyName("cancelled")] public bool Cancelled { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }

    /// <summary>Which wire path served the cancel (`session/cancelBackgroundTask` or the v4 command).</summary>
    [JsonPropertyName("path")] public string? Path { get; init; }
}

/// <summary>`evt.session.contextComposition` — the agent measured a new composition.</summary>
public sealed record SessionContextCompositionEvent
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("revision")] public long Revision { get; init; }
}
