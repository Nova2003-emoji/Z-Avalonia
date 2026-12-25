using System.Text.Json.Serialization;
using ZCode.Domain.Json;

namespace ZCode.Domain.Rpc;

/// <summary>M6.4: create/update a project (hostd `project.create` / `project.update`).</summary>
public sealed record ProjectCreateParams
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("roots")] public string[] Roots { get; init; } = [];
    [JsonPropertyName("reuseExistingRoot")] public bool? ReuseExistingRoot { get; init; }
}

public sealed record ProjectListParams
{
    [JsonPropertyName("includeArchived")] public bool IncludeArchived { get; init; }
}

public sealed record ProjectListResult
{
    [JsonPropertyName("projects")] public ProjectDto[] Projects { get; init; } = [];
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

/// <summary>
/// One project root as `project.list` emits it (the Rust tasks-index projection). Roots are
/// objects, not bare strings, and carry their own ordering/primary flag.
/// </summary>
public sealed record ProjectRootDto
{
    [JsonPropertyName("rootPath")] public string RootPath { get; init; } = string.Empty;
    [JsonPropertyName("position")] public long Position { get; init; }
    [JsonPropertyName("isPrimary")] public bool IsPrimary { get; init; }
}

public sealed record ProjectDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("roots")] public ProjectRootDto[] Roots { get; init; } = [];
    [JsonPropertyName("primaryRoot")] public string PrimaryRoot { get; init; } = string.Empty;
    [JsonPropertyName("primaryRootStatus")] public string PrimaryRootStatus { get; init; } = string.Empty;
    [JsonPropertyName("updatedAt")]
    [JsonConverter(typeof(UnixMillisecondsDateTimeOffsetConverter))]
    public DateTimeOffset UpdatedAt { get; init; }
    [JsonPropertyName("archived")] public bool Archived { get; init; }
    [JsonPropertyName("deleted")] public bool Deleted { get; init; }
    /// <summary>Optional custom icon from the local <c>project-icons.json</c> sidecar.</summary>
    [JsonPropertyName("icon")] public string? Icon { get; init; }
}

public sealed record ProjectTreeParams
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("maxDepth")] public int? MaxDepth { get; init; }
}

public sealed record ProjectTreeResult
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("roots")] public ProjectNodeDto[] Roots { get; init; } = [];
}

public sealed record ProjectNodeDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("kind")] public string Kind { get; init; } = "folder";
    [JsonPropertyName("children")] public ProjectNodeDto[] Children { get; init; } = [];
}

public sealed record TaskListParams
{
    [JsonPropertyName("projectId")] public string? ProjectId { get; init; }
    [JsonPropertyName("cursor")] public string? Cursor { get; init; }
    [JsonPropertyName("limit")] public int Limit { get; init; } = 50;
    [JsonPropertyName("includeArchived")] public bool IncludeArchived { get; init; }
}

public sealed record TaskListResult
{
    [JsonPropertyName("items")] public TaskItemDto[] Items { get; init; } = [];
    [JsonPropertyName("nextCursor")] public string? NextCursor { get; init; }
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record TaskItemDto
{
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = string.Empty;
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("phase")] public string Phase { get; init; } = "idle";
    [JsonPropertyName("status")] public string? Status { get; init; }
    [JsonPropertyName("lastOutcome")] public string? LastOutcome { get; init; }
    [JsonPropertyName("updatedAt")]
    [JsonConverter(typeof(UnixMillisecondsDateTimeOffsetConverter))]
    public DateTimeOffset UpdatedAt { get; init; }
    [JsonPropertyName("pinned")] public bool Pinned { get; init; }
    [JsonPropertyName("archived")] public bool Archived { get; init; }
}

public sealed record TaskMutateParams
{
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("archived")] public bool? Archived { get; init; }
}
