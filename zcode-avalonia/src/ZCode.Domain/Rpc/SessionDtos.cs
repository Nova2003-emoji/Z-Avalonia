using System.Text.Json;
using System.Text.Json.Serialization;
using ZCode.Domain.Models;

namespace ZCode.Domain.Rpc;

/// <summary>
/// Half-open absolute row window over a session transcript: <c>[Start, Start + Count)</c>.
/// <c>start</c> is a transcript <c>rowId</c>; <c>count</c> is the number of returned items.
/// hostd echoes the window it actually served so the client can detect gaps and caps.
/// </summary>
public readonly record struct RowsRangeDto(int Start, int Count)
{
    [JsonIgnore] public int End => Start + Count;
    [JsonIgnore] public bool IsEmpty => Count <= 0;
}

public sealed record SessionCreateParams
{
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("draftSessionId")] public string? DraftSessionId { get; init; }
    [JsonPropertyName("title")] public string? Title { get; init; }

    /// <summary>"build" | "guarded" | "plan" | "yolo" | "edit".</summary>
    [JsonPropertyName("mode")] public string? Mode { get; init; }
}

public sealed record SessionCreateResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; init; } = string.Empty;
    [JsonPropertyName("model")] public string Model { get; init; } = string.Empty;
    [JsonPropertyName("mode")] public string Mode { get; init; } = "build";
    [JsonPropertyName("title")] public string? Title { get; init; }
}

/// <summary>
/// <c>session.rowsRange</c>: <c>beforeRowId = null</c> means "the tail page" (last <c>limit</c>
/// rows); otherwise it serves the rows immediately before that absolute <c>rowId</c>.
/// </summary>
public sealed record SessionRowsRangeParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("beforeRowId")] public int? BeforeRowId { get; init; }
    [JsonPropertyName("limit")] public int Limit { get; init; } = 200;
}

public sealed record SessionRowsRangeResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("items")] public TranscriptPartDto[] Items { get; init; } = [];
    [JsonPropertyName("rowsRange")] public RowsRangeDto RowsRange { get; init; }
    [JsonPropertyName("totalRows")] public int TotalRows { get; init; }
    [JsonPropertyName("hasMoreBefore")] public bool HasMoreBefore { get; init; }
    [JsonPropertyName("atSeq")] public long? AtSeq { get; init; }

    /// <summary>Projection revision at the served window; the CAS baseline for checkpoint commands.</summary>
    [JsonPropertyName("atRevision")] public long? AtRevision { get; init; }
    [JsonPropertyName("atLogEpoch")] public string? AtLogEpoch { get; init; }
}

/// <summary>One transcript row. <c>createdAt</c> is epoch milliseconds, as on the v4 wire.</summary>
public sealed record TranscriptPartDto
{
    [JsonPropertyName("partId")] public string PartId { get; init; } = string.Empty;

    /// <summary>"user" | "assistant" | "system" | "tool".</summary>
    [JsonPropertyName("role")] public string Role { get; init; } = "assistant";

    /// <summary>"text" | "reasoning" | "toolCall" | "artifact" | "subagent".</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "text";
    [JsonPropertyName("text")] public string Text { get; init; } = string.Empty;
    [JsonPropertyName("createdAt")] public long? CreatedAt { get; init; }
    [JsonPropertyName("toolName")] public string? ToolName { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }

    /// <summary>
    /// Owning turn, when the host carries it on the row (M7.2 answer footer). Optional: older
    /// hosts omit it, and the client then falls back to the active/latest turn snapshot.
    /// </summary>
    [JsonPropertyName("turnId")] public string? TurnId { get; init; }
}

/// <summary>
/// A committed attachment reference carried by <c>session.send</c>. The bytes never travel in the
/// command: <c>attachment.upload</c> stages them and returns this ref.
/// </summary>
public sealed record AttachmentRefDto
{
    [JsonPropertyName("ref")] public string Ref { get; init; } = string.Empty;
    [JsonPropertyName("fileName")] public string FileName { get; init; } = string.Empty;
    [JsonPropertyName("mime")] public string Mime { get; init; } = string.Empty;
    [JsonPropertyName("bytes")] public long Bytes { get; init; }

    /// <summary>Optional display provenance ("file", "screenshot", …).</summary>
    [JsonPropertyName("sourceKind")] public string? SourceKind { get; init; }

    /// <summary>Human-readable size for the composer attachment chip (never serialized).</summary>
    [JsonIgnore]
    public string SizeLabel => Bytes switch
    {
        < 1024 => $"{Bytes} B",
        < 1024 * 1024 => $"{Bytes / 1024.0:0.#} KB",
        _ => $"{Bytes / (1024.0 * 1024.0):0.##} MB",
    };
}

public sealed record SessionSendParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("text")] public string Text { get; init; } = string.Empty;
    [JsonPropertyName("clientId")] public string ClientId { get; init; } = "ui-1";
    [JsonPropertyName("attachments")] public AttachmentRefDto[] Attachments { get; init; } = [];

    /// <summary>"startNow" | "queue" | "guide".</summary>
    [JsonPropertyName("requestedDelivery")] public string? RequestedDelivery { get; init; }
}

public sealed record SessionSendResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("turnId")] public string? TurnId { get; init; }
    [JsonPropertyName("accepted")] public bool Accepted { get; init; }

    /// <summary>Transcript id of the user row, when the agent already assigned one.</summary>
    [JsonPropertyName("userPartId")] public string? UserPartId { get; init; }
}

/// <summary><c>session.interrupt</c> request.</summary>
public sealed record SessionInterruptParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("expectedForegroundExecutionId")] public string? ExpectedForegroundExecutionId { get; init; }
}

public sealed record SessionInterruptResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("stopped")] public bool Stopped { get; init; }
}

/// <summary>
/// <c>session.set</c> (supersedes the old <c>session.rename</c>): rename, switch model or switch
/// collaboration mode in one method.
/// </summary>
public sealed record SessionSetParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("providerId")] public string? ProviderId { get; init; }
    [JsonPropertyName("modelId")] public string? ModelId { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("thoughtLevel")] public string? ThoughtLevel { get; init; }
}

public sealed record SessionSetResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string? Title { get; init; }
}

public sealed record EventCursorDto
{
    [JsonPropertyName("epoch")] public string Epoch { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; init; }
}

public sealed record SessionSubscribeParams
{
    [JsonPropertyName("sessionId")] public string? SessionId { get; init; }
    [JsonPropertyName("topic")] public string? Topic { get; init; }

    /// <summary>"foreground" | "background" (hostd maps the legacy "ui" to foreground).</summary>
    [JsonPropertyName("visibility")] public string? Visibility { get; init; }
}

public sealed record SessionSubscribeResult
{
    [JsonPropertyName("subscriptionId")] public string SubscriptionId { get; init; } = string.Empty;

    /// <summary>"snapshot" or "resume".</summary>
    [JsonPropertyName("mode")] public string Mode { get; init; } = "snapshot";
    [JsonPropertyName("logEpoch")] public string LogEpoch { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonPropertyName("topic")] public string Topic { get; init; } = string.Empty;
}

/// <summary>
/// <c>session.resync</c>: the client saw a <c>fromSeq</c> gap inside one log epoch and asks the
/// agent to replay the missing range (or force a snapshot when the gap is unrecoverable).
/// </summary>
public sealed record SessionResyncParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("subscriptionId")] public string? SubscriptionId { get; init; }
    [JsonPropertyName("logEpoch")] public string? LogEpoch { get; init; }

    /// <summary>Last sequence the client actually rendered; the agent resumes after it.</summary>
    [JsonPropertyName("seq")] public long? Seq { get; init; }
    [JsonPropertyName("fromSeq")] public long? FromSeq { get; init; }
    [JsonPropertyName("forceSnapshot")] public bool? ForceSnapshot { get; init; }
}

public sealed record SessionResyncResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("subscriptionId")] public string SubscriptionId { get; init; } = string.Empty;

    /// <summary>"snapshot" when the agent reset the topic; "resume" when it replayed the gap.</summary>
    [JsonPropertyName("mode")] public string Mode { get; init; } = "resume";
    [JsonPropertyName("logEpoch")] public string? LogEpoch { get; init; }
}

/// <summary>
/// <c>evt.session.frame</c> params: the v4 wire frame, flattened by hostd.
/// <para>
/// <c>payload.kind = "snapshot"</c> carries the full transcript window and session state;
/// <c>payload.kind = "deltas"</c> carries ordered v4 operations (<c>row.appended</c>,
/// <c>row.upserted</c>, <c>row.delta</c>, <c>row.removed</c>, <c>state.updated</c>).
/// </para>
/// </summary>
public sealed record SessionFrameParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("epoch")] public string Epoch { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonPropertyName("topic")] public string Topic { get; init; } = string.Empty;
    [JsonPropertyName("subscriptionId")] public string? SubscriptionId { get; init; }
    [JsonPropertyName("fromSeq")] public long? FromSeq { get; init; }
    [JsonPropertyName("toSeq")] public long? ToSeq { get; init; }
    [JsonPropertyName("payload")] public SessionFramePayloadDto Payload { get; init; } = new();
}

public sealed record SessionFramePayloadDto
{
    /// <summary>"deltas" | "snapshot".</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "deltas";
    [JsonPropertyName("wireVersion")] public int WireVersion { get; init; } = 3;
    [JsonPropertyName("deltas")] public SessionDeltaDto[]? Deltas { get; init; }
    [JsonPropertyName("snapshot")] public SessionSnapshotDto? Snapshot { get; init; }
}

/// <summary>v4 snapshot payload (subset the transcript UI consumes).</summary>
public sealed record SessionSnapshotDto
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("logEpoch")] public string LogEpoch { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("rows")] public SessionRowWindowDto Rows { get; init; } = new();
    [JsonPropertyName("meta")] public SessionMetaDto Meta { get; init; } = new();
    [JsonPropertyName("config")] public SessionConfigDto Config { get; init; } = new();
    [JsonPropertyName("control")] public SessionControlDto Control { get; init; } = new();
}

public sealed record SessionRowWindowDto
{
    [JsonPropertyName("firstRowId")] public int? FirstRowId { get; init; }
    [JsonPropertyName("totalCount")] public int TotalCount { get; init; }
    [JsonPropertyName("hasMore")] public bool? HasMore { get; init; }
    [JsonPropertyName("window")] public SessionRowDto[] Window { get; init; } = [];
}

public sealed record SessionMetaDto
{
    [JsonPropertyName("title")] public string? Title { get; init; }
    [JsonPropertyName("titleSource")] public string? TitleSource { get; init; }
}

public sealed record SessionConfigDto
{
    [JsonPropertyName("provider")] public string? Provider { get; init; }
    [JsonPropertyName("model")] public string? Model { get; init; }
    [JsonPropertyName("mode")] public string? Mode { get; init; }
    [JsonPropertyName("thoughtLevel")] public string? ThoughtLevel { get; init; }
}

public sealed record SessionControlDto
{
    /// <summary>"draft" | "ready" | "running" | …</summary>
    [JsonPropertyName("phase")] public string? Phase { get; init; }
    [JsonPropertyName("stopState")] public string? StopState { get; init; }
    [JsonPropertyName("canStop")] public bool? CanStop { get; init; }
    [JsonPropertyName("sessionEnded")] public bool? SessionEnded { get; init; }
    [JsonPropertyName("lastError")] public JsonElement? LastError { get; init; }
}

/// <summary>
/// One v4 conversation row. Only the fields the transcript consumes are typed; everything else is
/// ignored so a newer agent can add rows/fields without breaking the client.
/// </summary>
public sealed record SessionRowDto
{
    [JsonPropertyName("rowId")] public long RowId { get; init; }

    /// <summary>turnHeader | userInput | assistantText | reasoning | toolCall | artifact | subagent | …</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = string.Empty;
    [JsonPropertyName("entityId")] public string? EntityId { get; init; }
    [JsonPropertyName("turnId")] public string? TurnId { get; init; }
    [JsonPropertyName("createdAt")] public long? CreatedAt { get; init; }
    [JsonPropertyName("text")] public string? Text { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("toolCallId")] public string? ToolCallId { get; init; }
    [JsonPropertyName("toolName")] public string? ToolName { get; init; }
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("inputText")] public string? InputText { get; init; }
    [JsonPropertyName("displayName")] public string? DisplayName { get; init; }
    [JsonPropertyName("summaryText")] public string? SummaryText { get; init; }
}

/// <summary>One v4 delta operation inside <c>payload.deltas</c>.</summary>
public sealed record SessionDeltaDto
{
    /// <summary>
    /// <c>row.appended</c> | <c>row.upserted</c> | <c>row.delta</c> | <c>row.removed</c> |
    /// <c>state.updated</c>.
    /// </summary>
    [JsonPropertyName("op")] public string Op { get; init; } = string.Empty;
    [JsonPropertyName("row")] public SessionRowDto? Row { get; init; }
    [JsonPropertyName("rowId")] public long? RowId { get; init; }

    /// <summary><c>row.removed</c>: every row with <c>rowId &gt;= fromRowId</c> is revoked.</summary>
    [JsonPropertyName("fromRowId")] public long? FromRowId { get; init; }

    /// <summary><c>text</c> | <c>inputText</c> | <c>output.text</c> | <c>summaryText</c>.</summary>
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("append")] public string? Append { get; init; }
    [JsonPropertyName("patch")] public SessionStatePatchDto? Patch { get; init; }
}

public sealed record SessionStatePatchDto
{
    [JsonPropertyName("meta")] public SessionMetaDto? Meta { get; init; }
    [JsonPropertyName("control")] public SessionControlDto? Control { get; init; }
    [JsonPropertyName("config")] public SessionConfigDto? Config { get; init; }
}
