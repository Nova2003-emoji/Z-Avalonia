using System.Text.Json;
using System.Text.Json.Serialization;

namespace ZCode.Domain.Rpc;

// M5.2 management surfaces: `mcp.*`, `skills.*`, `subagents.*`, `task.group.*` and
// `project.listDeleted|restore|purgeData`. Every shape mirrors crates/zcode-rpc/src/lib.rs and
// the Value projections built by crates/zcode-hostd/src/methods.

// ── MCP ─────────────────────────────────────────────────────────────────────────────────────

public sealed record McpListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record McpServerDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("scope")] public string Scope { get; init; } = "user";
    [JsonPropertyName("source")] public string Source { get; init; } = "zcode";
    [JsonPropertyName("config")] public JsonElement Config { get; init; }
    [JsonPropertyName("filePath")] public string FilePath { get; init; } = string.Empty;
    [JsonPropertyName("projectPath")] public string? ProjectPath { get; init; }
    [JsonPropertyName("readOnly")] public bool ReadOnly { get; init; }
}

public sealed record McpListResult
{
    [JsonPropertyName("servers")] public McpServerDto[] Servers { get; init; } = [];
}

public sealed record McpSaveParams
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("config")] public JsonElement Config { get; init; }
    [JsonPropertyName("projectPath")] public string? ProjectPath { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record McpDeleteParams
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("projectPath")] public string? ProjectPath { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record McpSetEnabledParams
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("projectPath")] public string? ProjectPath { get; init; }
    [JsonPropertyName("source")] public string? Source { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

// ── Skills ──────────────────────────────────────────────────────────────────────────────────

public sealed record SkillsListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SkillDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string Scope { get; init; } = "user";
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("readOnly")] public bool ReadOnly { get; init; }
    [JsonPropertyName("sourcePath")] public string? SourcePath { get; init; }
    [JsonPropertyName("body")] public string Body { get; init; } = string.Empty;
}

public sealed record SkillsListResult
{
    [JsonPropertyName("skills")] public SkillDto[] Skills { get; init; } = [];
    [JsonPropertyName("capability")] public JsonElement Capability { get; init; }
    [JsonPropertyName("diagnostics")] public JsonElement[] Diagnostics { get; init; } = [];
}

public sealed record SkillReadParams
{
    [JsonPropertyName("skillId")] public string SkillId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SkillReadResult
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string Scope { get; init; } = "user";
    [JsonPropertyName("readOnly")] public bool ReadOnly { get; init; }
    [JsonPropertyName("content")] public string Content { get; init; } = string.Empty;
}

public sealed record SkillSaveParams
{
    [JsonPropertyName("skillId")] public string? SkillId { get; init; }
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("body")] public string Body { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string Scope { get; init; } = "user";
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SkillDeleteParams
{
    [JsonPropertyName("skillId")] public string SkillId { get; init; } = string.Empty;
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SkillSetEnabledParams
{
    [JsonPropertyName("skillId")] public string SkillId { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

// ── Subagents ───────────────────────────────────────────────────────────────────────────────

public sealed record SubagentsListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SubagentDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("systemPrompt")] public string SystemPrompt { get; init; } = string.Empty;
    [JsonPropertyName("path")] public string Path { get; init; } = string.Empty;
    [JsonPropertyName("scope")] public string Scope { get; init; } = "user";
    [JsonPropertyName("source")] public string Source { get; init; } = "user";
    [JsonPropertyName("enabled")] public bool Enabled { get; init; } = true;
    [JsonPropertyName("readOnly")] public bool ReadOnly { get; init; }
    [JsonPropertyName("color")] public string? Color { get; init; }
    [JsonPropertyName("tools")] public string[] Tools { get; init; } = [];
    [JsonPropertyName("disallowedTools")] public string[] DisallowedTools { get; init; } = [];
    [JsonPropertyName("skills")] public string[] Skills { get; init; } = [];
    [JsonPropertyName("permissionMode")] public string? PermissionMode { get; init; }
    [JsonPropertyName("maxTurns")] public long? MaxTurns { get; init; }
    [JsonPropertyName("background")] public bool? Background { get; init; }
    [JsonPropertyName("injectAgentsMd")] public bool? InjectAgentsMd { get; init; }
    [JsonPropertyName("modelSelection")] public JsonElement? ModelSelection { get; init; }
}

public sealed record SubagentsListResult
{
    [JsonPropertyName("agents")] public SubagentDto[] Agents { get; init; } = [];
    [JsonPropertyName("pluginAgents")] public SubagentDto[] PluginAgents { get; init; } = [];
    [JsonPropertyName("capability")] public JsonElement Capability { get; init; }
    [JsonPropertyName("diagnostics")] public JsonElement[] Diagnostics { get; init; } = [];
}

public sealed record SubagentConfigDto
{
    [JsonPropertyName("name")] public string Name { get; init; } = string.Empty;
    [JsonPropertyName("description")] public string Description { get; init; } = string.Empty;
    [JsonPropertyName("systemPrompt")] public string SystemPrompt { get; init; } = string.Empty;
    [JsonPropertyName("tools")] public string[] Tools { get; init; } = [];
    [JsonPropertyName("color")] public string? Color { get; init; }
    [JsonPropertyName("maxTurns")] public long? MaxTurns { get; init; }
}

public sealed record SubagentSaveParams
{
    [JsonPropertyName("agentId")] public string? AgentId { get; init; }
    [JsonPropertyName("filePath")] public string? FilePath { get; init; }
    [JsonPropertyName("scope")] public string Scope { get; init; } = "user";
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
    [JsonPropertyName("config")] public SubagentConfigDto Config { get; init; } = new();
}

public sealed record SubagentDeleteParams
{
    [JsonPropertyName("filePath")] public string FilePath { get; init; } = string.Empty;
    [JsonPropertyName("agentId")] public string? AgentId { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SubagentSetEnabledParams
{
    [JsonPropertyName("agentId")] public string AgentId { get; init; } = string.Empty;
    [JsonPropertyName("enabled")] public bool Enabled { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SubagentModelOverrideParams
{
    [JsonPropertyName("agentName")] public string AgentName { get; init; } = string.Empty;
    [JsonPropertyName("modelSelection")] public JsonElement? ModelSelection { get; init; }
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record SubagentModelSelectionDto
{
    [JsonPropertyName("providerId")] public string ProviderId { get; init; } = string.Empty;
    [JsonPropertyName("modelId")] public string ModelId { get; init; } = string.Empty;
}

// ── Task groups ─────────────────────────────────────────────────────────────────────────────

public sealed record TaskGroupDto
{
    [JsonPropertyName("id")] public string Id { get; init; } = string.Empty;
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("color")] public string Color { get; init; } = "gray";
    [JsonPropertyName("createdAt")] public long CreatedAt { get; init; }
    [JsonPropertyName("updatedAt")] public long UpdatedAt { get; init; }
}

public sealed record TaskGroupMemberDto
{
    [JsonPropertyName("groupId")] public string GroupId { get; init; } = string.Empty;
    [JsonPropertyName("workspaceKey")] public string WorkspaceKey { get; init; } = string.Empty;
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = string.Empty;
    [JsonPropertyName("sortOrder")] public long SortOrder { get; init; }
}

public sealed record TaskGroupOrderDto
{
    [JsonPropertyName("type")] public string Type { get; init; } = "task";
    [JsonPropertyName("key")] public string Key { get; init; } = string.Empty;
    [JsonPropertyName("sortOrder")] public long SortOrder { get; init; }
}

public sealed record TaskGroupStructureDto
{
    [JsonPropertyName("groups")] public TaskGroupDto[] Groups { get; init; } = [];
    [JsonPropertyName("members")] public TaskGroupMemberDto[] Members { get; init; } = [];
    [JsonPropertyName("order")] public TaskGroupOrderDto[] Order { get; init; } = [];
}

public sealed record TaskGroupListParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record TaskGroupSaveParams
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("color")] public string? Color { get; init; }
}

public sealed record TaskGroupTaskRefDto
{
    [JsonPropertyName("hostId")] public string HostId { get; init; } = "local";
    [JsonPropertyName("workspacePath")] public string WorkspacePath { get; init; } = string.Empty;
    [JsonPropertyName("workspaceIdentity")] public string? WorkspaceIdentity { get; init; }
    [JsonPropertyName("taskId")] public string TaskId { get; init; } = string.Empty;
}

public sealed record TaskGroupNodeDto
{
    [JsonPropertyName("type")] public string Type { get; init; } = "task";
    [JsonPropertyName("groupId")] public string? GroupId { get; init; }
    [JsonPropertyName("task")] public TaskGroupTaskRefDto? Task { get; init; }
}

public sealed record TaskGroupMoveParams
{
    [JsonPropertyName("node")] public TaskGroupNodeDto Node { get; init; } = new();
    [JsonPropertyName("sourceGroupId")] public string? SourceGroupId { get; init; }
    [JsonPropertyName("groupId")] public string? GroupId { get; init; }
    [JsonPropertyName("anchor")] public JsonElement? Anchor { get; init; }
}

public sealed record TaskGroupReorderParams
{
    [JsonPropertyName("groupId")] public string? GroupId { get; init; }
    [JsonPropertyName("keys")] public string[] Keys { get; init; } = [];
}

public sealed record TaskGroupUngroupParams
{
    [JsonPropertyName("groupId")] public string GroupId { get; init; } = string.Empty;
}

public sealed record TaskGroupDeleteParams
{
    [JsonPropertyName("groupId")] public string GroupId { get; init; } = string.Empty;
}

public sealed record TaskGroupAdmitParams
{
    [JsonPropertyName("tasks")] public TaskGroupTaskRefDto[] Tasks { get; init; } = [];
    [JsonPropertyName("placement")] public JsonElement? Placement { get; init; }
}

// ── Project data (removed projects) ─────────────────────────────────────────────────────────

public sealed record ProjectListDeletedParams
{
    [JsonPropertyName("workspacePath")] public string? WorkspacePath { get; init; }
}

public sealed record ProjectDeleteParams
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
}

public sealed record ProjectRestoreParams
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
}

public sealed record ProjectRestoreResult
{
    [JsonPropertyName("project")] public ProjectDto Project { get; init; } = new();
    [JsonPropertyName("revision")] public long Revision { get; init; }
}

public sealed record ProjectPurgeDataParams
{
    [JsonPropertyName("projectId")] public string ProjectId { get; init; } = string.Empty;
}

/// <summary>
/// `project.purgeData` removes only ZCode session/checkpoint/tasks-index data. The user's
/// project folder on disk is never touched; a running session sets <see cref="Skipped"/> and
/// keeps the soft-deleted row for a later retry.
/// </summary>
public sealed record ProjectPurgeResult
{
    [JsonPropertyName("freedBytes")] public long FreedBytes { get; init; }
    [JsonPropertyName("deletedSessions")] public long DeletedSessions { get; init; }
    [JsonPropertyName("runningSessions")] public long RunningSessions { get; init; }
    [JsonPropertyName("referencedSessions")] public long ReferencedSessions { get; init; }
    [JsonPropertyName("failed")] public long Failed { get; init; }
    [JsonPropertyName("skipped")] public bool Skipped { get; init; }
    [JsonPropertyName("message")] public string? Message { get; init; }
}
