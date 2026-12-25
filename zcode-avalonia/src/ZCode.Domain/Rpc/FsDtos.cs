using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// `fs.*` — mirror `zcode_rpc::Fs*` (crates/zcode-rpc/src/lib.rs). hostd resolves every path
// inside the workspace, applies `.zcodeignore` plus common directory ignores, and enforces the
// size/binary caps before these payloads are produced.

public sealed record FsListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    /// <summary>Workspace-relative directory; defaults to the workspace root.</summary>
    [JsonPropertyName("path")] public string? Path { get; init; }
    /// <summary>1 = one level (default), &gt;1 = bounded recursive tree (max 8).</summary>
    [JsonPropertyName("depth")] public int Depth { get; init; } = 1;
}

public sealed record FsEntryDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("relativePath")] public string RelativePath { get; init; } = string.Empty;
    /// <summary><c>file</c> | <c>directory</c>.</summary>
    [JsonPropertyName("kind")] public string Kind { get; init; } = "file";
    [JsonPropertyName("size")] public long Size { get; init; }
    [JsonPropertyName("mtimeMs")] public long MtimeMs { get; init; }
    [JsonPropertyName("isSymlink")] public bool IsSymlink { get; init; }
}

public sealed record FsListResult
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("relativePath")] public string RelativePath { get; init; } = string.Empty;
    [JsonPropertyName("entries")] public FsEntryDto[] Entries { get; init; } = [];
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
}

public sealed record FsReadParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("maxBytes")] public long? MaxBytes { get; init; }
}

public sealed record FsReadResult
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("relativePath")] public string RelativePath { get; init; } = string.Empty;
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
    [JsonPropertyName("offset")] public long Offset { get; init; }
    [JsonPropertyName("bytesRead")] public long BytesRead { get; init; }
    [JsonPropertyName("totalBytes")] public long TotalBytes { get; init; }
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
    [JsonPropertyName("isBinary")] public bool IsBinary { get; init; }
    [JsonPropertyName("mtimeMs")] public long MtimeMs { get; init; }
}

public sealed record FsWriteParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
}

public sealed record FsWriteResult
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("relativePath")] public string RelativePath { get; init; } = string.Empty;
    [JsonPropertyName("bytesWritten")] public long BytesWritten { get; init; }
    [JsonPropertyName("mtimeMs")] public long MtimeMs { get; init; }
}

public sealed record FsSearchParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("query")] public string Query { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string? Path { get; init; }
    /// <summary><c>file</c> | <c>content</c> (default).</summary>
    [JsonPropertyName("mode")] public string Mode { get; init; } = "content";
    [JsonPropertyName("limit")] public int Limit { get; init; } = 200;
    [JsonPropertyName("caseSensitive")] public bool CaseSensitive { get; init; }
}

public sealed record FsSearchItemDto
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("relativePath")] public string RelativePath { get; init; } = string.Empty;
    [JsonPropertyName("line")] public long? Line { get; init; }
    [JsonPropertyName("preview")] public string Preview { get; init; } = string.Empty;
}

public sealed record FsSearchResult
{
    [JsonPropertyName("items")] public FsSearchItemDto[] Items { get; init; } = [];
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
    [JsonPropertyName("query")] public string Query { get; init; } = string.Empty;
    [JsonPropertyName("mode")] public string Mode { get; init; } = "content";
}

public sealed record FsWatchParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("path")] public string? Path { get; init; }
    [JsonPropertyName("recursive")] public bool Recursive { get; init; } = true;
}

public sealed record FsWatchResult
{
    [JsonPropertyName("watchId")] public string WatchId { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("recursive")] public bool Recursive { get; init; }
    [JsonPropertyName("workspaceRoot")] public string? WorkspaceRoot { get; init; }
}

public sealed record FsUnwatchParams
{
    [JsonPropertyName("watchId")] public string WatchId { get; init; } = string.Empty;
}
