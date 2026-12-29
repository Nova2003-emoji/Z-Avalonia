using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary><c>evt.agent.status</c> — state changes and a 10 s heartbeat.</summary>
public sealed record AgentStatusParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("epoch")] public string Epoch { get; init; } = string.Empty;
    [JsonPropertyName("seq")] public long Seq { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "cold";
    [JsonPropertyName("pid")] public int? Pid { get; init; }
    [JsonPropertyName("rssMb")] public double? RssMb { get; init; }
    [JsonPropertyName("workspaces")] public int Workspaces { get; init; }
    [JsonPropertyName("lastError")] public string? LastError { get; init; }
}

public sealed record SessionIndexParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("upserted")] public SessionIndexEntryDto[] Upserted { get; init; } = [];
    [JsonPropertyName("removed")] public string[] Removed { get; init; } = [];
}

public sealed record SessionIndexEntryDto
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("updatedAt")] public DateTimeOffset UpdatedAt { get; init; }
    [JsonPropertyName("pinned")] public bool Pinned { get; init; }
    [JsonPropertyName("archived")] public bool Archived { get; init; }
}

public sealed record SessionTitleParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
}

/// <summary>
/// <c>evt.session.streamRecovery</c>: the agent is re-establishing the model stream. Emitted only
/// for an actual retry (<c>attempt &gt; 0</c>), so a non-retry <c>streamRecovery.updated</c> payload
/// (e.g. a <c>tool_result</c> notification) never reaches the banner.
/// </summary>
public sealed record SessionStreamRecoveryParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("attempt")] public int Attempt { get; init; }
    [JsonPropertyName("maxRetries")] public int MaxRetries { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}

public sealed record TaskIndexParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("revision")] public long Revision { get; init; }
    [JsonPropertyName("changedTaskIds")] public string[] ChangedTaskIds { get; init; } = [];
}

public sealed record HostShutdownParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("reason")] public string Reason { get; init; } = string.Empty;
    [JsonPropertyName("deadlineMs")] public int DeadlineMs { get; init; }
}

public sealed record PtyDataParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("ptyId")] public string PtyId { get; init; } = string.Empty;
    /// <summary>Per-PTY chunk counter (the envelope owns the top-level <c>seq</c>).</summary>
    [JsonPropertyName("chunkSeq")] public long ChunkSeq { get; init; }
    [JsonPropertyName("data")] public string? Data { get; init; }
    [JsonPropertyName("b64")] public string? B64 { get; init; }
}

public sealed record PtyExitParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("ptyId")] public string PtyId { get; init; } = string.Empty;
    [JsonPropertyName("code")] public int? Code { get; init; }
    [JsonPropertyName("signal")] public string? Signal { get; init; }
}

public sealed record FsChangedParams
{
    [JsonPropertyName("v")] public int V { get; init; } = DomainProtocol.EventVersion;
    [JsonPropertyName("watchId")] public string WatchId { get; init; } = string.Empty;
    [JsonPropertyName("paths")] public string[] Paths { get; init; } = [];
    [JsonPropertyName("overflow")] public bool Overflow { get; init; }
    [JsonPropertyName("dirPath")] public string? DirPath { get; init; }
    [JsonPropertyName("changedPath")] public string? ChangedPath { get; init; }
}
