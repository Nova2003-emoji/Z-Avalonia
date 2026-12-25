using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

/// <summary>A stable conversation row identity used by checkpoint commands.</summary>
public sealed record SessionCheckpointTarget
{
    [JsonPropertyName("rowId")] public long RowId { get; init; }
    [JsonPropertyName("entityId")] public string EntityId { get; init; } = string.Empty;
}

/// <summary>
/// Common request for <c>session.fileChanges</c> / <c>session.rewindPreview</c> /
/// <c>session.rewind</c> / <c>session.fork</c>. Leaving <see cref="Target"/> null makes hostd
/// derive the newest turn header (fork: newest assistant row) and its CAS baseline.
/// </summary>
public sealed record SessionCheckpointParams
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("target")] public SessionCheckpointTarget? Target { get; init; }
    [JsonPropertyName("baseRevision")] public long? BaseRevision { get; init; }
    [JsonPropertyName("baseLogEpoch")] public string? BaseLogEpoch { get; init; }
}

public sealed record SessionFileChangePatch
{
    [JsonPropertyName("oldStart")] public int OldStart { get; init; }
    [JsonPropertyName("oldLines")] public int OldLines { get; init; }
    [JsonPropertyName("newStart")] public int NewStart { get; init; }
    [JsonPropertyName("newLines")] public int NewLines { get; init; }
    [JsonPropertyName("lines")] public string[] Lines { get; init; } = [];
}

public sealed record SessionFileChangeItem
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("additions")] public int Additions { get; init; }
    [JsonPropertyName("deletions")] public int Deletions { get; init; }
    [JsonPropertyName("writeCount")] public int WriteCount { get; init; }
    [JsonPropertyName("toolNames")] public string[] ToolNames { get; init; } = [];
    [JsonPropertyName("patches")] public SessionFileChangePatch[] Patches { get; init; } = [];
}

public sealed record SessionFileChangesResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("target")] public SessionCheckpointTarget? Target { get; init; }
    [JsonPropertyName("files")] public int Files { get; init; }
    [JsonPropertyName("additions")] public int Additions { get; init; }
    [JsonPropertyName("deletions")] public int Deletions { get; init; }

    /// <summary>"active" | "reverted" (older agents omit it).</summary>
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("items")] public SessionFileChangeItem[] Items { get; init; } = [];
}

public sealed record SessionRewindFile
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("operationCount")] public int OperationCount { get; init; }
    [JsonPropertyName("toolNames")] public string[] ToolNames { get; init; } = [];

    /// <summary>"restore" | "delete" (safe files) or a blocked reason (unsafe/ignored files).</summary>
    [JsonPropertyName("action")] public string? Action { get; init; }
    [JsonPropertyName("reason")] public string? Reason { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
    [JsonPropertyName("currentHash")] public string? CurrentHash { get; init; }
    [JsonPropertyName("expectedHash")] public string? ExpectedHash { get; init; }
}

public sealed record SessionRewindPreviewResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("target")] public SessionCheckpointTarget? Target { get; init; }
    [JsonPropertyName("canApply")] public bool CanApply { get; init; }
    [JsonPropertyName("safeFiles")] public SessionRewindFile[] SafeFiles { get; init; } = [];
    [JsonPropertyName("unsafeFiles")] public SessionRewindFile[] UnsafeFiles { get; init; } = [];
    [JsonPropertyName("ignoredFiles")] public SessionRewindFile[] IgnoredFiles { get; init; } = [];
}

public sealed record SessionRewindResult
{
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("target")] public SessionCheckpointTarget? Target { get; init; }
    [JsonPropertyName("applied")] public bool Applied { get; init; }
    [JsonPropertyName("canApply")] public bool CanApply { get; init; }
    [JsonPropertyName("preview")] public SessionRewindPreviewResult? Preview { get; init; }
}

public sealed record SessionForkResult
{
    [JsonPropertyName("parentSessionId")] public string ParentSessionId { get; init; } = string.Empty;
    [JsonPropertyName("sessionId")] public string SessionId { get; init; } = string.Empty;
    [JsonPropertyName("target")] public SessionCheckpointTarget? Target { get; init; }
}
