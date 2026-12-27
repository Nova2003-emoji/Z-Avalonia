using ZCode.Domain.Models;
using ZCode.Domain.Rpc;

namespace ZCode.Services;

/// <summary>DTO → domain model mapping. Pure functions, no I/O.</summary>
public static class DtoMapping
{
    public static Project ToProject(ProjectDto dto)
    {
        // `project.list` sends ordered root objects; keep the domain model's string list but pick
        // the primary root from the flag (the Rust projection has no separate primaryRoot field).
        var roots = dto.Roots
            .OrderBy(root => root.Position)
            .Select(root => root.RootPath)
            .Where(path => !string.IsNullOrEmpty(path))
            .ToArray();
        var primary = dto.Roots.FirstOrDefault(root => root.IsPrimary)?.RootPath;
        if (string.IsNullOrEmpty(primary))
        {
            primary = string.IsNullOrEmpty(dto.PrimaryRoot)
                ? (roots.Length > 0 ? roots[0] : string.Empty)
                : dto.PrimaryRoot;
        }

        return new Project(
            dto.Id,
            dto.Name,
            roots,
            primary,
            dto.UpdatedAt,
            dto.Archived || dto.Deleted,
            string.IsNullOrWhiteSpace(dto.Icon) ? null : dto.Icon);
    }

    public static ProjectNode ToNode(ProjectNodeDto dto) => new(
        dto.Name,
        dto.Path,
        dto.Kind,
        dto.Children.Select(ToNode).ToArray());

    public static TaskItem ToTask(TaskItemDto dto) => new(
        dto.TaskId,
        dto.ProjectId,
        dto.Title,
        string.IsNullOrEmpty(dto.Status) ? dto.Phase : dto.Status!,
        dto.LastOutcome,
        dto.UpdatedAt,
        dto.Pinned,
        dto.Archived);

    /// <summary>Normalized <c>git.status</c> → UI model.</summary>
    public static GitRepoStatus ToGitStatus(GitStatusResult result)
    {
        var status = result.Status;
        return new GitRepoStatus(
            status.WorkspacePath,
            status.RepoRoot,
            status.BranchName,
            status.TrackingBranchName,
            status.HeadRefType,
            status.Ahead,
            status.Behind,
            status.IsDirty,
            status.IsGitAvailable,
            status.IsRepository,
            result.Changes.Select(change => new GitChange(
                change.Path,
                change.RepoRelativePath,
                change.Section,
                change.Kind,
                change.Added,
                change.Removed,
                change.IsStaged,
                change.IsUntracked,
                change.IsConflicted)).ToArray(),
            result.Revision);
    }

    public static WorktreeInfo ToWorktree(WorktreeEntryDto dto) => new(
        dto.Path,
        dto.Bucket,
        dto.SourceRoot,
        dto.Head,
        dto.BranchName,
        dto.State,
        dto.Dirty,
        dto.OnlyIgnored);

    public static SessionIndexChanged ToSessionIndex(SessionIndexParams dto) => new(
        dto.Revision,
        dto.Upserted.Select(entry => new SessionIndexEntry(
            entry.SessionId,
            string.IsNullOrEmpty(entry.ProjectId) ? null : entry.ProjectId,
            entry.Title,
            entry.UpdatedAt == default ? null : entry.UpdatedAt,
            entry.Pinned,
            entry.Archived)).ToArray(),
        dto.Removed);

    private static string? FirstNonEmpty(params string?[] candidates)
    {
        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate)) return candidate;
        }
        return null;
    }

    // `createdAt` is epoch milliseconds on the v4 wire (snapshot rows, deltas and rowsRange).
    private static DateTimeOffset FromWire(long? millis) =>
        millis is { } value && value > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(value) : DateTimeOffset.UtcNow;

    public static TranscriptMessage ToMessage(TranscriptPartDto dto) => new(
        dto.PartId,
        ParseRole(dto.Role),
        dto.Text,
        FromWire(dto.CreatedAt),
        dto.ToolName,
        string.Equals(dto.Status, "streaming", StringComparison.Ordinal) ||
        string.Equals(dto.Status, "inputStreaming", StringComparison.Ordinal),
        dto.TurnId,
        dto.Kind);

    /// <summary>
    /// Adapter for one v4 conversation row. Returns <c>null</c> for rows with no user-visible text
    /// (`turnHeader`, `timelineMarker`, `hookInvocation`), which the transcript does not render.
    /// </summary>
    public static TranscriptRow? ToRow(string sessionId, SessionRowDto row)
    {
        var partId = row.Kind switch
        {
            "toolCall" => string.IsNullOrEmpty(row.ToolCallId)
                ? (row.EntityId ?? $"row-{row.RowId}")
                : row.ToolCallId,
            "reasoning" => string.IsNullOrEmpty(row.EntityId)
                ? $"row-{row.RowId}"
                : row.RowId > 0
                    ? $"{row.EntityId}:reasoning:{row.RowId}"
                    : $"{row.EntityId}:reasoning",
            _ => string.IsNullOrEmpty(row.EntityId) ? $"row-{row.RowId}" : row.EntityId,
        };

        var (role, kind, text, final) = row.Kind switch
        {
            "userInput" => (TranscriptRole.User, "text", row.Text ?? string.Empty, true),
            "assistantText" => (TranscriptRole.Assistant, "text", row.Text ?? string.Empty,
                !string.Equals(row.State, "streaming", StringComparison.Ordinal)),
            "reasoning" => (TranscriptRole.Assistant, "reasoning", row.Text ?? string.Empty,
                !string.Equals(row.State, "streaming", StringComparison.Ordinal)),
            "toolCall" => (TranscriptRole.Tool, "toolCall",
                row.InputText ?? row.Text ?? string.Empty,
                row.Status is "success" or "error" or "cancelled"),
            "systemNote" => (TranscriptRole.System, "system", row.Text ?? string.Empty, true),
            "artifact" => (TranscriptRole.Assistant, "artifact", row.DisplayName ?? string.Empty, true),
            "subagent" => (TranscriptRole.Tool, "subagent", row.SummaryText ?? string.Empty, true),
            _ when row.Kind.Contains("error", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(row.Status, "error", StringComparison.OrdinalIgnoreCase)
                => (TranscriptRole.System, "error",
                    FirstNonEmpty(row.Text, row.SummaryText, row.DisplayName, row.InputText) ?? string.Empty,
                    true),
            _ => (TranscriptRole.System, row.Kind, row.Text ?? string.Empty, true),
        };

        if (row.Kind is "turnHeader" or "timelineMarker" or "hookInvocation") return null;
        // Keep streaming rows even while text is initially empty so _rowParts[rowId] and the
        // transcript part exist before subsequent row.delta chunks arrive.
        if (final && text.Length == 0 && kind is "text") return null;

        return new TranscriptRow(
            sessionId,
            row.RowId,
            partId,
            role,
            kind,
            text,
            row.ToolName,
            row.Status,
            FromWire(row.CreatedAt),
            final,
            row.TurnId);
    }

    public static PermissionRequest ToRequest(InteractionRequestedParams dto)
    {
        var questions = dto.Questions is { Length: > 0 }
            ? dto.Questions.Select(question => new PermissionQuestion(
                question.QuestionId,
                question.Question,
                question.Header,
                question.MultiSelect,
                question.Options.Select(ToOption).ToArray())).ToArray()
            : null;

        // The agent keeps its options nested in the raw payload (`payload.options[]`); older
        // mock payloads put them at the top level. Accept both, prefer the typed field.
        var source = dto.Options is { Length: > 0 } ? dto.Options : ExtractOptions(dto.Payload);

        string? rawPayload = null;
        if (dto.Payload is { ValueKind: not System.Text.Json.JsonValueKind.Undefined and not System.Text.Json.JsonValueKind.Null } payloadEl)
        {
            var raw = payloadEl.GetRawText();
            rawPayload = raw.Length > 6144 ? raw[..6144] + "…" : raw;
        }

        return new PermissionRequest(
            string.IsNullOrEmpty(dto.InteractionId) ? dto.RequestId : dto.InteractionId,
            dto.RequestId,
            ParsePermissionKind(dto.Kind),
            dto.SessionId,
            dto.ToolName ?? FindString(dto.Payload, "toolName"),
            dto.RiskLevel,
            dto.Question ?? FindString(dto.Payload, "question"),
            source.Select(ToOption).ToArray(),
            dto.ExpiresAt,
            questions,
            rawPayload);
    }

    private static InteractionOptionDto[] ExtractOptions(System.Text.Json.JsonElement? payload)
    {
        if (payload is not { ValueKind: System.Text.Json.JsonValueKind.Object } value) return [];
        if (!value.TryGetProperty("options", out var options) ||
            options.ValueKind != System.Text.Json.JsonValueKind.Array)
        {
            return [];
        }

        var list = new List<InteractionOptionDto>();
        foreach (var item in options.EnumerateArray())
        {
            if (item.ValueKind != System.Text.Json.JsonValueKind.Object) continue;
            list.Add(new InteractionOptionDto
            {
                OptionId = ReadString(item, "optionId") ?? string.Empty,
                Name = ReadString(item, "name"),
                Label = ReadString(item, "label"),
                Kind = ReadString(item, "kind") ?? "choice",
                Description = ReadString(item, "description"),
            });
        }

        return list.ToArray();
    }

    private static string? ReadString(System.Text.Json.JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == System.Text.Json.JsonValueKind.String
            ? value.GetString()
            : null;

    private static PermissionOption ToOption(InteractionOptionDto dto) => new(
        dto.OptionId,
        string.IsNullOrEmpty(dto.Label) ? (dto.Name ?? dto.OptionId) : (dto.Label ?? dto.OptionId),
        dto.Kind,
        dto.Description);

    /// <summary>First string value for <paramref name="key"/> in a JSON tree (payload shapes vary).</summary>
    private static string? FindString(System.Text.Json.JsonElement? element, string key)
    {
        if (element is not { } value) return null;
        switch (value.ValueKind)
        {
            case System.Text.Json.JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                {
                    if (string.Equals(property.Name, key, StringComparison.Ordinal) &&
                        property.Value.ValueKind == System.Text.Json.JsonValueKind.String)
                    {
                        return property.Value.GetString();
                    }

                    var nested = FindString(property.Value, key);
                    if (nested is not null) return nested;
                }

                return null;
            case System.Text.Json.JsonValueKind.Array:
                foreach (var item in value.EnumerateArray())
                {
                    var nested = FindString(item, key);
                    if (nested is not null) return nested;
                }

                return null;
            default:
                return null;
        }
    }

    public static TranscriptDelta ToDelta(SessionDeltaDto dto, string fallbackSessionId) => new(
        string.IsNullOrEmpty(dto.Row?.TurnId) ? fallbackSessionId : fallbackSessionId,
        dto.Row?.EntityId ?? (dto.RowId is { } rowId ? $"row-{rowId}" : string.Empty),
        ParseDeltaKind(dto.Op),
        dto.Append,
        dto.Row?.Text,
        ParseRole(dto.Row?.Kind),
        false,
        dto.Row?.CreatedAt is { } created ? DateTimeOffset.FromUnixTimeMilliseconds(created) : null);

    public static TranscriptRole ParseRole(string? role) => role switch
    {
        "user" or "userInput" => TranscriptRole.User,
        "assistant" or "assistantText" or "reasoning" => TranscriptRole.Assistant,
        "tool" or "toolCall" or "subagent" => TranscriptRole.Tool,
        "system" or "artifact" => TranscriptRole.System,
        _ => TranscriptRole.Assistant,
    };

    public static TranscriptDeltaKind ParseDeltaKind(string? kind) => kind switch
    {
        "part.start" or "row.appended" or "row.upserted" => TranscriptDeltaKind.PartStart,
        "part.end" => TranscriptDeltaKind.PartEnd,
        "turn.start" => TranscriptDeltaKind.TurnStart,
        "turn.end" => TranscriptDeltaKind.TurnEnd,
        _ => TranscriptDeltaKind.PartDelta,
    };

    public static PermissionKind ParsePermissionKind(string? kind) => kind switch
    {
        "userInput" or "user_input" => PermissionKind.UserInput,
        "plan" => PermissionKind.Plan,
        _ => PermissionKind.Permission,
    };

    public static AgentState ParseAgentState(string? state) => state switch
    {
        "starting" => AgentState.Starting,
        "ready" => AgentState.Ready,
        "degraded" => AgentState.Degraded,
        "exited" => AgentState.Exited,
        _ => AgentState.Cold,
    };

    public static string ToWire(PermissionKind kind) => kind switch
    {
        PermissionKind.UserInput => "userInput",
        PermissionKind.Plan => "plan",
        _ => "permission",
    };
}
