namespace ZCode.Domain.Models;

/// <summary>UI-facing domain models. DTOs stay in <c>ZCode.Domain.Rpc</c>; services map between them.</summary>
public sealed record Project(
    string Id,
    string Name,
    IReadOnlyList<string> Roots,
    string PrimaryRoot,
    DateTimeOffset UpdatedAt,
    bool Archived,
    string? Icon = null);

public sealed record ProjectNode(
    string Name,
    string Path,
    string Kind,
    IReadOnlyList<ProjectNode> Children);

public sealed record ProjectTree(
    string ProjectId,
    IReadOnlyList<ProjectNode> Roots);

public sealed record TaskItem(
    string TaskId,
    string ProjectId,
    string Title,
    string Phase,
    string? LastOutcome,
    DateTimeOffset UpdatedAt,
    bool Pinned,
    bool Archived);

public sealed record SessionInfo(
    string SessionId,
    string ProjectId,
    string WorkspacePath,
    string Title,
    string Model,
    string Mode);

public enum TranscriptRole
{
    User,
    Assistant,
    Tool,
    System,
}

public sealed record TranscriptMessage(
    string PartId,
    TranscriptRole Role,
    string Text,
    DateTimeOffset CreatedAt,
    string? ToolName = null,
    bool IsStreaming = false,
    string? TurnId = null,
    string? Kind = null);

/// <summary>
/// One v4 conversation row, already adapted to the UI's role/kind vocabulary. Emitted for
/// <c>row.appended</c> and <c>row.upserted</c>; <c>Text</c> is the row's full text, never a delta.
/// </summary>
public sealed record TranscriptRow(
    string SessionId,
    long RowId,
    string PartId,
    TranscriptRole Role,
    string Kind,
    string Text,
    string? ToolName,
    string? Status,
    DateTimeOffset CreatedAt,
    bool IsFinal,
    string? TurnId = null);

/// <summary>
/// A v4 snapshot adapted for the transcript window: <c>WindowStart</c> is the first rowId of
/// <paramref name="Items"/> and <paramref name="TotalRows"/> is the snapshot's row count.
/// </summary>
public sealed record SessionSnapshot(
    string SessionId,
    string LogEpoch,
    IReadOnlyList<TranscriptMessage> Items,
    int WindowStart,
    int TotalRows,
    string? Title,
    string? Model,
    string? Mode,
    bool CanStop,
    bool HasMoreBefore = false);

/// <summary>Half-open row window mirroring <c>RowsRangeDto</c>.</summary>
public readonly record struct RowsRange(int Start, int Count)
{
    public int End => Start + Count;
}

public sealed record SessionPage(
    string SessionId,
    IReadOnlyList<TranscriptMessage> Items,
    RowsRange RowsRange,
    int TotalRows,
    bool HasMoreBefore);

public sealed record TranscriptDelta(
    string SessionId,
    string PartId,
    TranscriptDeltaKind Kind,
    string? Delta,
    string? Text,
    TranscriptRole Role,
    bool IsFinal,
    DateTimeOffset? CreatedAt = null,
    string? TurnOutcome = null);

public enum TranscriptDeltaKind
{
    PartStart,
    PartDelta,
    PartEnd,
    TurnStart,
    TurnEnd,
}

public sealed record SessionSendReceipt(string TurnId, bool Accepted, string? UserPartId = null);

public enum PermissionKind
{
    Permission,
    UserInput,
    Plan,
}

public sealed record PermissionOption(
    string OptionId,
    string Label,
    string Kind,
    string? Description = null);

/// <summary>One AskUserQuestion entry (multi-question prompts carry several).</summary>
public sealed record PermissionQuestion(
    string QuestionId,
    string? Question,
    string? Header,
    bool MultiSelect,
    IReadOnlyList<PermissionOption> Options);

/// <summary>Permission / AskUserQuestion prompt shown in an independent window (never a Flyout).</summary>
public sealed record PermissionRequest(
    string InteractionId,
    string RequestId,
    PermissionKind Kind,
    string SessionId,
    string? ToolName,
    string? RiskLevel,
    string? Question,
    IReadOnlyList<PermissionOption> Options,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<PermissionQuestion>? Questions = null,
    string? RawPayloadJson = null)
{
    /// <summary>Stable id used by <c>interaction.resolve</c>.</summary>
    public string Id => string.IsNullOrEmpty(InteractionId) ? RequestId : InteractionId;
}

public sealed record InteractionDecision(
    string InteractionId,
    PermissionKind Kind,
    string? OptionId,
    IReadOnlyDictionary<string, string>? Answers = null);

public sealed record InteractionResolution(string InteractionId, string? Decision, string? By);

public enum AgentState
{
    Cold,
    Starting,
    Ready,
    Degraded,
    Exited,
}

public sealed record AgentStatus(
    AgentState State,
    int? Pid,
    double? RssMb,
    int Workspaces,
    string? LastError)
{
    public static readonly AgentStatus Unknown = new(AgentState.Cold, null, null, 0, null);
}

public sealed record ModelDescriptor(
    string ProviderId,
    string ModelId,
    string DisplayName,
    string? Description,
    bool Selected,
    bool Available,
    string? ProviderName = null,
    IReadOnlyList<string>? ReasoningLevels = null,
    string? CurrentReasoningLevel = null)
{
    public string ProviderDisplayLabel => ModelDisplayFormatter.FormatProvider(ProviderId, ProviderName);

    public override string ToString() => DisplayName;

    public bool HasProviderDisplayLabel => !string.IsNullOrEmpty(ProviderDisplayLabel);

    public string PickerSubtitle => HasProviderDisplayLabel
        ? $"{ProviderDisplayLabel} · {ModelId}"
        : ModelId;
}

/// <summary>
/// Resolves opaque provider ids (e.g. <c>provider-2d112dd3...</c>) into human-readable labels
/// everywhere model names are shown (transcript rate footers, picker, settings, usage breakdown).
/// </summary>
public static class ModelDisplayFormatter
{
    public static bool IsOpaqueProviderId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id)) return false;
        var span = id.AsSpan().Trim();
        if (!span.StartsWith("provider-", StringComparison.OrdinalIgnoreCase)) return false;
        var rest = span["provider-".Length..];
        var hexCount = 0;
        foreach (var ch in rest)
        {
            if (Uri.IsHexDigit(ch)) hexCount++;
            else if (ch != '-') return false;
        }
        return hexCount >= 16;
    }

    public static string FormatProvider(string? providerId, string? providerName)
    {
        if (!string.IsNullOrWhiteSpace(providerName) && !IsOpaqueProviderId(providerName))
        {
            return providerName.Trim();
        }
        if (!string.IsNullOrWhiteSpace(providerId) && !IsOpaqueProviderId(providerId))
        {
            return providerId.Trim();
        }
        return string.Empty;
    }

    public static string Format(string? rawModel, IReadOnlyList<ModelDescriptor>? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(rawModel)) return "unknown";
        var trimmed = rawModel.Trim();

        // Already formatted as "provider · model"
        var dotIdx = trimmed.IndexOf(" · ", StringComparison.Ordinal);
        if (dotIdx > 0)
        {
            var left = trimmed[..dotIdx].Trim();
            var right = trimmed[(dotIdx + 3)..].Trim();
            if (IsOpaqueProviderId(left))
            {
                var resolved = LookupProviderName(left, catalog);
                return string.IsNullOrEmpty(resolved) ? right : $"{resolved} · {right}";
            }
            return trimmed;
        }

        // Format "providerId/modelId" (note: modelId itself may contain '/')
        var slashIdx = trimmed.IndexOf('/');
        if (slashIdx > 0 && slashIdx < trimmed.Length - 1)
        {
            var prefix = trimmed[..slashIdx].Trim();
            var rest = trimmed[(slashIdx + 1)..].Trim();
            var resolved = LookupProviderName(prefix, catalog);
            if (!string.IsNullOrEmpty(resolved))
            {
                return $"{resolved} · {rest}";
            }
            if (IsOpaqueProviderId(prefix))
            {
                return rest;
            }
            return trimmed;
        }

        return trimmed;
    }

    /// <summary>Clean a pre-formatted rate summary line whose leading model segment may contain an opaque provider hash.</summary>
    public static string FormatRateSummary(string rateSummary, IReadOnlyList<ModelDescriptor>? catalog = null)
    {
        if (string.IsNullOrWhiteSpace(rateSummary)) return rateSummary;
        var sep = rateSummary.IndexOf(" · ", StringComparison.Ordinal);
        if (sep <= 0) return Format(rateSummary, catalog);
        var modelPart = rateSummary[..sep];
        var tail = rateSummary[sep..];
        return Format(modelPart, catalog) + tail;
    }

    /// <summary>
    /// Replace any opaque <c>provider-&lt;hex&gt;</c> slugs inside an error or status message with
    /// human-readable provider names (or strip the opaque prefix when unknown), and translate common
    /// English model-selection errors into Chinese.
    /// </summary>
    public static string HumanizeText(
        string? text,
        IReadOnlyList<ModelDescriptor>? catalog = null,
        IReadOnlyDictionary<string, string>? providerNames = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return text ?? string.Empty;

        var result = ReplaceOpaqueProviderIds(text, catalog, providerNames);
        if (result.Contains("Reasoning level is required for ", StringComparison.OrdinalIgnoreCase))
        {
            var idx = result.IndexOf("Reasoning level is required for ", StringComparison.OrdinalIgnoreCase);
            var target = result[(idx + "Reasoning level is required for ".Length)..].Trim();
            var prefix = result[..idx];
            result = prefix + $"模型需要指定思考深度：{target}";
        }
        return result;
    }

    private static string ReplaceOpaqueProviderIds(
        string text,
        IReadOnlyList<ModelDescriptor>? catalog,
        IReadOnlyDictionary<string, string>? providerNames)
    {
        const string marker = "provider-";
        var searchAt = 0;
        System.Text.StringBuilder? sb = null;
        while (searchAt < text.Length)
        {
            var idx = text.IndexOf(marker, searchAt, StringComparison.OrdinalIgnoreCase);
            if (idx < 0) break;

            var end = idx + marker.Length;
            while (end < text.Length && (Uri.IsHexDigit(text[end]) || text[end] == '-'))
                end++;
            while (end > idx + marker.Length && text[end - 1] == '-')
                end--;

            var candidate = text[idx..end];
            if (!IsOpaqueProviderId(candidate))
            {
                searchAt = end;
                continue;
            }

            var resolved = LookupProviderName(candidate, catalog, providerNames);
            sb ??= new System.Text.StringBuilder(text.Length);
            sb.Append(text, searchAt, idx - searchAt);

            var hasSlashAfter = end < text.Length && text[end] == '/';
            if (!string.IsNullOrEmpty(resolved))
            {
                sb.Append(resolved);
                if (hasSlashAfter)
                {
                    sb.Append(" · ");
                    end++;
                }
            }
            else if (hasSlashAfter)
            {
                // Strip the opaque "provider-<hex>/" prefix when no display name is known.
                end++;
            }
            else
            {
                sb.Append("自定义供应商");
            }

            searchAt = end;
        }

        if (sb is null) return text;
        sb.Append(text, searchAt, text.Length - searchAt);
        return sb.ToString();
    }

    private static string? LookupProviderName(
        string providerId,
        IReadOnlyList<ModelDescriptor>? catalog,
        IReadOnlyDictionary<string, string>? providerNames = null)
    {
        if (providerNames is not null && providerNames.TryGetValue(providerId, out var direct))
        {
            var formatted = FormatProvider(providerId, direct);
            if (!string.IsNullOrEmpty(formatted)) return formatted;
        }
        if (catalog is null || catalog.Count == 0) return null;
        foreach (var entry in catalog)
        {
            if (string.Equals(entry.ProviderId, providerId, StringComparison.OrdinalIgnoreCase))
            {
                var name = FormatProvider(entry.ProviderId, entry.ProviderName);
                if (!string.IsNullOrEmpty(name)) return name;
            }
        }
        return null;
    }
}

public sealed record AuthStatus(
    bool SignedIn,
    string? Account,
    string? Provider,
    DateTimeOffset? ExpiresAt,
    IReadOnlyList<AuthProvider>? Providers = null);

public sealed record AuthProvider(string Id, string DisplayName, bool Enabled);

public sealed record ModelSelection(string ProviderId, string ModelId);

public sealed record AuthFlow(string FlowId, string? VerificationUrl, DateTimeOffset ExpiresAt);

public sealed record AuthPoll(string State, string? Account, string? Error);

/// <summary>Handshake result surfaced to the shell (version, caps, limits).</summary>
public sealed record HostInfo(
    string Protocol,
    string HostdVersion,
    int Pid,
    IReadOnlyList<string> Capabilities,
    int MaxFrameBytes,
    int PtyChunkBytes,
    int EventBuffer);

/// <summary>Current Git state of one workspace (normalized <c>git.status</c>).</summary>
public sealed record GitRepoStatus(
    string WorkspacePath,
    string RepoRoot,
    string? BranchName,
    string? TrackingBranchName,
    string HeadRefType,
    int Ahead,
    int Behind,
    bool IsDirty,
    bool IsGitAvailable,
    bool IsRepository,
    IReadOnlyList<GitChange> Changes,
    long Revision);

/// <summary>One changed file: <see cref="Section"/> is staged/unstaged/untracked/conflicted.</summary>
public sealed record GitChange(
    string Path,
    string RepoRelativePath,
    string Section,
    string Kind,
    int Added,
    int Removed,
    bool IsStaged,
    bool IsUntracked,
    bool IsConflicted);

public sealed record GitDiff(
    string Path,
    string Availability,
    string? Patch,
    string? Summary,
    bool Truncated)
{
    public bool HasPatch => string.Equals(Availability, "patch", StringComparison.Ordinal) && !string.IsNullOrEmpty(Patch);
}

public sealed record GitCommitReceipt(string CommitHash, string Message, GitRepoStatus Status);

public sealed record GitBranch(string Name, bool IsCurrent, string? UpstreamName);

/// <summary>One managed worktree under <c>&lt;home&gt;/.zcode/worktrees</c>.</summary>
public sealed record WorktreeInfo(
    string Path,
    string Bucket,
    string SourceRoot,
    string? Head,
    string? BranchName,
    string State,
    bool? Dirty,
    bool? OnlyIgnored);

public sealed record WorktreeCreateReceipt(
    bool Ok,
    WorktreeInfo? Worktree,
    string? Cwd,
    string? ErrorCode,
    string? ErrorDetail);

public sealed record WorktreeRemoveReceipt(bool Ok, string? ErrorCode, string? ErrorDetail);

/// <summary>A live host PTY (<c>pty.open</c> result). The client only mirrors it.</summary>
public sealed record PtySession(string PtyId, string Shell, int Cols, int Rows, string Cwd);

/// <summary>One `evt.pty.data` chunk.</summary>
public sealed record PtyOutput(string PtyId, long Seq, string Data);

/// <summary>One `evt.pty.exit` notification.</summary>
public sealed record PtyExit(string PtyId, int? Code, string? Signal);

/// <summary><c>host.metrics</c>: hostd process + agent snapshot for the settings window.</summary>
public sealed record HostMetrics(
    double? HostdRssMb,
    double? HostdPrivateMb,
    long? HostdThreads,
    long HostdUptimeMs,
    AgentStatus Agent);

/// <summary>One entry of <c>evt.session.index</c>.</summary>
public sealed record SessionIndexEntry(
    string SessionId,
    string? ProjectId,
    string Title,
    DateTimeOffset? UpdatedAt,
    bool Pinned,
    bool Archived);

/// <summary><c>evt.session.index</c> normalized payload (create/remove/reorder without polling).</summary>
public sealed record SessionIndexChanged(
    long Revision,
    IReadOnlyList<SessionIndexEntry> Upserted,
    IReadOnlyList<string> Removed);

/// <summary><c>evt.task.index</c>: which task rows changed (ids only; the UI reloads the page).</summary>
public sealed record TaskIndexChanged(long Revision, IReadOnlyList<string> ChangedTaskIds);

/// <summary>
/// Frame cursor observed on the wire. <see cref="LogEpoch"/> is the agent's conversation epoch
/// (from the snapshot), not the hostd event envelope epoch; a gap is detected only within one
/// epoch, because an epoch change means the agent was restarted and a snapshot is required.
/// </summary>
public sealed record SessionFrameCursor(
    string SessionId,
    string LogEpoch,
    long FromSeq,
    long ToSeq,
    bool IsSnapshot);
