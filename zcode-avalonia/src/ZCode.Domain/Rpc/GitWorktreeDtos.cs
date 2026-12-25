using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// `git.*` — shapes mirror `zcode_rpc::Git*` (crates/zcode-rpc/src/lib.rs). The Rust side
// normalizes `zcode_core::git` output into exactly these fields.

public sealed record GitStatusParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
}

public sealed record GitStatusResult
{
    [JsonPropertyName("status")] public GitStatusDto Status { get; init; } = new();
    [JsonPropertyName("changes")] public GitChangeDto[] Changes { get; init; } = [];
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record GitStatusDto
{
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; init; } = string.Empty;
    [JsonPropertyName("repoRoot")] public string RepoRoot { get; init; } = string.Empty;
    [JsonPropertyName("branchName")] public string? BranchName { get; init; }
    [JsonPropertyName("trackingBranchName")] public string? TrackingBranchName { get; init; }
    [JsonPropertyName("headRefType")] public string HeadRefType { get; init; } = "branch";
    [JsonPropertyName("ahead")] public int Ahead { get; init; }
    [JsonPropertyName("behind")] public int Behind { get; init; }
    [JsonPropertyName("isDirty")] public bool IsDirty { get; init; }
    [JsonPropertyName("isGitAvailable")] public bool IsGitAvailable { get; init; }
    [JsonPropertyName("isRepository")] public bool IsRepository { get; init; }
}

public sealed record GitChangeDto
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("repoRelativePath")] public string RepoRelativePath { get; init; } = string.Empty;
    [JsonPropertyName("section")] public string Section { get; init; } = "unstaged";
    [JsonPropertyName("kind")] public string Kind { get; init; } = "modified";
    [JsonPropertyName("x")] public string X { get; init; } = string.Empty;
    [JsonPropertyName("y")] public string Y { get; init; } = string.Empty;
    [JsonPropertyName("added")] public int Added { get; init; }
    [JsonPropertyName("removed")] public int Removed { get; init; }
    [JsonPropertyName("isStaged")] public bool IsStaged { get; init; }
    [JsonPropertyName("isUntracked")] public bool IsUntracked { get; init; }
    [JsonPropertyName("isConflicted")] public bool IsConflicted { get; init; }
}

public sealed record GitDiffParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("staged")] public bool Staged { get; init; }
}

public sealed record GitDiffResult
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    /// <summary><c>patch</c> | <c>binary</c> | <c>truncated</c> | <c>empty</c> | <c>unavailable</c>.</summary>
    [JsonPropertyName("availability")] public string Availability { get; init; } = "unavailable";
    [JsonPropertyName("patch")] public string? Patch { get; init; }
    [JsonPropertyName("summary")] public string? Summary { get; init; }
    [JsonPropertyName("truncated")] public bool Truncated { get; init; }
}

public sealed record GitPathsParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("paths")] public string[] Paths { get; init; } = [];
    [JsonPropertyName("staged")] public bool Staged { get; init; }
}

public sealed record GitCommitParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
    [JsonPropertyName("paths")] public string[]? Paths { get; init; }
    [JsonPropertyName("stagedOnly")] public bool StagedOnly { get; init; }
}

public sealed record GitCommitResult
{
    [JsonPropertyName("commitHash")] public string CommitHash { get; init; } = string.Empty;
    [JsonPropertyName("status")] public GitStatusDto Status { get; init; } = new();
    [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
}

public sealed record GitBranchesParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
}

public sealed record GitBranchDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("isCurrent")] public bool IsCurrent { get; init; }
    [JsonPropertyName("upstreamName")] public string? UpstreamName { get; init; }
    [JsonPropertyName("commitHash")] public string? CommitHash { get; init; }
    [JsonPropertyName("commitTimestampMs")] public long? CommitTimestampMs { get; init; }
}

public sealed record GitBranchesResult
{
    [JsonPropertyName("headRefType")] public string HeadRefType { get; init; } = "branch";
    [JsonPropertyName("currentBranchName")] public string? CurrentBranchName { get; init; }
    [JsonPropertyName("branches")] public GitBranchDto[] Branches { get; init; } = [];
}

public sealed record GitCommitMessageParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("includeUnstaged")] public bool IncludeUnstaged { get; init; } = true;
    [JsonPropertyName("locale")] public string? Locale { get; init; }
}

public sealed record GitCommitMessageResult
{
    [JsonPropertyName("message")] public string Message { get; init; } = string.Empty;
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("model")] public string Model { get; init; } = string.Empty;
}

// `worktree.*` — shapes mirror `zcode_rpc::Worktree*`.

public sealed record WorktreeListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
}

public sealed record WorktreeEntryDto
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("bucket")] public string Bucket { get; init; } = string.Empty;
    [JsonPropertyName("sourceRoot")] public string SourceRoot { get; init; } = string.Empty;
    [JsonPropertyName("head")] public string? Head { get; init; }
    [JsonPropertyName("branchName")] public string? BranchName { get; init; }
    [JsonPropertyName("state")] public string State { get; init; } = "ok";
    [JsonPropertyName("dirty")] public bool? Dirty { get; init; }
    [JsonPropertyName("onlyIgnored")] public bool? OnlyIgnored { get; init; }
}

public sealed record WorktreeListResult
{
    [JsonPropertyName("sourceRoot")] public string? SourceRoot { get; init; }
    [JsonPropertyName("worktrees")] public WorktreeEntryDto[] Worktrees { get; init; } = [];
}

public sealed record WorktreeCreateParams
{
    [JsonPropertyName("sourcePath")] public string? SourcePath { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("startRef")] public string? StartRef { get; init; }
    [JsonPropertyName("carryChanges")] public bool CarryChanges { get; init; }
}

public sealed record WorktreeErrorDto
{
    [JsonPropertyName("code")] public string Code { get; init; } = "git-failed";
    [JsonPropertyName("detail")] public string? Detail { get; init; }
}

public sealed record WorktreeCreateResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("worktree")] public WorktreeEntryDto? Worktree { get; init; }
    [JsonPropertyName("cwd")] public string? Cwd { get; init; }
    [JsonPropertyName("error")] public WorktreeErrorDto? Error { get; init; }
}

public sealed record WorktreeRemoveParams
{
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("force")] public bool Force { get; init; }
}

public sealed record WorktreeRemoveResult
{
    [JsonPropertyName("ok")] public bool Ok { get; init; }
    [JsonPropertyName("error")] public WorktreeErrorDto? Error { get; init; }
}
