using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M6.4: dynamic workflows, local memory, session goal / input prediction, system launch and
// diagnostics. Response shapes that the agent owns (workflow scripts, run events, artifact data)
// stay `JsonElement` so a future agent field cannot break the client contract.

// ── Dynamic workflows ────────────────────────────────────────────────────────────────────────

public sealed record WorkflowsListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record WorkflowNameParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record WorkflowMetaDto
{
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("whenToUse")] public string? WhenToUse { get; init; }
    [JsonPropertyName("args")] public JsonElement? Args { get; init; }
}

public sealed record WorkflowGetResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("meta")] public WorkflowMetaDto? Meta { get; init; }
    [JsonPropertyName("script")] public string? Script { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

public sealed record WorkflowSaveParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("meta")] public WorkflowMetaDto Meta { get; init; } = new();
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("overwrite")] public bool? Overwrite { get; init; }
}

public sealed record WorkflowSaveResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("overwritten")] public bool? Overwritten { get; init; }
    [JsonPropertyName("shadowing")] public string? Shadowing { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

public sealed record WorkflowMutationResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("from")] public string? From { get; init; }
    [JsonPropertyName("to")] public string? To { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

public sealed record WorkflowUpdateMetaParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("meta")] public WorkflowMetaDto Meta { get; init; } = new();
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record WorkflowRunsParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
    [JsonPropertyName("limit")] public int? Limit { get; init; }
}

public sealed record WorkflowCandidateDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record WorkflowForRunParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("candidates")] public WorkflowCandidateDto[]? Candidates { get; init; }
}

public sealed record SessionWorkflowRunsParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("limit")] public int? Limit { get; init; }
}

public sealed record SessionWorkflowRunEventsParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("afterSequence")] public long? AfterSequence { get; init; }
    [JsonPropertyName("limit")] public int? Limit { get; init; }
}

public sealed record SessionWorkflowRunArtifactsParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SessionWorkflowRunArtifactReadParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("artifactId")] public string? ArtifactId { get; init; }
    [JsonPropertyName("version")] public int? Version { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SessionWorkflowRunNodeResultParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("runId")] public string RunId { get; init; } = string.Empty;
    [JsonPropertyName("nodeId")] public string? NodeId { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record DynamicWorkflowPolicyParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
}

public sealed record DynamicWorkflowPolicyResult
{
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("workspace")] public JsonElement Workspace { get; init; }
}

public sealed record WorkspacePreferencesParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("askUserQuestionAutoResolutionEnabled")] public bool? AskUserQuestionAutoResolutionEnabled { get; init; }
    [JsonPropertyName("fullRetentionEnabled")] public bool? FullRetentionEnabled { get; init; }
    [JsonPropertyName("offPeakToolEnabled")] public bool? OffPeakToolEnabled { get; init; }
    [JsonPropertyName("dynamicWorkflowEnabled")] public bool? DynamicWorkflowEnabled { get; init; }
    [JsonPropertyName("dynamicWorkflowMode")] public string? DynamicWorkflowMode { get; init; }
}

public sealed record WorkspacePreferencesResult
{
    [JsonPropertyName("applied")] public string[] Applied { get; init; } = [];
    [JsonPropertyName("results")] public JsonElement Results { get; init; }
    [JsonPropertyName("replyLanguage")] public string? ReplyLanguage { get; init; }
}

// ── Local memory ────────────────────────────────────────────────────────────────────────────

public sealed record MemoryListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("scope")] public string? Scope { get; init; }
}

public sealed record MemoryItemDto
{
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
    [JsonPropertyName("preview")] public string? Preview { get; init; }
}

public sealed record MemoryListResult
{
    [JsonPropertyName("memories")] public MemoryItemDto[] Memories { get; init; } = [];
    [JsonPropertyName("warnings")] public string[] Warnings { get; init; } = [];
}

public sealed record MemoryReadParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
}

public sealed record MemoryReadResult
{
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
}

public sealed record MemorySaveParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
}

public sealed record MemorySaveResult
{
    [JsonPropertyName("saved")] public bool Saved { get; init; }
    [JsonPropertyName("memory")] public MemoryItemDto Memory { get; init; } = new();
}

public sealed record MemoryDeleteParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
}

public sealed record MemoryDeleteResult
{
    [JsonPropertyName("deleted")] public bool Deleted { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
}

public sealed record MemoryClearParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
}

public sealed record MemoryClearResult
{
    [JsonPropertyName("cleared")] public long Cleared { get; init; }
    [JsonPropertyName("skipped")] public long Skipped { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = string.Empty;
}

// ── Session goal + input prediction ─────────────────────────────────────────────────────────

public sealed record SessionGoalParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("action")] public string Action { get; init; } = "show";
    [JsonPropertyName("objective")] public string? Objective { get; init; }
    [JsonPropertyName("inputId")] public string? InputId { get; init; }
    [JsonPropertyName("expectedRevision")] public long? ExpectedRevision { get; init; }
}

public sealed record SessionGoalResult
{
    [JsonPropertyName("response")] public string Response { get; init; } = string.Empty;
    [JsonPropertyName("snapshot")] public JsonElement Snapshot { get; init; }
    [JsonPropertyName("startedTurn")] public bool? StartedTurn { get; init; }
}

public sealed record InputPredictionParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("draft")] public string? Draft { get; init; }
    [JsonPropertyName("requestId")] public string? RequestId { get; init; }
}

public sealed record InputPredictionCandidateDto
{
    [JsonPropertyName("text")] public string Text { get; init; } = string.Empty;
    [JsonPropertyName("confidence")] public double Confidence { get; init; }
}

public sealed record InputPredictionResult
{
    [JsonPropertyName("decision")] public string Decision { get; init; } = string.Empty;
    [JsonPropertyName("candidates")] public InputPredictionCandidateDto[] Candidates { get; init; } = [];
    [JsonPropertyName("topConfidence")] public double TopConfidence { get; init; }
    [JsonPropertyName("requestId")] public string? RequestId { get; init; }
}

// ── System editors ──────────────────────────────────────────────────────────────────────────

public sealed record SystemEditorDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("label")] public string Label { get; init; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
    [JsonPropertyName("available")] public bool Available { get; init; }
}

public sealed record SystemEditorsResult
{
    [JsonPropertyName("editors")] public SystemEditorDto[] Editors { get; init; } = [];
    [JsonPropertyName("platform")] public string Platform { get; init; } = string.Empty;
}

public sealed record SystemOpenInEditorParams
{
    [JsonPropertyName("editor")] public string Editor { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
}

public sealed record SystemOpenPathParams
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
}

public sealed record SystemOpenResult
{
    [JsonPropertyName("opened")] public bool Opened { get; init; }
    [JsonPropertyName("editor")] public string? Editor { get; init; }
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("kind")] public string? Kind { get; init; }
}

// ── Diagnostics ─────────────────────────────────────────────────────────────────────────────

public sealed record DiagnosticsCrashesParams
{
    [JsonPropertyName("action")] public string? Action { get; init; }
    [JsonPropertyName("file")] public string? File { get; init; }
}

public sealed record CrashEntryDto
{
    [JsonPropertyName("file")] public string File { get; init; } = string.Empty;
    [JsonPropertyName("sizeBytes")] public long SizeBytes { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
    [JsonPropertyName("kind")] public string? Kind { get; init; }
    [JsonPropertyName("time")] public string? Time { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}

public sealed record DiagnosticsCrashesResult
{
    [JsonPropertyName("directory")] public string Directory { get; init; } = string.Empty;
    [JsonPropertyName("crashes")] public CrashEntryDto[] Crashes { get; init; } = [];
    [JsonPropertyName("warnings")] public string[] Warnings { get; init; } = [];
}

public sealed record DiagnosticsCrashReadResult
{
    [JsonPropertyName("file")] public string File { get; init; } = string.Empty;
    [JsonPropertyName("report")] public JsonElement Report { get; init; }
}

public sealed record DiagnosticsExportResult
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("file")] public string? File { get; init; }
    [JsonPropertyName("bytes")] public long Bytes { get; init; }
    [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
}
