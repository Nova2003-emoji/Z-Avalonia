using System.Text.Json;
using ZCode.Domain.Json;
using ZCode.Domain.Rpc;
using ZCode.Rpc;

namespace ZCode.Services;

/// <summary>
/// Saved dynamic workflows (DWF) and per-run inspection (M6.4). Saved workflow scripts, run
/// events and artifacts are agent-owned JSON, so those calls return <see cref="JsonElement"/> and
/// hostd forwards them without reshaping; mutations use small typed DTOs.
/// </summary>
public interface IWorkflowsService
{
    Task<JsonElement> ListAsync(string? workspacePath = null, string? scope = null,
        CancellationToken ct = default);

    Task<WorkflowGetResult> GetAsync(string name, string? scope = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<WorkflowSaveResult> SaveAsync(string runId, string name, WorkflowMetaDto meta,
        string? scope = null, bool? overwrite = null, string? workspacePath = null,
        CancellationToken ct = default);

    Task<WorkflowMutationResult> DeleteAsync(string name, string? scope = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<WorkflowMutationResult> MoveAsync(string name, string? workspacePath = null,
        CancellationToken ct = default);

    Task<WorkflowMutationResult> UpdateMetaAsync(string name, WorkflowMetaDto meta,
        string? scope = null, string? workspacePath = null, CancellationToken ct = default);

    Task<JsonElement> RunsAsync(string? name = null, string? scope = null, int? limit = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<JsonElement> ForRunAsync(string runId,
        IReadOnlyList<WorkflowCandidateDto>? candidates = null, string? workspacePath = null,
        CancellationToken ct = default);

    Task<JsonElement> SessionRunsAsync(string sessionId, int? limit = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<JsonElement> SessionRunEventsAsync(string sessionId, string runId,
        long? afterSequence = null, int? limit = null, string? workspacePath = null,
        CancellationToken ct = default);

    Task<JsonElement> SessionRunArtifactsAsync(string sessionId, string runId,
        string? workspacePath = null, CancellationToken ct = default);

    Task<JsonElement> SessionRunArtifactReadAsync(string sessionId, string runId,
        string? artifactId = null, int? version = null, string? workspacePath = null,
        CancellationToken ct = default);

    Task<JsonElement> SessionRunNodeResultAsync(string sessionId, string runId,
        string? nodeId = null, string? workspacePath = null, CancellationToken ct = default);

    Task<DynamicWorkflowPolicyResult> UpdatePolicyAsync(bool enabled, string? mode = null,
        string? workspacePath = null, CancellationToken ct = default);

    Task<WorkspacePreferencesResult> UpdatePreferencesAsync(WorkspacePreferencesParams preferences,
        CancellationToken ct = default);
}

public sealed class RpcWorkflowsService(RpcClient rpc) : IWorkflowsService
{
    private readonly RpcClient _rpc = rpc ?? throw new ArgumentNullException(nameof(rpc));

    private Task<JsonElement> Raw(string method, JsonElement? parameters, CancellationToken ct) =>
        _rpc.RequestAsync(method, parameters, ZCodeJson.Info<JsonElement>(), ct: ct);

    public Task<JsonElement> ListAsync(string? workspacePath = null, string? scope = null,
        CancellationToken ct = default) =>
        Raw(DomainProtocol.Methods.WorkflowsList,
            ZCodeJson.SerializeToElement(new WorkflowsListParams
            {
                WorkspacePath = workspacePath,
                Scope = scope,
            }), ct);

    public Task<WorkflowGetResult> GetAsync(string name, string? scope = null,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkflowsGet,
            ZCodeJson.SerializeToElement(new WorkflowNameParams
            {
                WorkspacePath = workspacePath,
                Name = name,
                Scope = scope,
            }),
            ZCodeJson.Info<WorkflowGetResult>(),
            ct: ct);
    }

    public Task<WorkflowSaveResult> SaveAsync(string runId, string name, WorkflowMetaDto meta,
        string? scope = null, bool? overwrite = null, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId);
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(meta);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkflowsSave,
            ZCodeJson.SerializeToElement(new WorkflowSaveParams
            {
                WorkspacePath = workspacePath,
                RunId = runId,
                Name = name,
                Meta = meta,
                Scope = scope,
                Overwrite = overwrite,
            }),
            ZCodeJson.Info<WorkflowSaveResult>(),
            ct: ct);
    }

    public Task<WorkflowMutationResult> DeleteAsync(string name, string? scope = null,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkflowsDelete,
            ZCodeJson.SerializeToElement(new WorkflowNameParams
            {
                WorkspacePath = workspacePath,
                Name = name,
                Scope = scope,
            }),
            ZCodeJson.Info<WorkflowMutationResult>(),
            ct: ct);
    }

    public Task<WorkflowMutationResult> MoveAsync(string name, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkflowsMove,
            ZCodeJson.SerializeToElement(new WorkflowNameParams
            {
                WorkspacePath = workspacePath,
                Name = name,
            }),
            ZCodeJson.Info<WorkflowMutationResult>(),
            ct: ct);
    }

    public Task<WorkflowMutationResult> UpdateMetaAsync(string name, WorkflowMetaDto meta,
        string? scope = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        ArgumentNullException.ThrowIfNull(meta);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkflowsUpdateMeta,
            ZCodeJson.SerializeToElement(new WorkflowUpdateMetaParams
            {
                WorkspacePath = workspacePath,
                Name = name,
                Meta = meta,
                Scope = scope,
            }),
            ZCodeJson.Info<WorkflowMutationResult>(),
            ct: ct);
    }

    public Task<JsonElement> RunsAsync(string? name = null, string? scope = null, int? limit = null,
        string? workspacePath = null, CancellationToken ct = default) =>
        Raw(DomainProtocol.Methods.WorkflowsRuns,
            ZCodeJson.SerializeToElement(new WorkflowRunsParams
            {
                WorkspacePath = workspacePath,
                Name = name,
                Scope = scope,
                Limit = limit,
            }), ct);

    public Task<JsonElement> ForRunAsync(string runId,
        IReadOnlyList<WorkflowCandidateDto>? candidates = null, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(runId);
        return Raw(DomainProtocol.Methods.WorkflowsForRun,
            ZCodeJson.SerializeToElement(new WorkflowForRunParams
            {
                WorkspacePath = workspacePath,
                RunId = runId,
                Candidates = candidates?.ToArray(),
            }), ct);
    }

    public Task<JsonElement> SessionRunsAsync(string sessionId, int? limit = null,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        return Raw(DomainProtocol.Methods.SessionWorkflowRuns,
            ZCodeJson.SerializeToElement(new SessionWorkflowRunsParams
            {
                SessionId = sessionId,
                Limit = limit,
                WorkspacePath = workspacePath,
            }), ct);
    }

    public Task<JsonElement> SessionRunEventsAsync(string sessionId, string runId,
        long? afterSequence = null, int? limit = null, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(runId);
        return Raw(DomainProtocol.Methods.SessionWorkflowRunEvents,
            ZCodeJson.SerializeToElement(new SessionWorkflowRunEventsParams
            {
                SessionId = sessionId,
                RunId = runId,
                WorkspacePath = workspacePath,
                AfterSequence = afterSequence,
                Limit = limit,
            }), ct);
    }

    public Task<JsonElement> SessionRunArtifactsAsync(string sessionId, string runId,
        string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(runId);
        return Raw(DomainProtocol.Methods.SessionWorkflowRunArtifacts,
            ZCodeJson.SerializeToElement(new SessionWorkflowRunArtifactsParams
            {
                SessionId = sessionId,
                RunId = runId,
                WorkspacePath = workspacePath,
            }), ct);
    }

    public Task<JsonElement> SessionRunArtifactReadAsync(string sessionId, string runId,
        string? artifactId = null, int? version = null, string? workspacePath = null,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(runId);
        return Raw(DomainProtocol.Methods.SessionWorkflowRunArtifactRead,
            ZCodeJson.SerializeToElement(new SessionWorkflowRunArtifactReadParams
            {
                SessionId = sessionId,
                RunId = runId,
                ArtifactId = artifactId,
                Version = version,
                WorkspacePath = workspacePath,
            }), ct);
    }

    public Task<JsonElement> SessionRunNodeResultAsync(string sessionId, string runId,
        string? nodeId = null, string? workspacePath = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(sessionId);
        ArgumentException.ThrowIfNullOrEmpty(runId);
        return Raw(DomainProtocol.Methods.SessionWorkflowRunNodeResult,
            ZCodeJson.SerializeToElement(new SessionWorkflowRunNodeResultParams
            {
                SessionId = sessionId,
                RunId = runId,
                NodeId = nodeId,
                WorkspacePath = workspacePath,
            }), ct);
    }

    public Task<DynamicWorkflowPolicyResult> UpdatePolicyAsync(bool enabled, string? mode = null,
        string? workspacePath = null, CancellationToken ct = default) =>
        _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceUpdateDynamicWorkflowPolicy,
            ZCodeJson.SerializeToElement(new DynamicWorkflowPolicyParams
            {
                WorkspacePath = workspacePath,
                Enabled = enabled,
                Mode = mode,
            }),
            ZCodeJson.Info<DynamicWorkflowPolicyResult>(),
            ct: ct);

    public Task<WorkspacePreferencesResult> UpdatePreferencesAsync(
        WorkspacePreferencesParams preferences, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(preferences);
        return _rpc.RequestAsync(
            DomainProtocol.Methods.WorkspaceUpdatePreferences,
            ZCodeJson.SerializeToElement(preferences),
            ZCodeJson.Info<WorkspacePreferencesResult>(),
            ct: ct);
    }
}
